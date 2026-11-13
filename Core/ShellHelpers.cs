using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace MyLaunchpad.Core
{
    public sealed record LinkInfo(string Target, string Args, string WorkingDir);

    public static class ShellLinkHelper
    {
        public static LinkInfo? Read(string lnkPath)
        {
            object? link = null;
            try
            {
                link = new Native.ShellLink();
                ((IPersistFile)link).Load(lnkPath, 0);
                var sl = (Native.IShellLinkW)link;
                var sb = new StringBuilder(1024);
                sl.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                string target = Environment.ExpandEnvironmentVariables(sb.ToString());
                sb.Clear(); sb.EnsureCapacity(4096);
                sl.GetArguments(sb, sb.Capacity);
                string args = sb.ToString();
                sb.Clear(); sb.EnsureCapacity(1024);
                sl.GetWorkingDirectory(sb, sb.Capacity);
                string wd = Environment.ExpandEnvironmentVariables(sb.ToString());
                return new LinkInfo(target, args, wd);
            }
            catch (Exception ex)
            {
                Log.Write("Read shortcut failed: " + lnkPath + " " + ex.Message);
                return null;
            }
            finally
            {
                if (link != null) Marshal.ReleaseComObject(link);
            }
        }

        public static void Create(string lnkPath, string target, string args, string description)
        {
            object link = new Native.ShellLink();
            try
            {
                var sl = (Native.IShellLinkW)link;
                sl.SetPath(target);
                sl.SetArguments(args);
                sl.SetDescription(description);
                sl.SetWorkingDirectory(Path.GetDirectoryName(target) ?? "");
                ((IPersistFile)link).Save(lnkPath, true);
            }
            finally { Marshal.ReleaseComObject(link); }
        }
    }

    public static class UrlFile
    {
        /// <summary>Reads the URL= line of an Internet Shortcut (.url) file.</summary>
        public static string? Read(string path)
        {
            try
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    var t = line.Trim();
                    if (t.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) return t.Substring(4).Trim();
                }
            }
            catch (Exception ex) { Log.Write("Read .url failed: " + ex.Message); }
            return null;
        }
    }

    public sealed record AppsFolderEntry(string Name, string ParsingName)
    {
        /// <summary>Packaged (UWP / Store) apps are named "PackageFamilyName!AppId".</summary>
        public bool IsPackaged => ParsingName.Contains('!') && !ParsingName.Contains('\\');
    }

    public static class AppsFolder
    {
        /// <summary>Lists everything in shell:AppsFolder. Only called when the person opens the picker.</summary>
        public static List<AppsFolderEntry> List()
        {
            List<AppsFolderEntry> result;
            try { result = ListViaShell(); }
            catch (Exception ex)
            {
                Log.Write("AppsFolder via shell failed, trying PowerShell: " + ex.Message);
                result = new List<AppsFolderEntry>();
            }
            if (result.Count == 0) result = ListViaPowerShell();
            result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return result;
        }

        /// <summary>Fallback: Get-StartApps returns the same names and app IDs.</summary>
        private static List<AppsFolderEntry> ListViaPowerShell()
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-StartApps | Select-Object Name,AppID | ConvertTo-Json -Compress\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 PowerShell");
            string json = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            var list = new List<AppsFolderEntry>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            IEnumerable<System.Text.Json.JsonElement> rows = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement };
            foreach (var r in rows)
            {
                string? name = r.TryGetProperty("Name", out var n) ? n.GetString() : null;
                string? id = r.TryGetProperty("AppID", out var a) ? a.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(id)) list.Add(new AppsFolderEntry(name, id));
            }
            return list;
        }

        private static List<AppsFolderEntry> ListViaShell()
        {
            var result = new List<AppsFolderEntry>();
            var t = Type.GetTypeFromProgID("Shell.Application") ?? throw new InvalidOperationException("Shell.Application 無法使用");
            dynamic shell = Activator.CreateInstance(t)!;
            try
            {
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                if (folder == null) throw new InvalidOperationException("找不到 shell:AppsFolder");
                dynamic items = folder.Items();
                int n = items.Count;
                for (int i = 0; i < n; i++)
                {
                    dynamic item = items.Item(i);
                    string name = item.Name;
                    string path = item.Path;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                        result.Add(new AppsFolderEntry(name, path));
                }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
            return result;
        }
    }

    public static class Launcher
    {
        /// <summary>Starts an item. Returns an error message, or null on success (including a cancelled UAC prompt).</summary>
        public static string? Launch(LaunchItem it, bool forceAdmin = false)
        {
            try
            {
                bool admin = forceAdmin || it.RunAsAdmin;
                switch (it.Type)
                {
                    case ItemType.Uwp:
                        Start(new ProcessStartInfo("explorer.exe", "\"shell:AppsFolder\\" + it.Target + "\"") { UseShellExecute = true });
                        break;
                    case ItemType.Url:
                        Start(new ProcessStartInfo(it.Target) { UseShellExecute = true });
                        break;
                    case ItemType.Shortcut:
                        // Normal shortcuts start their resolved .exe with the stored arguments (works even if the .lnk is gone).
                        // Anything else (installer-advertised shortcuts, documents) starts through the original .lnk.
                        bool targetOk = !string.IsNullOrEmpty(it.Target) && (File.Exists(it.Target) || Directory.Exists(it.Target));
                        bool linkOk = it.SourceLink != null && File.Exists(it.SourceLink);
                        if (targetOk && it.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            StartFile(it.Target, it.Args, it.WorkingDir, admin);
                        else if (linkOk)
                            StartFile(it.SourceLink!, "", "", admin);
                        else if (targetOk)
                            StartFile(it.Target, it.Args, it.WorkingDir, admin);
                        else return "找不到「" + it.Name + "」的目標檔案";
                        break;
                    case ItemType.App:
                    case ItemType.Path:
                        if (!File.Exists(it.Target) && !Directory.Exists(it.Target)) return "找不到「" + it.Name + "」的目標檔案";
                        StartFile(it.Target, it.Args, it.WorkingDir, admin && it.Type == ItemType.App);
                        break;
                    default:
                        return null;
                }
                return null;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return null; // UAC prompt cancelled
            }
            catch (Exception ex)
            {
                Log.Write("Launch failed: " + it.Name + " " + ex);
                return "無法啟動「" + it.Name + "」：" + ex.Message;
            }
        }

        private static void StartFile(string file, string args, string wd, bool admin)
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = true,
                Arguments = args ?? "",
            };
            if (!string.IsNullOrWhiteSpace(wd) && Directory.Exists(wd)) psi.WorkingDirectory = wd;
            else if (File.Exists(file)) psi.WorkingDirectory = Path.GetDirectoryName(file) ?? "";
            if (admin) psi.Verb = "runas";
            Start(psi);
        }

        private static void Start(ProcessStartInfo psi)
        {
            using var _ = Process.Start(psi);
        }

        public static void OpenLocation(LaunchItem it)
        {
            string? path = it.Type switch
            {
                ItemType.Shortcut => File.Exists(it.Target) || Directory.Exists(it.Target) ? it.Target : it.SourceLink,
                ItemType.App or ItemType.Path => it.Target,
                _ => null,
            };
            if (string.IsNullOrEmpty(path)) return;
            if (File.Exists(path) || Directory.Exists(path))
                Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            else
            {
                var dir = Path.GetDirectoryName(path);
                if (dir != null && Directory.Exists(dir)) Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }

        public static bool IsMissing(LaunchItem it) => it.Type switch
        {
            ItemType.App or ItemType.Path => !(File.Exists(it.Target) || Directory.Exists(it.Target)),
            ItemType.Shortcut => !(File.Exists(it.Target) || Directory.Exists(it.Target))
                                 && !(it.SourceLink != null && File.Exists(it.SourceLink)),
            _ => false,
        };

        public static bool CanRunAsAdmin(LaunchItem it) => it.Type is ItemType.App or ItemType.Shortcut;
        public static bool HasLocation(LaunchItem it) => it.Type is ItemType.App or ItemType.Shortcut or ItemType.Path;
    }
}
