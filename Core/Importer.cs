using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MyLaunchpad.Core
{
    public sealed class ImportResult
    {
        public List<LaunchItem> Added { get; } = new();
        public List<string> Skipped { get; } = new();   // "name：reason"
        public int FoldersCreated { get; set; }
        public string Summary()
        {
            var parts = new List<string>();
            if (Added.Count > 0) parts.Add($"已加入 {Added.Count} 個項目" + (FoldersCreated > 0 ? $"，建立 {FoldersCreated} 個資料夾" : ""));
            if (Skipped.Count > 0) parts.Add($"略過 {Skipped.Count} 個：\n" + string.Join("\n", Skipped.Take(15)) + (Skipped.Count > 15 ? "\n…" : ""));
            return parts.Count == 0 ? "沒有可匯入的項目" : string.Join("\n\n", parts);
        }
    }

    /// <summary>Turns files, web addresses and AppsFolder entries into launcher items.</summary>
    public static class Importer
    {
        /// <summary>Same type, target and arguments = the same item. Different arguments are allowed as separate items.</summary>
        public static bool IsDuplicate(Config cfg, LaunchItem candidate) =>
            cfg.AllLaunchable().Any(i => SameTarget(i, candidate));

        public static LaunchItem? FromPath(string path, out string? error)
        {
            error = null;
            path = path.Trim().Trim('"');
            if (Directory.Exists(path))
            {
                var name = new DirectoryInfo(path).Name;
                if (string.IsNullOrEmpty(name)) name = path;
                return new LaunchItem { Type = ItemType.Path, Name = name, Target = path };
            }
            if (!File.Exists(path)) { error = "找不到檔案"; return null; }

            string ext = Path.GetExtension(path).ToLowerInvariant();
            string fileName = Path.GetFileNameWithoutExtension(path); // the person chose "file name" as the default display name
            switch (ext)
            {
                case ".exe":
                    return new LaunchItem { Type = ItemType.App, Name = fileName, Target = path };
                case ".lnk":
                    var info = ShellLinkHelper.Read(path);
                    return new LaunchItem
                    {
                        Type = ItemType.Shortcut, Name = fileName, SourceLink = path,
                        Target = info?.Target ?? "", Args = info?.Args ?? "", WorkingDir = info?.WorkingDir ?? "",
                    };
                case ".url":
                    var url = UrlFile.Read(path);
                    if (string.IsNullOrEmpty(url)) { error = "無法讀取網址"; return null; }
                    return new LaunchItem { Type = ItemType.Url, Name = fileName, Target = url };
                default:
                    // Scripts, documents, .bat, .msc … open with their default program.
                    return new LaunchItem { Type = ItemType.Path, Name = fileName, Target = path };
            }
        }

        public static LaunchItem? FromUrl(string name, string url, out string? error)
        {
            error = null;
            url = url.Trim();
            if (!url.Contains("://")) url = "https://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) { error = "網址格式不正確"; return null; }
            if (string.IsNullOrWhiteSpace(name)) name = uri.Host.StartsWith("www.") ? uri.Host[4..] : uri.Host;
            return new LaunchItem { Type = ItemType.Url, Name = name.Trim(), Target = uri.ToString() };
        }

        public static LaunchItem FromAppsFolder(AppsFolderEntry e) =>
            new() { Type = ItemType.Uwp, Name = e.Name, Target = e.ParsingName };

        /// <summary>Adds the candidates to the last page (Normalize later spills them onto new pages).</summary>
        public static ImportResult AddAll(Config cfg, IEnumerable<(LaunchItem? item, string label, string? error)> candidates)
        {
            var r = new ImportResult();
            foreach (var (item, label, error) in candidates)
            {
                if (item == null) { r.Skipped.Add(label + "：" + (error ?? "無法匯入")); continue; }
                if (IsDuplicate(cfg, item) || r.Added.Any(a => SameTarget(a, item)))
                {
                    r.Skipped.Add(item.Name + "：已在啟動器中");
                    continue;
                }
                try { item.Icon = IconService.CreateIconFor(item); }
                catch (Exception ex) { Log.Write("Icon for " + item.Name + ": " + ex.Message); }
                cfg.Pages[^1].Items.Add(item);
                r.Added.Add(item);
            }
            return r;
        }

        /// <summary>Same launch target (type, target, arguments, source shortcut).</summary>
        public static bool SameTarget(LaunchItem a, LaunchItem b) =>
            a.Type == b.Type &&
            string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Args ?? "", b.Args ?? "", StringComparison.Ordinal) &&
            (a.Type != ItemType.Shortcut || string.Equals(a.SourceLink, b.SourceLink, StringComparison.OrdinalIgnoreCase));

        // Uninstallers, readmes, manuals and support links that installers put in the Start menu.
        private static readonly Regex JunkName = new(
            @"uninstall|unins\d*|解除安裝|解除安装|卸载|移除程式|readme|read me|說明文件|说明|license|授權|manual|help|website|web site|on the web|release notes|changelog|support",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly HashSet<string> DocExt = new(StringComparer.OrdinalIgnoreCase)
            { ".txt", ".pdf", ".chm", ".htm", ".html", ".rtf", ".md", ".hlp", ".doc", ".docx" };

        public static bool IsJunk(string path, LaunchItem? item)
        {
            if (JunkName.IsMatch(Path.GetFileNameWithoutExtension(path))) return true;
            if (DocExt.Contains(Path.GetExtension(path))) return true;
            if (item?.Type == ItemType.Shortcut)
            {
                if (DocExt.Contains(Path.GetExtension(item.Target ?? ""))) return true;
                if (JunkName.IsMatch(Path.GetFileNameWithoutExtension(item.Target ?? ""))) return true;
            }
            return false;
        }

        /// <summary>
        /// Files inside a dropped folder that are worth launching: shortcuts and web links at any depth (up to 4 levels),
        /// programs only directly inside the folder. Group = the first-level subfolder the file sits in ("" at the top).
        /// </summary>
        public static List<(string path, string group)> ExpandFolder(string dir, int max = 800)
        {
            var result = new List<(string, string)>();
            void Walk(string d, string group, int depth)
            {
                if (result.Count >= max || depth > 4) return;
                IEnumerable<string> files, dirs;
                try { files = Directory.EnumerateFiles(d).OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).ToList(); }
                catch { return; }
                foreach (var f in files)
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".lnk" or ".url" || (ext == ".exe" && depth == 0)) result.Add((f, group));
                    if (result.Count >= max) return;
                }
                try { dirs = Directory.EnumerateDirectories(d).OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).ToList(); }
                catch { return; }
                foreach (var sub in dirs)
                {
                    var attr = File.GetAttributes(sub);
                    if (attr.HasFlag(FileAttributes.Hidden) || attr.HasFlag(FileAttributes.System) || attr.HasFlag(FileAttributes.ReparsePoint)) continue;
                    Walk(sub, depth == 0 ? Path.GetFileName(sub) : group, depth + 1);
                }
            }
            Walk(dir, "", 0);
            return result;
        }

        /// <summary>
        /// Adds staged items from the quick setup window. Items that share a group name (two or more)
        /// become one launcher folder named after the group.
        /// </summary>
        public static ImportResult AddStaged(Config cfg, IList<(LaunchItem item, string group)> staged)
        {
            var r = AddAll(cfg, staged.Select(s => ((LaunchItem?)s.item, s.item.Name, (string?)null)).ToList());
            var list = cfg.Pages[^1].Items;
            var added = new HashSet<string>(r.Added.Select(a => a.Id));
            var groups = staged
                .Where(s => added.Contains(s.item.Id) && !string.IsNullOrWhiteSpace(s.group))
                .GroupBy(s => s.group.Trim(), StringComparer.CurrentCultureIgnoreCase)
                .Where(g => g.Count() >= 2)
                .ToList();
            foreach (var g in groups)
            {
                var members = g.Select(s => s.item).ToList();
                int idx = list.IndexOf(members[0]);
                foreach (var m in members) list.Remove(m);
                idx = Math.Clamp(idx, 0, list.Count);
                list.Insert(idx, new LaunchItem { Type = ItemType.Folder, Name = g.Key, Items = members });
                r.FoldersCreated++;
            }
            return r;
        }

        public static ImportResult ImportPaths(Config cfg, IEnumerable<string> paths) =>
            AddAll(cfg, paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p =>
            {
                var it = FromPath(p, out var err);
                return (it, Path.GetFileName(p.TrimEnd('\\')), err);
            }).ToList());
    }
}
