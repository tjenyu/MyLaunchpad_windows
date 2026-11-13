using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;

namespace MyLaunchpad.Core
{
    /// <summary>One system-wide hotkey, delivered on the UI thread through a hidden message window.</summary>
    public sealed class HotkeyManager : IDisposable
    {
        private const int Id = 0x4C50; // "LP"
        private readonly HwndSource _source;
        private bool _registered;
        public event Action? Pressed;

        public HotkeyManager()
        {
            var p = new HwndSourceParameters("MyLaunchpadHotkey") { Width = 0, Height = 0, WindowStyle = 0, ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */ };
            _source = new HwndSource(p);
            _source.AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY && wParam.ToInt32() == Id) { handled = true; Pressed?.Invoke(); }
            return IntPtr.Zero;
        }

        /// <summary>Registers e.g. "Alt+Space" or "Win+Shift+L". Returns false if the text is invalid or the key is taken.</summary>
        public bool Register(string text)
        {
            Unregister();
            if (!TryParse(text, out uint mods, out uint vk)) return false;
            _registered = Native.RegisterHotKey(_source.Handle, Id, mods | Native.MOD_NOREPEAT, vk);
            return _registered;
        }

        public void Unregister()
        {
            if (_registered) Native.UnregisterHotKey(_source.Handle, Id);
            _registered = false;
        }

        public static bool TryParse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                var t = raw.Trim();
                switch (t.ToLowerInvariant())
                {
                    case "alt": mods |= Native.MOD_ALT; continue;
                    case "ctrl": case "control": mods |= Native.MOD_CONTROL; continue;
                    case "shift": mods |= Native.MOD_SHIFT; continue;
                    case "win": case "windows": mods |= Native.MOD_WIN; continue;
                }
                if (vk != 0) return false;
                if (t.Length == 1 && char.IsDigit(t[0])) t = "D" + t;
                if (!Enum.TryParse<Key>(t, true, out var key)) return false;
                vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            }
            return vk != 0 && mods != 0;
        }

        /// <summary>Builds the text form ("Ctrl+Alt+L") from a key press, or null for modifier-only presses.</summary>
        public static string? Format(ModifierKeys mods, Key key)
        {
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
                return null;
            var parts = new List<string>();
            if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            if (parts.Count == 0) return null;
            string k = key.ToString();
            if (k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1])) k = k[1..];
            parts.Add(k);
            return string.Join("+", parts);
        }

        public void Dispose()
        {
            Unregister();
            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
    }

    /// <summary>Keeps one running copy; later copies hand their command line to it through a named pipe.</summary>
    public sealed class SingleInstance : IDisposable
    {
        private static readonly string Key = "MyLaunchpad-" + Environment.UserName;
        private Mutex? _mutex;
        private CancellationTokenSource? _cts;
        public event Action<string[]>? ArgsReceived;

        public bool TryAcquire()
        {
            _mutex = new Mutex(true, Key, out bool created);
            if (!created) { _mutex.Dispose(); _mutex = null; }
            return created;
        }

        public static bool SendToRunning(string[] args)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", Key, PipeDirection.Out);
                client.Connect(3000);
                var bytes = Encoding.UTF8.GetBytes(string.Join("\n", args.Length == 0 ? new[] { "--show" } : args));
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Pipe send failed: " + ex.Message);
                return false;
            }
        }

        public void StartListening()
        {
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(Key, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        await server.WaitForConnectionAsync(token);
                        using var ms = new MemoryStream();
                        await server.CopyToAsync(ms, token);
                        var lines = Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        ArgsReceived?.Invoke(lines);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { Log.Write("Pipe server: " + ex.Message); await Task.Delay(500); }
                }
            });
        }

        public void Dispose()
        {
            _cts?.Cancel();
            try { _mutex?.ReleaseMutex(); } catch { }
            _mutex?.Dispose();
        }
    }

    public static class StartupRegistration
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "MyLaunchpad";

        public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MyLaunchpad.exe");

        public static void Apply(bool enable)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable) key.SetValue(ValueName, "\"" + ExePath + "\" --tray");
            else if (key.GetValue(ValueName) != null) key.DeleteValue(ValueName);
        }

        public static string SendToLinkPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "MyLaunchpad.lnk");

        public static void AddSendTo() => ShellLinkHelper.Create(SendToLinkPath, ExePath, "--add", "加入 MyLaunchpad");

        public static bool HasSendTo => File.Exists(SendToLinkPath);

        public static void RemoveSendTo() { if (File.Exists(SendToLinkPath)) File.Delete(SendToLinkPath); }
    }

    public static class CommandLine
    {
        /// <summary>Files after "--add" are imported; anything else just shows the launcher.</summary>
        public static List<string> FilesAfter(string[] args, string flag)
        {
            int i = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? new List<string>() : args.Skip(i + 1).Where(a => !a.StartsWith("--")).ToList();
        }

        public static bool Has(string[] args, string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        public static List<string> FilesToAdd(string[] args)
        {
            int i = Array.FindIndex(args, a => a.Equals("--add", StringComparison.OrdinalIgnoreCase));
            return i < 0 ? new List<string>() : args.Skip(i + 1).Where(a => !a.StartsWith("--")).ToList();
        }
    }
}
