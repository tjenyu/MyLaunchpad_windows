using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MyLaunchpad
{
    public static class Program
    {
        /// <summary>Problems found before the log is ready; App writes them once it is.</summary>
        internal static readonly List<string> StartupNotes = new();

        [STAThread]
        public static int Main()
        {
            // The launcher only uses mouse input (Windows turns touch and pen taps into mouse input by itself),
            // so WPF's own pen/touch component is not needed. Must be set before any WPF code runs.
            AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
            PinNativeLibraries();
            return Run();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run()
        {
            var app = new App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            return app.Run();
        }

        /// <summary>
        /// The single-file exe unpacks WPF's native DLLs to %TEMP%\.net at start, and WPF loads some of them only
        /// when first needed. If a temp clean-up deletes those files while the launcher sits in the tray, that later
        /// load fails with DllNotFoundException. Loading them all now keeps them in memory, and Windows does not
        /// delete a DLL that is loaded.
        /// </summary>
        private static void PinNativeLibraries()
        {
            string dirs = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "";
            // vcruntime first: the others depend on it.
            foreach (var name in new[] { "vcruntime140_cor3.dll", "wpfgfx_cor3.dll", "PresentationNative_cor3.dll", "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll" })
            {
                bool loaded = false;
                foreach (var dir in dirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path) && NativeLibrary.TryLoad(path, out _)) { loaded = true; break; } // never freed on purpose
                }
                if (!loaded) StartupNotes.Add("Native library not preloaded: " + name + " (searched " + dirs + ")");
            }
        }
    }
}
