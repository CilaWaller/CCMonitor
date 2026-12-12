using System.Runtime.InteropServices;

namespace CCMonitor.V4.Prototype.Services.Core;

public static class CoreRuntime
{
    // Synchronous ABI calls from the taskbar, tray and overview hold this
    // gate until their last use of the native pointer. Never await under it.
    internal static readonly object Sync = new();
    private static readonly RefreshSchedule Schedule = new(Environment.TickCount64);
    private static bool _initialized;
    private static IntPtr _core;
    private static string? _initError;
    private static Exception? _initException;
    private static bool _queryStarted;
    private static bool _configurationFailed;

    public static IntPtr Core
    {
        get { lock (Sync) return _core; }
    }

    public static bool IsAvailable
    {
        get { lock (Sync) return _core != IntPtr.Zero && _initError == null; }
    }

    public static string? InitError
    {
        get { lock (Sync) return _initError; }
    }

    public static Exception? InitException
    {
        get { lock (Sync) return _initException; }
    }

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                var opt = new NativeCore.ccm_create_options_v1
                {
                    struct_size = (uint)Marshal.SizeOf<NativeCore.ccm_create_options_v1>(),
                    abi_version = NativeCore.CCM_ABI_VERSION,
                    config_dir_utf8 = IntPtr.Zero,
                    log_dir_utf8 = IntPtr.Zero,
                    flags = 0,
                };

                int rc;
                var smokeProfile = App.UiSmokeProfile;
                if (smokeProfile is null)
                {
                    rc = NativeCore.ccm_core_create(ref opt, out _core);
                }
                else
                {
                    var path = Marshal.StringToCoTaskMemUTF8(smokeProfile);
                    try
                    {
                        opt.config_dir_utf8 = path;
                        opt.log_dir_utf8 = path;
                        rc = NativeCore.ccm_core_create(ref opt, out _core);
                    }
                    finally { Marshal.FreeCoTaskMem(path); }
                }
                if (rc != NativeCore.CCM_OK || _core == IntPtr.Zero)
                {
                    _initError = $"ccm_core_create 失败: {NativeCore.ResultName(rc)} ({rc})";
                    Program.Log("CoreRuntime.Initialize", new InvalidOperationException(_initError));
                    _core = IntPtr.Zero;
                    return;
                }

                // Cross-check marshalled POD sizes against ccm_api.h (C probe: bar=128,
                // vault_item_view=584, backup_cfg=1648, snapshot=176).
                Program.Log($"CoreRuntime.ABI sizes bar={Marshal.SizeOf<NativeCore.ccm_bar_segment_v1>()} "
                    + $"vault={Marshal.SizeOf<NativeCore.ccm_vault_item_view_v1>()} "
                    + $"backup={Marshal.SizeOf<NativeCore.ccm_backup_cfg_v1>()} "
                    + $"snapshot={Marshal.SizeOf<NativeCore.ccm_snapshot_v1>()}");

                var status = new NativeCore.ccm_config_load_status_v1
                {
                    struct_size = (uint)Marshal.SizeOf<NativeCore.ccm_config_load_status_v1>(),
                    status = 0,
                };
                rc = NativeCore.ccm_core_load_config(_core, ref status);
                if (rc != NativeCore.CCM_OK || status.status == 2)
                {
                    _configurationFailed = true;
                    _initError = "无法读取供应商配置。请保留原 config.json，修复它或将它移出配置目录，再载入备份。";
                    Program.Log($"CoreRuntime.LoadConfig rc={NativeCore.ResultName(rc)} status={status.status}");
                }

                // Feature-level migrations (vault plaintext, router credentials)
                // used to run here. They pulled Router/Providers into the core
                // wrapper and held this lock across disk I/O. They now live in
                // Services.StartupTasks and run after the first frame.

