using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace CCMonitor.V4.Prototype;

public static class Program
{
    private static readonly string LogPath =
        Path.Combine(AppContext.BaseDirectory, "startup.log");

    private const string MutexName = @"Local\CCMonitorV4Prototype";
    public const string WindowTitle = "CCMonitor · 任务栏与配额监控";
    private static Mutex? _singleInstance;

    [STAThread]
    private static void Main(string[] args)
    {
        Log("Main entered", null);

        // Self-test hook: proves the dbghelp path works without crashing the app.
        if (args.Contains("--dump-selftest", StringComparer.OrdinalIgnoreCase))
        {
            var path = WriteCrashDump(IntPtr.Zero, "selftest");
            Log($"Main: dump self-test -> {path}");
            return;
        }

        var smokeProfile = args.FirstOrDefault(a => a.StartsWith("--ui-smoke=", StringComparison.OrdinalIgnoreCase))?
            .Substring("--ui-smoke=".Length);
        if (smokeProfile is not null)
        {
            // A typo in an isolation path must never launch the normal profile.
            if (string.IsNullOrWhiteSpace(smokeProfile) || !Path.IsPathFullyQualified(smokeProfile)
                || !Directory.Exists(smokeProfile))
            {
                Log("Invalid --ui-smoke directory. Startup canceled.");
                Environment.ExitCode = 2;
                return;
            }
            App.UiSmokeProfile = Path.GetFullPath(smokeProfile);
        }

        // Single instance: a second launch raises the existing window instead of
        // starting a duplicate (v2 parity, ccm_shell.c). --allow-multiple is for
        // local UI testing when an elevated old instance cannot be messaged.
        if (App.UiSmokeProfile is null && !args.Contains("--allow-multiple", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                _singleInstance = new Mutex(true, MutexName, out var created);
                if (!created)
                {
                    ActivateExisting();
                    Log("another instance is running; activated and exiting", null);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log("Program.SingleInstance", ex);
            }
        }

        App.StartupPage = args
            .FirstOrDefault(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase))?
            .Substring(7);

        App.RouterDevicesTab = args.Contains("--router-devices", StringComparer.OrdinalIgnoreCase);
        App.RouterLatencyTab = args.Contains("--router-latency", StringComparer.OrdinalIgnoreCase);

        var glow = args
            .FirstOrDefault(a => a.StartsWith("--glow=", StringComparison.OrdinalIgnoreCase))?
            .Substring(7);
        if (!string.IsNullOrEmpty(glow))
        {
            Services.GlowEffectService.Mode = glow;
        }


        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log("AppDomain.UnhandledException", e.ExceptionObject as Exception);
            WriteCrashDump(IntPtr.Zero, "appdomain");
        };

        InstallCrashHandler();

        try
        {
            ComWrappersSupport.InitializeComWrappers();

            Application.Start(p =>
            {
                try
                {
                    var context = new DispatcherQueueSynchronizationContext(
                        DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(context);
                    _ = new App();
                }
                catch (Exception ex)
                {
                    Log("Application.Start callback", ex);
                    throw;
                }
            });
        }
        catch (Exception ex)
        {
            Log("Main", ex);
        }
    }

    private static void ActivateExisting()
    {
        try
        {
            var hwnd = FindWindow(null, WindowTitle);
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, 9 /* SW_RESTORE */);
            SetForegroundWindow(hwnd);
        }
        catch
        {
            // best effort
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string title);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    // ---- crash dump (v2 parity: log.c crash_filter) ---------------------

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINIDUMP_EXCEPTION_INFORMATION
    {
        public uint ThreadId;
        public IntPtr ExceptionPointers;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public bool ClientPointers;
    }

