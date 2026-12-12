using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Tray icon + low-quota balloon, matching the v2 shell (tray.c): a hidden Win32 window owns
/// the icon, left click raises the main window, right click opens a small menu, and a quota
/// window crossing 90% used pops a one-shot balloon (re-armed after 30 minutes).
/// </summary>
public static class TrayService
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_COMMAND = 0x0111;
    private const int ID_OPEN = 101;
    private const int ID_BAR = 102;
    private const int ID_EXIT = 103;
    private const int ID_OVERVIEW = 104;
    private const int ID_PERFORMANCE = 105;
    private const int ID_SAVER = 106;
    private const int ID_SETTINGS = 107;
    private const int ID_VAULT = 108;
    private const int NIM_ADD = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;
    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;
    private const int NIF_INFO = 0x10;
    private const int NIIF_INFO = 0x01;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;

    private static IntPtr _hwnd;
    private static IntPtr _icon;
    private static volatile bool _started;
    private static uint _taskbarCreated;
    private static bool _ownsIcon;
    private static int _checking;
    public static bool IsAvailable => _started && _hwnd != IntPtr.Zero;
    private static Timer? _quotaTimer;
    private static readonly HashSet<string> Alerted = new();
    private static DateTime _lastAlert = DateTime.MinValue;
    private static bool _hiddenHintShown;

    /// <summary>Bring the main window back after it was hidden to the tray.</summary>
    public static void OpenMainWindow()
    {
        try
        {
            var window = MainWindow.Instance;
            if (window == null) return;
            window.RestoreMainWindow();
        }
        catch (Exception ex)
        {
            Program.Log("TrayService.OpenMainWindow", ex);
        }
    }

    /// <summary>One-shot hint the first time the window is closed into the tray.</summary>
    public static void NotifyHiddenToTray()
    {
        if (_hiddenHintShown) return;
        _hiddenHintShown = true;
        ShowBalloon("CCMonitor 仍在运行", "已隐藏到托盘；右键托盘图标可打开主窗或退出");
    }

    public static void Start()
    {
        if (_hwnd != IntPtr.Zero || App.UiSmokeProfile is not null) return;
        try
        {
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = WndProcHook,
                hInstance = GetModuleHandle(null),
                lpszClassName = "CCMonitorTraySink",
            };
            RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(0, "CCMonitorTraySink", "CCMonitor tray", unchecked((int)0x80000000) /* WS_POPUP */,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Program.Log("TrayService.Start", new InvalidOperationException("CreateWindowEx failed"));
                return;
            }

            _icon = ExtractIcon(IntPtr.Zero, Environment.ProcessPath ?? string.Empty, 0);
            _ownsIcon = _icon != IntPtr.Zero && _icon != (IntPtr)1;
            if (!_ownsIcon) _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            AddIcon();

            _quotaTimer = new Timer(_ => CheckQuota(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        }
        catch (Exception ex)
        {
            Program.Log("TrayService.Start", ex);
        }
    }

    private static void AddIcon()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = _icon;
        data.szTip = "CCMonitor · 供应商余量";
        _started = Shell_NotifyIcon(NIM_ADD, ref data) || Shell_NotifyIcon(NIM_MODIFY, ref data);
        Program.Log(_started ? "TrayService: started" : "TrayService: no icon, disable hide-to-tray");
    }

    public static void Stop()
    {
        try
        {
            _quotaTimer?.Dispose();
            _quotaTimer = null;
            if (_started)
            {
                var data = NewData();
                Shell_NotifyIcon(NIM_DELETE, ref data);
            }
            if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
            _started = false;
            if (_ownsIcon) DestroyIcon(_icon);
            _icon = IntPtr.Zero;
            _ownsIcon = false;
        }
        catch (Exception ex)
        {
            Program.Log("TrayService.Stop", ex);
        }
    }

    private static NOTIFYICONDATA NewData()
    {
        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
        };
        return data;
    }

    private static void CheckQuota()
    {
        if (App.IsExiting || !_started || Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            if (DateTime.Now - _lastAlert < TimeSpan.FromMinutes(30)) return;

            var overview = AppServices.HostProviders.Merge(AppServices.Query.GetOverview());
            foreach (var provider in overview.Providers)
            {
                if (!provider.Enabled || !provider.HasCredentials || provider.IsError || provider.Status != 0) continue;
                double worst = provider.Windows.Count == 0
                    ? 0
                    : provider.Windows.Max(w => double.IsFinite(w.UsedPercent) ? w.UsedPercent : 0);
                if (worst < 90) continue;

                var key = $"{provider.Id}:{DateTime.Now:yyyyMMddHH}";
                if (Alerted.Contains(key)) continue;

                Alerted.Add(key);
                _lastAlert = DateTime.Now;
                ShowBalloon(provider.Name, $"余量仅剩 {Math.Max(0, 100 - worst):0}%");
                break;
            }

            if (Alerted.Count > 64) Alerted.Clear();
        }
        catch (Exception ex)
        {
            Program.Log("TrayService.CheckQuota", ex);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    private static void ShowBalloon(string title, string text)
    {
        if (!_started) return;
        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = title;
        data.szInfo = text;
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
        Program.Log($"TrayService: balloon {title} {text}");
    }

    private static void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        AppendMenu(menu, MF_STRING, ID_OPEN, "打开主窗");
        AppendMenu(menu, MF_STRING, ID_OVERVIEW, "总览");
        AppendMenu(menu, MF_STRING, ID_PERFORMANCE, "性能");
        AppendMenu(menu, MF_STRING, ID_VAULT, "密码本");
        AppendMenu(menu, MF_STRING, ID_SAVER, "屏保");
        AppendMenu(menu, MF_STRING, ID_SETTINGS, "设置");
        AppendMenu(menu, MF_STRING, ID_BAR,
            TaskbarBarWindow.IsOpen ? "关闭悬浮条" : "打开悬浮条");
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        AppendMenu(menu, MF_STRING, ID_EXIT, "退出");
        SetForegroundWindow(_hwnd);
        GetCursorPos(out var pt);
        var cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.x, pt.y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd == ID_OPEN)
        {
            OpenMainWindow();
        }
        else if (cmd == ID_EXIT)
        {
            MainWindow.Instance?.DispatcherQueue.TryEnqueue(App.RequestExit);
        }
        else if (cmd == ID_BAR)
        {
            if (TaskbarBarWindow.IsOpen) TaskbarBarWindow.Close();
            else TaskbarBarWindow.Open();
            var settings = UiSettings.Current;
            settings.BarEnabled = TaskbarBarWindow.IsOpen;
            if (!settings.TrySave()) ShowBalloon("悬浮条", "本次状态已切换，但未能保存到磁盘。");
        }
        else if (cmd == ID_OVERVIEW || cmd == ID_PERFORMANCE || cmd == ID_VAULT ||
                 cmd == ID_SAVER || cmd == ID_SETTINGS)
        {
            var key = cmd == ID_OVERVIEW ? "overview"
                : cmd == ID_PERFORMANCE ? "performance"
                : cmd == ID_VAULT ? "vault"
                : cmd == ID_SAVER ? "saver"
                : "settings";
            MainWindow.Instance?.ShowPage(key);
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_taskbarCreated != 0 && msg == _taskbarCreated && !App.IsExiting)
            {
                AddIcon();
                if (!_started && MainWindow.Instance?.AppWindow.IsVisible == false) OpenMainWindow();
                return IntPtr.Zero;
            }
            if (msg == WM_APP + 415)
            {
                MainWindow.Instance?.DispatcherQueue.TryEnqueue(App.RequestExit);
                return IntPtr.Zero;
            }
            if (msg == WM_TRAYICON)
            {
                var evt = (uint)(lParam.ToInt64() & 0xFFFF);
                if (evt == WM_LBUTTONUP)
                {
                    OpenMainWindow();
                }
                else if (evt == WM_RBUTTONUP)
                {
                    ShowMenu();
                }
                return IntPtr.Zero;
            }
            if (msg == WM_COMMAND && (int)wParam == ID_OPEN)
            {
                OpenMainWindow();
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Program.Log("TrayService.WndProc", ex);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate WndProcHook = WndProc;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string title, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr instance, string? exePath, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, int id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
}