                var sink = new NativeCore.ccm_event_sink_v1
                {
                    struct_size = (uint)Marshal.SizeOf<NativeCore.ccm_event_sink_v1>(),
                    post_cb = IntPtr.Zero,
                    user_data = IntPtr.Zero,
                };
                rc = NativeCore.ccm_query_start(_core, sink, IntPtr.Zero);
                if (rc == NativeCore.CCM_OK)
                {
                    _queryStarted = true;
                    Schedule.Mark(Environment.TickCount64);
                }
                else
                {
                    _initError = $"后台查询未启动（{NativeCore.ResultName(rc)}）";
                    Program.Log($"CoreRuntime.QueryStart rc={NativeCore.ResultName(rc)} ({rc})");
                }
            }
            catch (DllNotFoundException ex)
            {
                _initException = ex;
                _initError = "未找到 ccm_core.dll。请确认 v4_fluid\\core_dll\\build\\ccm_core.dll 已拷贝到程序输出目录。";
                Program.Log("CoreRuntime.Initialize.DllNotFound", ex);
                ShowStartupError(_initError + "\n\n" + ex.Message);
            }
            catch (BadImageFormatException ex)
            {
                _initException = ex;
                _initError = "ccm_core.dll 格式不兼容（可能是 x86/x64 不匹配）。";
                Program.Log("CoreRuntime.Initialize.BadImageFormat", ex);
                ShowStartupError(_initError + "\n\n" + ex.Message);
            }
            catch (Exception ex)
            {
                _initException = ex;
                _initError = "ccm_core 初始化失败: " + ex.Message;
                Program.Log("CoreRuntime.Initialize", ex);
                ShowStartupError(_initError);
            }
        }
    }

    // Only retry a failed config read. Reloading healthy providers here would
    // discard pending edits. Other startup failures require a clean restart.
    internal static bool RecheckConfiguration()
    {
        lock (Sync)
        {
            if (!_queryStarted || _core == IntPtr.Zero || App.IsExiting) return false;
            if (!_configurationFailed) return IsAvailable;
            var status = new NativeCore.ccm_config_load_status_v1
            {
                struct_size = (uint)Marshal.SizeOf<NativeCore.ccm_config_load_status_v1>()
            };
            if (NativeCore.ccm_core_load_config(_core, ref status) != NativeCore.CCM_OK
                || status.status is not (0 or 1)) return false;
            _configurationFailed = false;
            _initError = null;
            if (status.status == 0) RefreshAll(true);
            return true;
        }
    }

    internal static void RefreshIfDue()
    {
        lock (Sync)
        {
            if (!_queryStarted || !IsAvailable || App.IsExiting) return;
            if (!Schedule.IsDue(Environment.TickCount64, UiSettings.Current.AutoRefreshMinutes)) return;
            // Native refresh only queues workers. Force once here because the
            // older core TTL is independent of the interval selected in WinUI.
            var rc = RefreshAll(true);
            if (rc != NativeCore.CCM_OK)
            {
                Schedule.Mark(Environment.TickCount64);
                Program.Log($"AutoRefresh: dispatch failed ({rc})");
            }
        }
    }

    internal static int RefreshAll(bool force)
    {
        lock (Sync)
        {
            if (!_queryStarted || !IsAvailable || App.IsExiting) return NativeCore.CCM_ERR_STATE;
            int rc = NativeCore.ccm_query_refresh_all(_core, force ? (byte)1 : (byte)0);
            if (rc == NativeCore.CCM_OK && force) Schedule.Mark(Environment.TickCount64);
            return rc;
        }
    }

    internal static bool RecoverSavedProviders()
    {
        lock (Sync)
        {
            if (_core == IntPtr.Zero || App.IsExiting) return false;
            var status = new NativeCore.ccm_config_load_status_v1
            {
                struct_size = (uint)Marshal.SizeOf<NativeCore.ccm_config_load_status_v1>()
            };
            if (NativeCore.ccm_core_load_config(_core, ref status) != NativeCore.CCM_OK || status.status != 0)
                return false;
            RefreshAll(true);
            return true;
        }
    }

    public static void Shutdown()
    {
        lock (Sync)
        {
            if (_core == IntPtr.Zero) return;
            try
            {
                if (_queryStarted)
                {
                    NativeCore.ccm_query_stop(_core);
                    _queryStarted = false;
                }
            }
            catch (Exception ex)
            {
                Program.Log("CoreRuntime.QueryStop", ex);
            }

            try
            {
                NativeCore.ccm_core_destroy(_core);
            }
            catch (Exception ex)
            {
                Program.Log("CoreRuntime.Destroy", ex);
            }
            finally
            {
                _core = IntPtr.Zero;
            }
        }
    }

    public static string GetLastErrorMessage()
    {
        lock (Sync) return _core == IntPtr.Zero ? _initError ?? string.Empty : NativeCore.LastError(_core);
    }

    private static void ShowStartupError(string message)
    {
        try
        {
            // Win32 MessageBox as reliable fallback before/around WinUI window lifecycle.
            MessageBoxW(IntPtr.Zero, message, "CCMonitor - Core 加载失败", 0x00000010 /* MB_ICONERROR */);
        }
        catch
        {
            // Ignore - error is already logged.
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