    private delegate int UnhandledExceptionFilter(IntPtr exceptionPointers);
    private static readonly UnhandledExceptionFilter FilterHook = CrashFilter;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilter filter);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [System.Runtime.InteropServices.DllImport("dbghelp.dll", EntryPoint = "MiniDumpWriteDump", SetLastError = true)]
    private static extern bool MiniDumpWriteDumpWithInfo(
        IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
        ref MINIDUMP_EXCEPTION_INFORMATION exceptionInfo, IntPtr userStream, IntPtr callback);

    [System.Runtime.InteropServices.DllImport("dbghelp.dll", EntryPoint = "MiniDumpWriteDump", SetLastError = true)]
    private static extern bool MiniDumpWriteDumpNoInfo(
        IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
        IntPtr exceptionInfo, IntPtr userStream, IntPtr callback);

    private const uint MiniDumpNormal = 0x00000000;

    internal static void InstallCrashHandler()
    {
        try
        {
            SetUnhandledExceptionFilter(FilterHook);
            Log("Program: crash handler installed (minidump -> %APPDATA%\\CCMonitor\\dumps)");
        }
        catch (Exception ex)
        {
            Log("Program.InstallCrashHandler", ex);
        }
    }

    private static int CrashFilter(IntPtr exceptionPointers)
    {
        try
        {
            WriteCrashDump(exceptionPointers, "unhandled");
            if (exceptionPointers != IntPtr.Zero)
            {
                IntPtr record = System.Runtime.InteropServices.Marshal.ReadIntPtr(exceptionPointers);
                int code = System.Runtime.InteropServices.Marshal.ReadInt32(record);
                IntPtr address = System.Runtime.InteropServices.Marshal.ReadIntPtr(
                    record, IntPtr.Size == 8 ? 16 : 12);
                Log($"FATAL: unhandled exception 0x{code:X8} at 0x{address.ToInt64():X}");
            }
        }
        catch
        {
            // the filter must never throw while the process is dying
        }
        return 1; // EXCEPTION_EXECUTE_HANDLER
    }

    /// <summary>
    /// Writes a full-ish minidump next to the config (MiniDumpNormal, same
    /// flags as v2). Best effort: a failed dump never blocks the log line.
    /// </summary>
    internal static string WriteCrashDump(IntPtr exceptionPointers, string reason)
    {
        try
        {
            var dir = Path.Combine(Services.Core.UiSettings.ConfigDir, "dumps");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"ccmonitor_{reason}_{DateTime.Now:yyyyMMdd_HHmmss}.dmp");

            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            IntPtr handle = stream.SafeFileHandle.DangerousGetHandle();
            var process = GetCurrentProcess();
            uint pid = GetCurrentProcessId();
            bool ok;
            if (exceptionPointers != IntPtr.Zero)
            {
                var info = new MINIDUMP_EXCEPTION_INFORMATION
                {
                    ThreadId = GetCurrentThreadId(),
                    ExceptionPointers = exceptionPointers,
                    ClientPointers = false,
                };
                ok = MiniDumpWriteDumpWithInfo(process, pid, handle,
                    MiniDumpNormal, ref info, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                ok = MiniDumpWriteDumpNoInfo(process, pid,
                    handle,
                    MiniDumpNormal, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (ok)
            {
                Log($"Program: minidump written {path}");
                return path;
            }
            Log($"Program: MiniDumpWriteDump failed (err {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            return string.Empty;
        }
        catch (Exception ex)
        {
            Log("Program.WriteCrashDump", ex);
            return string.Empty;
        }
    }

    internal static void Log(string message)
    {
        Log(message, null);
    }

    private static void RotateLog()
    {
        try
        {
            if (!File.Exists(LogPath)) return;
            var info = new FileInfo(LogPath);
            if (info.Length < 2 * 1024 * 1024) return;
            var backup = Path.Combine(Path.GetDirectoryName(LogPath)!, "startup.old.log");
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(LogPath, backup);
        }
        catch
        {
            // rotation must never block logging
        }
    }

    internal static void Log(string stage, Exception? ex)
    {
        try
        {
            RotateLog();
            File.AppendAllText(
                LogPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] {stage}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Never let diagnostics take the app down.
        }
    }
}


