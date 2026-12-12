using Microsoft.UI.Xaml;

namespace CCMonitor.V4.Prototype;

public partial class App : Application
{
    public static Window? MainWindow { get; private set; }

    public static string? StartupPage { get; set; }
    internal static string? UiSmokeProfile { get; set; }

    /// <summary>Dev/test switch: open the router page on its second tab.</summary>
    public static bool RouterDevicesTab { get; set; }

    /// <summary>Dev/test switch: open the router page on the latency tab and run it once.</summary>
    public static bool RouterLatencyTab { get; set; }

    /// <summary>
    /// Set right before a real shutdown (tray "退出"). Closing the window
    /// otherwise only hides it to the tray, like v2's main window.
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// Graceful shutdown for tray / window-close (background residence off).
    /// Let the window's Closing/Closed path detach the native taskbar child,
    /// stop the tray sink and shut the core down; never call Environment.Exit.
    /// </summary>
    public static void RequestExit()
    {
        if (IsExiting) return;
        IsExiting = true;
        // Closed owns resource shutdown. Do not tear down the pump while a page
        // can still be rendering, or destroy a tray window from its own menu.
        try { MainWindow?.Close(); }
        catch (Exception ex) { Program.Log("App.Close", ex); }
        finally
        {
            StopServices();
            Current.Exit();
        }
    }

    private static int _stopped;
    internal static void StopServices()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        static void Stop(string service, Action action)
        {
            try { action(); }
            catch (Exception ex) { Program.Log("App.Stop." + service, ex); }
        }
        Stop("Idle", Services.IdleSaverService.Stop);
        Stop("Tray", Services.TrayService.Stop);
        Stop("Taskbar", Services.TaskbarBarWindow.Close);
        Stop("Router", () => Services.Router.RouterRuntime.Select(null));
        Stop("Devices", Services.Devices.DeviceProbeService.ForgetAll);
        Stop("Vault", () => Services.AppServices.Vault.Dispose());
        Stop("Core", Services.Core.CoreRuntime.Shutdown);
        Program.Log("App: services stopped");
    }

    public App()
    {
        UnhandledException += (_, e) =>
        {
            Program.Log("Application.UnhandledException", e.Exception);
            e.Handled = true;
        };

        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Services.Core.CoreRuntime.Initialize();
            MainWindow = new MainWindow();
            MainWindow.Activate();

            // The release UI smoke test uses a disposable profile and no shell integration.
            if (UiSmokeProfile is not null) return;

            // Feature migrations (vault plaintext, router credentials) touch disk
            // and used to run inside CoreRuntime.Initialize while holding its
            // static lock, blocking the first frame. Run them after launch.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Services.StartupTasks.RunPostLaunchMigrations();
                }
                catch (Exception ex)
                {
                    Program.Log("App.OnLaunched.StartupTasks", ex);
                }
            });

            Services.TrayService.Start();
            // v2 parity: the bar comes back on launch if the user left it enabled.
            if (Services.Core.UiSettings.Current.BarEnabled)
            {
                Services.TaskbarBarWindow.Open();
            }
            // 屏保默认开启并注册到系统（HKCU\Control Panel\Desktop）。
            // 以前只在用户进设置页操作时才写注册表，所以刚装完时系统里
            // 根本没有 CCMonitor.scr，空闲到点也不会启动屏保。
            // 部署 .scr + 写注册表要复制/校验约 150 KB 文件，放到后台做，
            // 否则主窗口已经显示后 UI 线程还要停 2~3 秒才响应。
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Services.SystemSaverService.ApplyCurrentSettings();
                }
                catch (Exception ex)
                {
                    Program.Log("App.OnLaunched.SaverRegistration", ex);
                }
            });
        }
        catch (Exception ex)
        {
            Program.Log("App.OnLaunched", ex);
            throw;
        }
    }
}

