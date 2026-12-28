using System;
using System.Runtime.InteropServices;

namespace MyLaunchpad.Core
{
    /// <summary>
    /// Keeps the launcher quick to open after it has sat hidden in the tray for a long time.
    /// </summary>
    public static class ProcessTuning
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, UIntPtr min, UIntPtr max, uint flags);

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

        private const int ProcessPowerThrottling = 4;
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const uint QUOTA_LIMITS_HARDWS_MIN_ENABLE = 0x1;
        private const uint QUOTA_LIMITS_HARDWS_MAX_DISABLE = 0x8;

        private static long _floor;

        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);

        /// <summary>True while a full-screen game, video or presentation is in front.</summary>
        public static bool FullScreenAppRunning()
        {
            try
            {
                // 2 = busy (full-screen app), 3 = Direct3D full screen, 4 = presentation mode
                return SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4;
            }
            catch { return false; }
        }

        /// <summary>
        /// Windows 11 puts processes without a visible window into "efficiency mode" (low clock, efficiency cores).
        /// The launcher is hidden most of the time, so the hotkey would otherwise wake a throttled process.
        /// </summary>
        public static void OptOutOfPowerThrottling()
        {
            try
            {
                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = 0, // 0 = never throttle execution speed
                };
                if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
                    Log.Write("Power throttling opt-out not applied (error " + Marshal.GetLastWin32Error() + ")");
            }
            catch (Exception ex) { Log.Write("Power throttling opt-out failed: " + ex.Message); } // older Windows
        }

        /// <summary>
        /// Asks Windows not to page the launcher's memory out while it waits in the tray, so the first open
        /// after a long idle does not have to read it all back from disk. Called after an open, when the memory
        /// an open needs has just been used. Capped, so it never holds more than a small share of the PC's RAM.
        /// </summary>
        public static void KeepResident()
        {
            try
            {
                long ws = Environment.WorkingSet;
                long ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
                long cap = Math.Min(320L << 20, ram > 0 ? ram / 32 : 128L << 20); // 16 GB RAM → 320 MB at most
                long floor = Math.Min(ws, cap);
                if (floor <= _floor + (8L << 20)) return; // already covered
                long max = Math.Max(floor * 4, 1L << 30);
                if (SetProcessWorkingSetSizeEx(GetCurrentProcess(), (UIntPtr)(ulong)floor, (UIntPtr)(ulong)max,
                        QUOTA_LIMITS_HARDWS_MIN_ENABLE | QUOTA_LIMITS_HARDWS_MAX_DISABLE))
                    _floor = floor;
                else
                    Log.Write("Keep-resident not applied (error " + Marshal.GetLastWin32Error() + ")");
            }
            catch (Exception ex) { Log.Write("Keep-resident failed: " + ex.Message); }
        }
    }
}
