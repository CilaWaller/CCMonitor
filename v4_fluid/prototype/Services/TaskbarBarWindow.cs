using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Microsoft.Win32;

using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Net;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Taskbar floating bar, one layered window per taskbar.
/// Visuals follow the v2 pure-C build (v2_baseline/src/ui/bar_render.c): colored dot + provider
/// name + colored quota values on the left, a 2x2 system grid (CPU / RAM / CUDA / VRAM) on the right,
/// optional capsule background, Microsoft YaHei bold. A small software compositor writes straight
/// BGRA premultiplied pixels into a DIB and pushes them with UpdateLayeredWindow, so colored text
/// keeps its color (the earlier grey-only pass could not).
/// Left click opens the main window, drag moves the bar and the position is remembered.
/// </summary>
public static partial class TaskbarBarWindow
{
    /// <summary>任务栏点阵条目标宽度比例；预览页与真实条共用此值。</summary>
    public const double BarWidthRatio = 0.26;
    // v2 bar_int.h metrics, transcribed 1:1.
    private const int PadX = 12;
    private const int PadY = 4;
    private const int Dot = 7;
    private const int GapDot = 4;      // GAP1
    private const int GapLabel = 4;    // GAP2
    private const int SegGap = 12;     // SEG_GAP
    private const int GridGap = 10;    // GRID_GAP
    private const int ColGap = 10;     // GRID_GAP between the two metric columns
    private const int TrayGap = 10;
    private const int EmbedEdgePad = 10; // bar_int.h EMBED_EDGE_PAD
    private const int NativeDotCount = 5;
    private const int NativeDotSize = 3;
    private const int NativeDotGap = 2;
    private static int NativeDotsWidth => NativeDotCount * NativeDotSize + (NativeDotCount - 1) * NativeDotGap;
    private static int NativePctPixels(int fontPx) => Math.Clamp((int)Math.Round(fontPx * 0.68), 10, 18);

    /// <summary>Active visual style; refreshed from UiSettings at the start of every layout/paint.</summary>
    private static BarStyleSpec _style = BarStyleCatalog.Get("glass");
    private static List<Run>? _lastSegments;
    private static IReadOnlyList<PreviewSegment> _lastPreview = Array.Empty<PreviewSegment>();
    private static List<(string Label, string Value, int Color)> _lastSystem = new();

    private static void RefreshStyle() => _style = BarStyleCatalog.Get(UiSettings.Current.BarStyle);

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CAPTION = 0x00C00000;      // WS_BORDER | WS_DLGFRAME
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int GWLP_HWNDPARENT = -8;
    private const uint GA_PARENT = 1;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int SW_SHOWNA = 8;
    private const int SW_SHOWNOACTIVATE = 4;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;

    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_RBUTTONUP = 0x0205;

    // 纯文字版使用任务栏前景色。点阵和仪表皮肤由单独的像素画布合成。
    private static bool BareText => true;
    private static int NameColor => BareText
        ? (LightTaskbar() ? unchecked((int)0xFF1C1C21) : unchecked((int)0xFFF7F8FA))
        : unchecked((int)0xFFF7F8FA);
    private static int MutedColor => BareText
        ? (LightTaskbar() ? unchecked((int)0xFF5F5F6B) : unchecked((int)0xFFC3CAD4))
        : unchecked((int)0xFFC3CAD4);
    private static int FaintColor => BareText
        ? (LightTaskbar() ? unchecked((int)0xFF7A7A85) : unchecked((int)0xFF98A1AD))
        : unchecked((int)0xFF98A1AD);
    private static int LineColor => BareText
        ? (LightTaskbar() ? unchecked((int)0x24000000) : unchecked((int)0x38FFFFFF))
        : unchecked((int)0x38FFFFFF);
    // 悬浮条永远自带深色底：浅色页面/浅色任务栏上白字不再“消失”。
    private static int PlateColor => 0x0B0F16;
    private static int PlateEdge => 0xFFFFFF;


    /// <summary>Windows light taskbar needs dark text; dark taskbar needs light text.</summary>
    private static bool LightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int value) return value != 0;
        }
        catch
        {
            // registry unavailable: assume dark taskbar
        }
        return false;
    }

    private sealed class Bar
    {
        public IntPtr Hwnd;
        public IntPtr Taskbar;
    }

    private static readonly ConcurrentDictionary<IntPtr, Bar> Bars = new();
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;
    private static int _refreshGate;
    private static bool _open;

    /// <summary>
    /// SetParent 到任务栏被系统拒绝后置位，后续不再重试（只影响本次进程生命周期）。
    /// 见 EmbedIntoTaskbar 的 remarks。
    /// </summary>
    private static bool _embedDisabled;
    private static bool _classRegistered;

    private static IntPtr _dragHwnd = IntPtr.Zero;
    private static POINT _dragStartCursor;
    private static RECT _dragStartRect;
    private static bool _dragMoved;

    public static bool IsOpen => _open;
    public static string StateText => !_open ? "已关闭"
        : Bars.IsEmpty ? "等待任务栏"
        : _embedDisabled ? "嵌入失败" : "已打开";

    /// <summary>
    /// 真实悬浮条在屏幕上的矩形。设置页用它直接抓屏做预览，
    /// 避免 XAML 手绘一套「看起来像」但字体/间距/胶囊都不一致的假预览。
    /// </summary>
    public static bool TryGetBarScreenRect(out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        if (!_open) return false;
        try
        {
            // 多屏时 Bars 可能同时有一条主屏任务栏和一条副屏任务栏。
            // 设置页预览只应抓主屏那条；以前取字典第一项，副屏坐标在
            // 虚拟桌面之外，BitBlt 抓不到就回退成 XAML 假预览，正是
            // 「预览和实际不一样」的根因。
            int screenW = Math.Max(1, GetSystemMetrics(0));
            int screenH = Math.Max(1, GetSystemMetrics(1));
            RECT fallback = default;
            bool hasFallback = false;

            foreach (var bar in Bars.Values)
            {
                if (bar.Hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(bar.Hwnd, out var rect)) continue;
                int w = Math.Max(0, rect.Right - rect.Left);
                int h = Math.Max(0, rect.Bottom - rect.Top);
                if (w < 8 || h < 8) continue;
                if (!hasFallback) { fallback = rect; hasFallback = true; }

                int cx = (rect.Left + rect.Right) / 2;
                int cy = (rect.Top + rect.Bottom) / 2;
                if (cx >= 0 && cy >= 0 && cx < screenW && cy < screenH)
                {
                    x = rect.Left;
                    y = rect.Top;
                    width = w;
                    height = h;
                    return true;
                }
            }

            if (hasFallback)
            {
                x = fallback.Left;
                y = fallback.Top;
                width = Math.Max(0, fallback.Right - fallback.Left);
                height = Math.Max(0, fallback.Bottom - fallback.Top);
                return width >= 8 && height >= 8;
            }
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.TryGetBarScreenRect", ex);
        }
        return false;
    }

    /// <summary>
    /// 直接捕获主屏悬浮条窗口自身的像素（PrintWindow），不依赖桌面抓屏。
    /// 任务栏条可能被任务栏或其它窗口覆盖，BitBlt 只会抓到背景；
    /// PrintWindow 拿到的就是这条窗口实际绘制的内容。
    /// </summary>
    public static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? CapturePrimaryBar()
    {
        if (!_open) return null;
        try
        {
            IntPtr fallback = IntPtr.Zero;
            IntPtr primaryCandidate = IntPtr.Zero;
            RECT primaryRect = default;
            int screenW = GetSystemMetrics(0);
            int screenH = GetSystemMetrics(1);

            foreach (var bar in Bars.Values)
            {
                if (bar.Hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(bar.Hwnd, out var rect)) continue;
                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width < 8 || height < 8) continue;
                if (fallback == IntPtr.Zero) fallback = bar.Hwnd;

                // 多显示器时 Bars 的枚举顺序不保证主屏在前；设置页预览要抓
                // 主屏任务栏那一条，否则会抓到副屏上空的一条。
                bool onPrimary = rect.Left >= 0 && rect.Top >= 0 &&
                    rect.Right <= screenW && rect.Bottom <= screenH;
                if (onPrimary && (primaryCandidate == IntPtr.Zero || rect.Left < primaryRect.Left))
                {
                    primaryCandidate = bar.Hwnd;
                    primaryRect = rect;
                }
            }

            if (primaryCandidate != IntPtr.Zero)
            {
                int width = primaryRect.Right - primaryRect.Left;
                int height = primaryRect.Bottom - primaryRect.Top;
                var shot = ScreenCapture.Capture(primaryRect.Left, primaryRect.Top, width, height);
                if (shot is not null) return shot;
            }

            foreach (var bar in Bars.Values)
            {
                if (bar.Hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(bar.Hwnd, out var rect)) continue;
                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width < 8 || height < 8) continue;
                var shot = ScreenCapture.Capture(rect.Left, rect.Top, width, height);
                if (shot is not null) return shot;
            }

            return fallback == IntPtr.Zero ? null : ScreenCapture.CaptureWindow(fallback);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.CapturePrimaryBar", ex);
            return null;
        }
    }

    /// <summary>Force an immediate repaint (settings changes: system grid / capsule / opacity / font).</summary>
    public static void Repaint()
    {
        if (!_open) return;
        try
        {
            EnsureBars();
            RefreshAll();
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.Repaint", ex);
        }
    }

    /// <summary>Read-only snapshot of what the bar currently shows (also used by the page preview).</summary>
    public static (IReadOnlyList<(string Text, int Color)> Segments, IReadOnlyList<(string Label, string Value, int Color)> System) Snapshot()
    {
        var data = PreviewData();
        return (FlattenPreview(data.Preview), data.System);
    }

    /// <summary>设置页预览的统一数据源；在线时直接复用任务栏线程刚算好的缓存。</summary>
    public static (IReadOnlyList<PreviewSegment> Preview, IReadOnlyList<(string Label, string Value, int Color)> System) PreviewData()
    {
        // 悬浮条每 2 s 已经在后台算好一份 _lastPreview/_lastSystem；设置页
        // 预览直接复用这份，别在 UI 线程再打一次 core/宿主查询。任务栏
        // 未打开时缓存为空，才走一次同步取样（首屏回退路径）。
        if (_open && _lastPreview.Count > 0 && _lastSystem.Count > 0)
            return (_lastPreview, _lastSystem);

        RefreshStyle();
        int fontPx = FontPixels();
        return (PreviewSegments(), SystemCells(fontPx));
    }

    private static List<(string Text, int Color)> FlattenPreview(IReadOnlyList<PreviewSegment> preview)
    {
        var segs = new List<(string, int)>();
        foreach (var seg in preview)
        {
            segs.Add((seg.Name, NameColor));
            foreach (var v in seg.Values) segs.Add((v.Text, v.Color));
        }
        if (segs.Count == 0) segs.Add(("等待数据…", MutedColor));
        return segs;
    }

    /// <summary>One provider segment of the strip (dot + name + colored values).</summary>
    public sealed record PreviewSegment(string Name, IReadOnlyList<(string Text, int Color)> Values);

    /// <summary>
    /// 与在线悬浮条完全同源的分段数据，供设置页预览使用。
    /// 每个供应商一段，段内是该供应商各窗口的「标签 + 百分比」，颜色按用量分档。
    /// </summary>
    public static IReadOnlyList<PreviewSegment> PreviewSegments()
    {
        if (_open && _lastPreview.Count > 0) return _lastPreview;
        RefreshStyle();
        return ToPreviewSegments(SegmentRuns(FontPixels()));
    }

    /// <summary>把 SegmentRuns 的结果拆成供应商段，供 #30 点阵卡片复用。</summary>
    private static IReadOnlyList<PreviewSegment> ToPreviewSegments(IReadOnlyList<Run> runs)
    {
        var list = new List<PreviewSegment>();
        string? name = null;
        var values = new List<(string, int)>();
        foreach (var run in runs)
        {
            if (run.IsFlag) continue;   // 国旗不是文字段，预览用单独的旗标展示
            if (run.IsName)
            {
                if (name is not null)
                    list.Add(new PreviewSegment(name, values));
                name = run.Text;
                values = new List<(string, int)>();
                continue;
            }
            values.Add((run.Text, run.Color));
        }
        if (name is not null)
            list.Add(new PreviewSegment(name, values));
        return list;
    }

    /// <summary>
    /// 设置页「显示内容」的统一取样：系统项 + 供应商项。
    /// 两套版式的样张都从这里取值，开关一变两套样张一起变。
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> PreviewItems()
    {
        RefreshStyle();
        var items = new List<(string, string)>();
        var data = PreviewData();
        foreach (var cell in data.System)
            items.Add((cell.Label, cell.Value));
        foreach (var segment in data.Preview)
        {
            var values = string.Join("/", segment.Values.Take(3).Select(v => v.Text));
            items.Add((segment.Name, values));
        }
        return items;
    }

    public static bool IsLightTaskbar() => LightTaskbar();

    public static int NameColorArgb => NameColor;

    public static int MutedColorArgb => MutedColor;

    /// <summary>Horizontal position of the primary strip as 0..100 (null when closed).</summary>
    public static int? HorizontalPercent()
    {
        try
        {
            var bar = Bars.Values.FirstOrDefault(b => b.Hwnd != IntPtr.Zero);
            if (bar == null) return null;
            if (!GetWindowRect(bar.Taskbar, out var taskbar) || !GetWindowRect(bar.Hwnd, out var own)) return null;
            const int leftMargin = 8;
            const int trayReserve = 260;
            int span = (taskbar.Right - taskbar.Left) - (own.Right - own.Left) - leftMargin - trayReserve;
            if (span <= 0) return 50;
            int pct = (int)Math.Round((own.Left - taskbar.Left - leftMargin) * 100.0 / span);
            return Math.Clamp(pct, 0, 100);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.HorizontalPercent", ex);
            return null;
        }
    }

    /// <summary>Moves the strip along the taskbar (0 = left edge, 100 = right edge).</summary>
    public static void SetHorizontalPercent(int percent)
    {
        try
        {
            foreach (var bar in Bars.Values)
            {
                if (bar.Hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(bar.Taskbar, out var taskbar) || !GetWindowRect(bar.Hwnd, out var own)) continue;
                const int leftMargin = 8;
                const int trayReserve = 260;
                int width = own.Right - own.Left;
                int span = Math.Max(0, (taskbar.Right - taskbar.Left) - width - leftMargin - trayReserve);
                int x = taskbar.Left + leftMargin + (int)Math.Round(span * Math.Clamp(percent, 0, 100) / 100.0);
                /* 只有真正嵌进任务栏（WS_CHILD）时才用父窗口客户区坐标；
                 * 嵌入失败时窗口是顶层弹窗，坐标必须是屏幕坐标。
                 * 这里必须写入**计算出的目标 x**，不能写当前 own.Left：
                 * 旧实现写 own.Left 等于没有移动，两种版式的位置滑杆都会失效。 */
                bool embedded = GetAncestor(bar.Hwnd, GA_PARENT) == bar.Taskbar;
                if (embedded)
                {
                    var origin = new POINT();
                    if (ClientToScreen(bar.Taskbar, ref origin))
                    {
                        UiSettings.Current.BarX = x - origin.x;
                        UiSettings.Current.BarY = own.Top - origin.y;
                    }
                }
                else
                {
                    UiSettings.Current.BarX = x;
                    UiSettings.Current.BarY = own.Top;
                }
                PositionAndPaint(bar);
            }
            UiSettings.Current.Save();
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.SetHorizontalPercent", ex);
        }
    }

    public static void Open()
    {
        if (_open || App.UiSmokeProfile is not null || App.IsExiting) return;

        try
        {
            _embedDisabled = false;
            _open = true;
            EnsureBars();
            // 首帧取样（core + 宿主插件）可能走网络，不能占着主窗口 UI 线程。
            // 先把任务栏窗口建好，数据/点阵绘制交给后台，2 s 定时器随后接管。
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { RefreshAll(); }
                catch (Exception ex) { Program.Log("TaskbarBarWindow.Open.Refresh", ex); }
            });

            // Recreate Explorer children on a thread with a Win32 message loop.
            // Keep samples off the dispatcher, including after Explorer restarts.
            _timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += (timer, args) =>
            {
                if (!_open || timer != _timer || App.IsExiting) return;
                try
                {
                    EnsureBars();
                    _ = Task.Run(() =>
                    {
                        if (!_open || timer != _timer || App.IsExiting) return;
                        try { RefreshAll(); }
                        catch (Exception ex) { Program.Log("TaskbarBarWindow.Sample", ex); }
                    });
                }
                catch (Exception ex) { Program.Log("TaskbarBarWindow.Tick", ex); }
            };
            _timer.Start();

            Program.Log("TaskbarBarWindow: opened");
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.Open", ex);
            Close();
        }
    }

    public static void Close()
    {
        try
        {
            _open = false;
            _timer?.Stop();
            _timer = null;
            foreach (var entry in Bars.Values)
            {
                try { DestroyWindow(entry.Hwnd); } catch { /* already gone */ }
            }
            Bars.Clear();
            Program.Log("TaskbarBarWindow: closed");
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.Close", ex);
        }
        finally
        {
            _open = false;
        }
    }

    // --------------------------- windows ---------------------------

    private static void EnsureBars()
    {
        if (!_open) return;

        var taskbars = EnumerateTaskbars();
        // v2 bar_embed.c rebuilds on taskbar loss: a dead window must be dropped
        // so the 2 s timer recreates it (Explorer restart destroys the child).
        foreach (var hwnd in Bars.Keys.Where(h => !taskbars.Contains(h) || !IsWindow(Bars[h].Hwnd)).ToList())
        {
            try { DestroyWindow(Bars[hwnd].Hwnd); } catch { /* ignore */ }
            Bars.TryRemove(hwnd, out _);
        }

        foreach (var taskbar in taskbars)
        {
            if (!Bars.ContainsKey(taskbar)) CreateBar(taskbar);
        }
    }

    private static void CreateBar(IntPtr taskbar)
    {
        try
        {
            EnsureClass();
            var hwnd = CreateWindowEx(
                WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                "CCMonitorTaskbarBar", "CCMonitor 悬浮条", WS_POPUP,
                0, 0, 320, 34,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                Program.Log("TaskbarBarWindow.CreateBar", new InvalidOperationException("CreateWindowEx failed"));
                return;
            }

            Bars[taskbar] = new Bar { Hwnd = hwnd, Taskbar = taskbar };
            // 关键：把任务栏设成悬浮条的 owner（不是 parent）。任务栏本身
            // 处在比普通 topmost 更高的 window band，单纯 SetWindowPos
            // HWND_TOPMOST 仍会被它盖住；owned window 则始终绘制在 owner 之上。
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, taskbar);
            // 建窗时只做嵌入，不要在这里跑 SegmentRuns/SystemCells：启动时
            // 每个任务栏都同步查一次 core，会把主窗口卡住。首次绘制交给
            // Open() 末尾的 Task.Run(RefreshAll) 或后续 2 s 定时器。
            EmbedIntoTaskbar(Bars[taskbar]);
            // 只有真正挂到任务栏下的 WS_CHILD 才显示；嵌入失败时保持隐藏，
            // 不再用 owner-popup 冒充原生条（那会可移动、点击任务栏后消失）。
            if (GetAncestor(hwnd, GA_PARENT) == taskbar)
                ShowWindow(hwnd, SW_SHOWNA);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.CreateBar", ex);
        }
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = WndProcHook,
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = GetModuleHandle(null),
            hIcon = IntPtr.Zero,
            hCursor = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszMenuName = null,
            lpszClassName = "CCMonitorTaskbarBar",
            hIconSm = IntPtr.Zero,
        };
        if (RegisterClassEx(ref wc) == 0)
        {
            Program.Log("TaskbarBarWindow.EnsureClass", new InvalidOperationException("RegisterClassEx failed"));
        }
        _classRegistered = true;
    }

    private static void RefreshAll()
    {
        if (!_open || App.IsExiting || _dragHwnd != IntPtr.Zero) return;
        // 首帧 Open、2 s 定时器和设置页 Repaint 都可能同时触发；只允许
        // 一个线程取样/绘制，后来的直接跳过，下一拍再补，避免 UI 线程
        // 和任务栏线程叠着做 core 查询。
        if (Interlocked.CompareExchange(ref _refreshGate, 1, 0) != 0) return;
        try
        {
            RefreshStyle();
            // IP 归属 10 分钟过期一次；这里只判过期+起后台任务，绘制不等网络。
            if (App.UiSmokeProfile is null && UiSettings.Current.BarShowIp) IpGeoService.KickIfStale();
            // 多显示器时 Bars 里可能有多条任务栏；采样只做一次，再把同一份
            // 数据喂给每条 bar。以前每条 bar 都各自 Sample 一次，双屏就是
            // 两次 PDH + 两次 core 查询，正好凑成每 2 s 一个 100 ms 尖峰。
            int fontPx = FontPixels();
            var segs = SegmentRuns(fontPx);
            _lastSegments = segs;
            _lastPreview = ToPreviewSegments(segs);
            var grid = SystemCells(fontPx);
            _lastSystem = grid;
            foreach (var entry in Bars.Values)
            {
                PositionAndPaint(entry, fontPx, segs, grid);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshGate, 0);
        }
    }

    // --------------------------- layout + paint ---------------------------

    private static int FontPixels()
    {
        var settings = UiSettings.Current;
        double scale = BarStyleCatalog.Get(settings.BarStyle).SizeScale;
        int basePx = settings.BarFontSize > 0 ? Math.Clamp(settings.BarFontSize, 8, 20) : 12;
        // GDI 字号是物理像素；4K/150% 任务栏上必须乘 DPI，
        // 否则「原生嵌字」会比任务栏图标还小，浅色底上更看不清。
        int dpi = 96;
        try
        {
            var first = Bars.Values.FirstOrDefault();
            if (first is not null) dpi = (int)GetDpiForWindow(first.Taskbar);
        }
        catch { }
        double dpiScale = Math.Clamp(dpi / 96.0, 1.0, 3.0);
        return Math.Clamp((int)Math.Round(basePx * scale * dpiScale), 10, 22);
    }

    private static void PositionAndPaint(Bar entry)
    {
        int fontPx = FontPixels();
        PositionAndPaint(entry, fontPx, SegmentRuns(fontPx), SystemCells(fontPx));
    }

    private static void PositionAndPaint(
        Bar entry,
        int fontPx,
        List<Run> segs,
        List<(string Label, string Value, int Color)> grid)
    {
        try
        {
            // Never show a failed WS_CHILD as a free-floating topmost window.
            if (!_open || App.IsExiting || !IsWindow(entry.Hwnd) ||
                GetAncestor(entry.Hwnd, GA_PARENT) != entry.Taskbar) return;
            RefreshStyle();
            if (_style.Tiles)
            {
                PositionAndPaintTiles(entry, grid, _style);
                return;
            }
            // 单行点阵样式只保留一排供应商点阵 + 百分比；右侧系统网格会让
            // 条变成两行，和「低注意力、一排」的目标冲突，因此这里清空。
            if (_style.SingleRow && grid.Count > 0)
                grid = new List<(string Label, string Value, int Color)>();
            if (!GetWindowRect(entry.Taskbar, out var rect)) return;

            var settings = UiSettings.Current;
            bool capsule = settings.BarCapsule;
            int opacity = Math.Clamp(settings.BarOpacity, 30, 100);

            // Each grid cell is user-selectable now, so the block can hold 0..4 cells:
            // measure two-column widths generically instead of assuming a 2x2 square.
            var colW = new int[2];
            for (int i = 0; i < grid.Count; i++)
            {
                int w = Measure(grid[i].Label, fontPx) + GapLabel + Measure(grid[i].Value, fontPx);
                colW[i % 2] = Math.Max(colW[i % 2], w);
            }
            int gridWidth = grid.Count == 0
                ? 0
                : (grid.Count > 1 ? colW[0] + ColGap + colW[1] : colW[0]);

            // v2 bar_render.c: the bar never grows past the work area; quota
            // segments wrap greedily instead, and an oversized segment is cut
            // down to the available row width.
            int maxW = Math.Max(300, rect.Right - rect.Left - 40);
            maxW = Math.Min(maxW, 1240);

            // 先按「供应商整段 + 系统网格」算一次自然宽度，再决定可用的
            // 左侧宽度。旧实现先用一个被网格挤到 40px 的 avail 去 wrap，
            // 结果供应商段全被裁成 40px，任务栏上只剩右侧几个百分比，
            // 看起来就像「预览有名字、实际只有数字」。
            int desiredLeft = TotalSegmentWidth(segs);
            int rightW = gridWidth > 0 ? GridGap + gridWidth : 0;
            // 不再把左侧压到 maxW 的 58%：原生版式需要把 OCG/Codex/M220
            // 三段都完整露出来，否则最后一段永远被省略号切掉。
            int leftCap = Math.Max(220, maxW - rightW - PadX * 2);
            int width = PadX * 2 + Math.Min(desiredLeft, leftCap) + rightW + (capsule ? 6 : 0);
            width = Math.Clamp(width, 220, maxW);
            int avail = Math.Max(40, width - PadX * 2 - rightW - (capsule ? 6 : 0));
            var lines = WrapSegments(segs, fontPx, avail);

            int leftW = 0;
            foreach (var line in lines) leftW = Math.Max(leftW, line.Width);
            leftW = Math.Min(leftW, avail);

            width = Math.Min(maxW, PadX * 2 + Math.Max(leftW, desiredLeft) + rightW);
            width = Math.Max(180, width);

            int rowH = _style.IsStacked ? fontPx * 2 + 8 : fontPx + 6;
            int contentH = lines.Count * rowH + (lines.Count - 1) * 2;
            // The grid can be taller than the segment column (four cells -> two
            // rows), so the bar height has to follow whichever side needs more.
            int gridRows = grid.Count == 0 ? 0 : (grid.Count + 1) / 2;
            int gridH = gridRows == 0 ? 0 : gridRows * (fontPx + 4) + (gridRows - 1) * 2;
            int barH = Math.Max(26, Math.Max(contentH, gridH) + PadY * 2);
            barH = Math.Min(barH, Math.Max(26, rect.Bottom - rect.Top - 2));
            // 套餐余量三段在 40px 任务栏里会换到第二行；至少给 44px，
            // 否则 M220 那行会被胶囊底边切掉（4.5.0 的原始观感）。
            barH = Math.Max(barH, 44);

            if (!GetClientRect(entry.Taskbar, out var taskbarClient)) return;
            int clientW = taskbarClient.Right - taskbarClient.Left;
            int clientH = taskbarClient.Bottom - taskbarClient.Top;
            int cx = Math.Clamp(settings.BarX >= 0 ? settings.BarX : EmbedEdgePad,
                0, Math.Max(0, clientW - width));
            int cy = Math.Max(0, (clientH - barH) / 2);
            if (!_open || GetAncestor(entry.Hwnd, GA_PARENT) != entry.Taskbar) return;
            SetWindowPos(entry.Hwnd, HWND_TOP, cx, cy, width, barH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Paint(entry.Hwnd, width, barH, cx, cy, fontPx, capsule, opacity, lines, grid);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.PositionAndPaint", ex);
        }
    }

    public sealed record TileData(string Label, string Value, double Percent, int Color);

    /// <summary>
    /// 用户参考图样式：深色独立卡片，每格一个小指标；顶部标签、底部大值、
    /// 底部两行点阵。它仍然是任务栏上的一个原生 layered window，不引入
    /// 可拖动胶囊，也不替换原有透明版式。
    ///
    /// 4.6.17：卡片不再“横向拉宽、纵向固定”。以任务栏客户区高度为唯一基准，
    /// 卡片宽/高、圆角、内边距、标签字号、数值字号、点阵尺寸/间距、卡片间距
    /// 全部按同一个 uiScale 等比例缩放；宽度只做可用宽度上限保护，不再用
    /// 固定 112px 宽度硬套不同任务栏。数值放在点阵上方，避免与点阵重叠。
    /// </summary>
    private const double TileBaseCardW = 112.0;
    private const double TileBaseCardH = 54.0;
    private const double TileBaseBarH = 64.0;   // 卡片 54 + 上下 outer 5×2
    private const double TileBaseOuter = 5.0;
    private const double TileBaseGap = 6.0;

    private static void PositionAndPaintTiles(Bar entry,
        IReadOnlyList<(string Label, string Value, int Color)> system, BarStyleSpec style)
    {
        try
        {
            var tiles = BuildTiles(system);
            int count = Math.Max(1, tiles.Count);

            if (!GetWindowRect(entry.Taskbar, out var rect)) return;
            EmbedIntoTaskbar(entry);
            var origin = new POINT();
            if (!ClientToScreen(entry.Taskbar, ref origin)) return;
            bool embedded = GetAncestor(entry.Hwnd, GA_PARENT) == entry.Taskbar;
            if (!GetClientRect(entry.Taskbar, out var taskbarClient)) return;

            int clientW = Math.Max(1, taskbarClient.Right - taskbarClient.Left);
            int clientH = Math.Max(1, taskbarClient.Bottom - taskbarClient.Top);

            var settings = UiSettings.Current;
            // 不设固定比例上限：只给任务栏两侧留 20px 边距，条目按自然尺寸排布。
            int maxW = Math.Max(160, clientW - 20);
            int edge = Math.Clamp((int)Math.Round(clientH * 0.035), 2, 6);
            var metrics = TileMetrics.For(style, count, clientH - edge * 2, maxW, settings.BarShowIp);
            int width = metrics.Width, barH = metrics.Height;
            string flagCode = settings.BarShowIp && App.UiSmokeProfile is null
                ? IpGeoService.Current.CountryCode : string.Empty;

            int cx, cy;
            if (embedded)
            {
                cx = settings.BarX >= 0
                    ? Math.Clamp(settings.BarX, 0, Math.Max(0, clientW - width))
                    : EmbedEdgePad;
                cy = Math.Max(0, (clientH - barH) / 2);
            }
            else
            {
                int x = settings.BarX >= 0
                    ? Math.Clamp(settings.BarX, rect.Left, Math.Max(rect.Left, rect.Right - width))
                    : AutoX(entry.Taskbar, rect, width);
                int y = rect.Top + Math.Max(0, (rect.Bottom - rect.Top - barH) / 2);
                if (settings.BarY >= 0 && settings.BarY >= rect.Top && settings.BarY <= rect.Bottom - barH)
                    y = settings.BarY;
                cx = x;
                cy = y;
            }

            SetWindowPos(entry.Hwnd,
                embedded ? HWND_TOP : HWND_TOPMOST,
                cx, cy, width, barH,
                embedded
                    ? SWP_NOACTIVATE | SWP_SHOWWINDOW
                    : SWP_NOACTIVATE | SWP_SHOWWINDOW);
            PaintTiles(entry.Hwnd, cx, cy, tiles, metrics, flagCode, style);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.PositionAndPaintTiles", ex);
        }
    }

    private static List<TileData> BuildTiles(
        IReadOnlyList<(string Label, string Value, int Color)>? system = null,
        IReadOnlyList<PreviewSegment>? preview = null)
    {
        var tiles = new List<TileData>();
        foreach (var cell in system ?? SystemCells(FontPixels()))
        {
            string label = cell.Label switch
            {
                "CUDA" => "GPU",
                "VRAM" => "VRAM",
                _ => cell.Label,
            };
            tiles.Add(new TileData(TileLabel(label), cell.Value, ParsePercent(cell.Value), cell.Color));
        }

        // RefreshAll 已经算过一次 SegmentRuns；这里复用，避免 #30 点阵卡片
        // 再触发一次 core/HostProvider 查询（双查询会让任务栏线程周期性卡顿）。
        // 上限跟随 core 的容量（CCM_PROVIDER_MAX=16）+ 系统指标，旧代码写死
        // 8/12 会把后来添加的供应商直接丢掉。
        const int MaxTiles = 20;
        foreach (var segment in preview ?? (_lastPreview.Count > 0 ? _lastPreview : PreviewSegments()))
        {
            if (tiles.Count >= MaxTiles) break;
            // Name is a display label, not an account id. Never revive another
            // account's cached number when two accounts share a short label.
            var value = segment.Values.LastOrDefault(v =>
                !string.IsNullOrEmpty(v.Text) && v.Text.Any(char.IsDigit));
            if (string.IsNullOrEmpty(value.Text))
            {
                tiles.Add(new TileData(TileLabel(segment.Name), "—", 0, MutedColor));
                continue;
            }

            // Money has no percentage scale. Only percentage labels drive a gauge.
            var fraction = value.Text.Contains('%') ? ParsePercent(value.Text) : 0;
            tiles.Add(new TileData(TileLabel(segment.Name), value.Text, fraction, value.Color));
        }

        if (tiles.Count == 0)
            tiles.Add(new TileData("WAIT", "—", 0, unchecked((int)0xFF9A9AA4)));
        return tiles.Take(MaxTiles).ToList();
    }

    private static string TileLabel(string text)
    {
        string value = (text ?? string.Empty).Trim();
        if (value.Length == 0) return "—";
        return value.Length <= 4 ? value.ToUpperInvariant() : value[..4].ToUpperInvariant();
    }

    private static double ParsePercent(string text)
    {
        var digits = new StringBuilder();
        foreach (char c in text ?? string.Empty)
        {
            if (char.IsDigit(c) || c == '.') digits.Append(c);
            else if (digits.Length > 0) break;
        }
        return double.TryParse(digits.ToString(), out var value) ? Math.Clamp(value, 0, 100) : 0;
    }

    private static void PaintTiles(IntPtr hwnd, int x, int y, List<TileData> tiles,
        TileMetrics metrics, string flagCode, BarStyleSpec style)
    {
        int width = metrics.Width, height = metrics.Height;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = 40,
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
                biSizeImage = (uint)(width * height * 4),
            },
        };
        IntPtr bits;
        var dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        var oldBitmap = SelectObject(memDc, dib);
        try
        {
            if (bits == IntPtr.Zero || dib == IntPtr.Zero) return;
            var buffer = RenderTileBuffer(memDc, tiles, metrics, flagCode, style, LightTaskbar());
            Marshal.Copy(buffer, 0, bits, width * height);
            var size = new SIZE { cx = width, cy = height };
            var src = new POINT { x = 0, y = 0 };
            var dst = new POINT { x = x, y = y };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA,
            };
            UpdateLayeredWindow(hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.PaintTiles", ex);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // 任务栏和设置页的离屏预览共用这一份原生画布。调用方只负责显示合成结果。
    private static int[] RenderTileBuffer(IntPtr memDc, List<TileData> tiles, TileMetrics metrics,
        string flagCode, BarStyleSpec style, bool light)
    {
        try
        {
            var plugin=BarPluginLoader.Resolve(style.Renderer);
            var frame=plugin?.Render(memDc,tiles,metrics,flagCode,style,light);
            if(frame?.Length==metrics.Width*metrics.Height)return frame;
        }
        catch(Exception e){ BarPluginLoader.Reject(style.Renderer,e); }
        var fallback=new int[metrics.Width*metrics.Height];
        DrawText(fallback,metrics.Width,metrics.Height,memDc,"CCMonitor",Math.Max(8,metrics.Height/3),4,4,
            light?unchecked((int)0xff172338):-1,255,"Segoe UI");
        return fallback;
    }

    public static void FillRoundRectAt(int[] dst, int dw, int dh, int x, int y,
        int w, int h, int radius, int rgb, int alpha)
    {
        if (w <= 0 || h <= 0 || alpha <= 0) return;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int yy = 0; yy < h; yy++)
        {
            for (int xx = 0; xx < w; xx++)
            {
                double d = RoundSdf(xx, yy, w, h, radius);
                double cov = Math.Clamp(0.5 - d, 0, 1);
                int a2 = (int)Math.Round(alpha * cov);
                if (a2 > 0) BlendPixel(dst, dw, dh, x + xx, y + yy, r, g, b, a2);
            }
        }
    }

    public static void FillBlock(int[] dst, int dw, int dh, int x, int y,
        int size, int argb, int alpha)
    {
        int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
        for (int yy = 0; yy < size; yy++)
            for (int xx = 0; xx < size; xx++)
                BlendPixel(dst, dw, dh, x + xx, y + yy, r, g, b, alpha);
    }

    /// <summary>bar_embed.c equivalent: reparent the strip into Shell_TrayWnd as a child.</summary>
    /// <remarks>
    /// 26H2 的任务栏只接受“同等或更高完整性”的 SetParent。实测中完整性（Medium）
    /// 进程可以成功；失败时 err=5 的进程是被从带 Low Mandatory Level 标签的目录启动，
    /// 以 Low 完整性运行，不能把窗口挂到 Medium 的任务栏。之前误判成“必须管理员”，
    /// 才留下了可拖动的 owner-popup 贴附分支。这里失败后直接隐藏，不再伪装成原生条。
    /// 复现：icacls &lt;exe&gt; 查看 Mandatory Label；把程序放到普通目录再启动即可。
    /// </remarks>
    private static void EmbedIntoTaskbar(Bar entry)
    {
        if (_embedDisabled) return;
        try
        {
            if (!IsWindow(entry.Hwnd) || !IsWindow(entry.Taskbar)) return;
            if (GetAncestor(entry.Hwnd, GA_PARENT) == entry.Taskbar) return;

            // 必须先把样式改成 WS_CHILD，再 SetParent。Win32 原生示例
            // bar_embed.c 就是这个顺序；反过来（先 SetParent 后改样式）
            // 在 26H2 会把窗口留成 owned popup，看起来“嵌入了”但仍可拖动。
            var style = GetWindowLongPtr(entry.Hwnd, GWL_STYLE).ToInt64();
            style = (style | WS_CHILD | WS_VISIBLE) & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME);
            SetWindowLongPtr(entry.Hwnd, GWL_STYLE, (IntPtr)style);

            var previous = SetParent(entry.Hwnd, entry.Taskbar);
            var err = Marshal.GetLastWin32Error();
            var newStyle = GetWindowLongPtr(entry.Hwnd, GWL_STYLE).ToInt64();
            bool isChild = (newStyle & WS_CHILD) != 0;
            if (!isChild || GetAncestor(entry.Hwnd, GA_PARENT) != entry.Taskbar)
            {
                // 回滚成顶层窗口，避免留下“WS_CHILD 但无 parent”的黑条。
                long rollback = GetWindowLongPtr(entry.Hwnd, GWL_STYLE).ToInt64();
                rollback = (rollback | WS_POPUP | WS_VISIBLE) & ~WS_CHILD;
                SetWindowLongPtr(entry.Hwnd, GWL_STYLE, (IntPtr)rollback);
                SetWindowPos(entry.Hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                _embedDisabled = true;
                ShowWindow(entry.Hwnd, 0);
                Program.Log("TaskbarBarWindow.EmbedIntoTaskbar",
                    new InvalidOperationException(
                        $"原生嵌入失败 (SetParent prev={previous}, err={err}, child={isChild})；进程可能以 Low 完整性运行，已隐藏悬浮条。"));
                return;
            }

            // Commit the style change, otherwise the window keeps its top-level
            // surface while being a child and can render as a black strip.
            SetWindowPos(entry.Hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            // v2 embed_ensure: click-through + layered so the strip never eats
            // taskbar clicks. The price is that the bar itself is no longer a
            // mouse target (position moves to the settings slider).
            long ex = GetWindowLongPtr(entry.Hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(entry.Hwnd, GWL_EXSTYLE,
                (IntPtr)(ex | WS_EX_TRANSPARENT | WS_EX_LAYERED));
            ShowWindow(entry.Hwnd, SW_SHOWNOACTIVATE);
            Program.Log("TaskbarBarWindow: embedded into taskbar");
        }
        catch (Exception ex)
        {
            _embedDisabled = true;
            ShowWindow(entry.Hwnd, 0);
            Program.Log("TaskbarBarWindow.EmbedIntoTaskbar", ex);
        }
    }

    private static int AutoX(IntPtr taskbar, RECT rect, int width)
    {
        var x = rect.Right - width - 210;
        var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && GetWindowRect(tray, out var trayRect))
        {
            x = trayRect.Left - width - TrayGap;
        }
        return Math.Max(rect.Left + 8, x);
    }

    private sealed class Run
    {
        public string Text = string.Empty;
        public int Color;
        public bool IsName;
        public bool IsDots;
        public bool IsFlag;
        public string FlagCode = string.Empty;
        public double Percent;
        public int TextPx;
        public int Width;
    }

    private sealed class BarLine
    {
        public List<Run> Runs = new();
        public int Width;
    }

    /// <summary>
    /// Greedy wrap, same rule as v2 bar_render.c: segments keep their dot,
    /// name and values together; a segment wider than the available row is
    /// truncated to it (the clip at draw time does the rest).
    /// </summary>
    private static List<BarLine> WrapSegments(List<Run> segs, int fontPx, int avail)
    {
        var groups = GroupRuns(segs);

        // 低注意力点阵是明确的「一排」样式：不换行、不收窄，
        // 内容超过可用宽度时由绘制裁剪，而不是把第二行顶出来。
        if (_style.SingleRow)
        {
            var single = new BarLine
            {
                Runs = groups.SelectMany(g => g).ToList(),
                Width = TotalSegmentWidth(segs),
            };
            return new List<BarLine> { single };
        }

        if (_style.IsStacked)
        {
            var stackedLines = new List<BarLine>();
            foreach (var group in groups)
            {
                stackedLines.Add(new BarLine
                {
                    Runs = group,
                    Width = Math.Min(StackedWidth(group), avail),
                });
            }
            if (stackedLines.Count == 0) stackedLines.Add(new BarLine());
            return stackedLines;
        }

        var lines = new List<BarLine>();
        var line = new BarLine();
        int cur = 0;
        foreach (var group in groups)
        {
            int sw = Math.Min(SegmentWidth(group), avail);
            if (cur > 0 && cur + SegGap + sw > avail)
            {
                line.Width = cur;
                lines.Add(line);
                line = new BarLine();
                cur = 0;
            }
            line.Runs.AddRange(group);
            cur = cur == 0 ? sw : cur + SegGap + sw;
        }
        if (line.Runs.Count > 0)
        {
            line.Width = cur;
            lines.Add(line);
        }
        if (lines.Count == 0) lines.Add(line);
        return lines;
    }

    private static List<List<Run>> GroupRuns(List<Run> segs)
    {
        var groups = new List<List<Run>>();
        foreach (var run in segs)
        {
            if (run.IsName || groups.Count == 0) groups.Add(new List<Run>());
            groups[^1].Add(run);
        }
        return groups;
    }

    /// <summary>标签在上：名称一行、数值一行；宽度取两行中更宽的一行。</summary>
    private static int StackedWidth(List<Run> group)
    {
        int nameW = 0;
        int valueW = 0;
        foreach (var run in group)
        {
            if (run.IsName) nameW = Math.Max(nameW, run.Width);
            else valueW += run.Width + GapLabel;
        }
        return Math.Max(nameW, Math.Max(0, valueW - GapLabel));
    }

    /// <summary>All provider groups laid end-to-end; used to size the bar before wrapping.</summary>
    private static int TotalSegmentWidth(List<Run> segs)
    {
        if (_style.IsStacked)
        {
            int stacked = 0;
            var groups = GroupRuns(segs);
            for (int i = 0; i < groups.Count; i++)
            {
                if (i > 0) stacked += SegGap;
                stacked += StackedWidth(groups[i]);
            }
            return stacked;
        }

        int width = 0;
        bool first = true;
        foreach (var run in segs)
        {
            if (run.IsName && !first) width += SegGap;
            width += run.Width + GapLabel;
            first = false;
        }
        return width;
    }

    private static int SegmentWidth(List<Run> group)
    {
        if (_style.IsStacked)
            return (_style.Dots ? Dot + GapDot : 0) + StackedWidth(group);

        int width = _style.Dots ? Dot + GapDot : 0;
        foreach (var run in group) width += run.Width + GapLabel;
        return width;
    }

    /// <summary>
    /// 悬浮条左侧的内容：**套餐余量**（对齐 C 版 bar_render.c）。
    ///
    /// 每段 = 一个供应商：圆点 + 名称 + 该供应商每个窗口的用量百分比，
    /// 每个百分比按用量分档着色（&lt;70 绿 / 70-89 琥珀 / ≥90 红），
    /// 因此「opencode go 的三个额度」会按 5小时 / 周 / 月 依次列出。
    ///
    /// </summary>
    private static List<Run> SegmentRuns(int fontPx)
    {
        var runs = new List<Run>();
        var settings = UiSettings.Current;

        // ---- 0. 网络国旗（原生嵌字版式；点阵卡片由 BuildTiles 单独出一格）----
        // 只用当前缓存的归属结果，绝不在绘制线程发请求。
        if (settings.BarShowIp && !_style.Tiles && App.UiSmokeProfile is null)
        {
            var geo = IpGeoService.Current;
            int flagH = Math.Max(10, fontPx);
            int flagW = Math.Max(15, (int)Math.Round(flagH * FlagKit.Aspect));
            runs.Add(new Run
            {
                IsFlag = true,
                FlagCode = geo.CountryCode,
                Text = geo.CountryCode,
                Color = MutedColor,
                Width = flagW,
                TextPx = flagH,
            });
        }

        // ---- 1. 套餐余量 ----
        Models.OverviewSnapshot? snapshot = null;
        try
        {
            snapshot = AppServices.HostProviders.Merge(AppServices.Query.GetOverview());
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.SegmentRuns/overview", ex);
        }

        if (snapshot is not null)
        {
            // 新供应商自动补选只在设置页打开时做；任务栏绘制路径不做落盘，
            // 避免在任务栏重绘线程里同步写 ui-settings.json。
            // 顺序来自 ProviderOrderIds（与总览/设置页同一份），不再按快照原序。
            var providers = QuotaSelectionService.SelectedInOrder(snapshot.Providers).ToList();

            for (int providerIndex = 0; providerIndex < providers.Count; providerIndex++)
            {
                var provider = providers[providerIndex];
                // 名称段（style 决定大小写 / 方括号）
                var name = string.IsNullOrWhiteSpace(provider.Name) ? provider.KindName : provider.Name;
                name = _style.FormatName(name);
                string nameText = _style.HideNames ? string.Empty : name;
                runs.Add(new Run
                {
                    Text = nameText,
                    Color = _style.NativeDots ? MutedColor : NameColor,
                    IsName = true,
                    Width = Measure(nameText, fontPx),
                });

                var windows = provider.Windows
                    .OrderBy(w => QuotaLevels.Rank(w.Level))
                    .ToList();

                if (windows.Count == 0 || !provider.HasCredentials || provider.IsError)
                {
                    var state = !provider.HasCredentials ? "未配置" :
                        provider.IsError ? provider.StateText : "…";
                    runs.Add(new Run
                    {
                        Text = state,
                        Color = provider.IsError ? Dangerish : MutedColor,
                        Width = Measure(state, fontPx),
                    });
                    continue;
                }

                int windowIndex = 0;
                foreach (var window in windows)
                {
                    /* 用户要求：「显示三个数字和供应商名称就行」，
                     * 所以这里不带 5小时/周/月 标签，只留百分比。
                     * CommandCode 等厂商页面展示“已用”，插件 showUsed 时
                     * 任务栏也保持同一口径，不在 7% 外面偷偷变成 93%。 */
                    if (QuotaLevels.IsBalance(window.Level) || !double.IsFinite(window.UsedPercent))
                    {
                        string raw = window.Extra?.Trim() ?? string.Empty;
                        int split = raw.IndexOfAny(new[] { ':', '：' });
                        string amount = split >= 0 ? raw[(split + 1)..].Trim() : raw;
                        if (!QuotaLevels.IsBalance(window.Level) || amount.Length == 0) amount = "—";
                        runs.Add(new Run
                        {
                            Text = amount,
                            Color = amount.Contains('-') ? Dangerish : NameColor,
                            Width = Measure(amount, fontPx),
                        });
                        continue;
                    }
                    var remaining = Math.Clamp(100 - Math.Clamp(window.UsedPercent, 0, 100), 0, 100);
                    double display = window.ShowUsed
                        ? Math.Clamp(window.UsedPercent, 0, 100)
                        : remaining;
                    if (_style.NativeDots)
                    {
                        var pct = $"{display:0}%";
                        int pctPx = NativePctPixels(fontPx);
                        runs.Add(new Run
                        {
                            Text = pct,
                            IsDots = true,
                            Percent = display,
                            TextPx = pctPx,
                            // 余额口径下 >=90% 是健康余量，不能套用“已用”的红色；
                            // 100%/接近满额固定为绿色。只有 ShowUsed 的额度才按用量着色。
                            Color = window.ShowUsed
                                ? UsageColor(display)
                                : (remaining >= 90
                                    ? RemainingColor(remaining)
                                    : DotPaletteColor(remaining, providerIndex * 4 + windowIndex)),
                            Width = NativeDotsWidth + GapLabel + Measure(pct, pctPx),
                        });
                        windowIndex++;
                        continue;
                    }

                    var text = _style.ValueText(display);
                    runs.Add(new Run
                    {
                        Text = text,
                        Color = window.ShowUsed ? UsageColor(display) : RemainingColor(remaining),
                        Width = Measure(text, fontPx),
                    });
                }

                if (!string.IsNullOrEmpty(_style.Separator))
                {
                    runs.Add(new Run
                    {
                        Text = _style.Separator,
                        Color = MutedColor,
                        Width = Measure(_style.Separator, fontPx),
                    });
                }
            }
        }

        // ---- 2. 连通性测试延迟（设置页添加的目标，勾选后显示）----
        // 只读内存里的最近结果，绝不在绘制线程发请求。
        if (App.UiSmokeProfile is null)
        {
            foreach (var target in ConnectivityService.TargetsSnapshot())
            {
                if (!target.ShowInBar || !ConnectivityService.TryGetResult(target.Id, out var result)) continue;
                var name = _style.FormatName(target.Name);
                runs.Add(new Run
                {
                    Text = name,
                    IsName = true,
                    Color = _style.NativeDots ? MutedColor : NameColor,
                    Width = Measure(name, fontPx),
                });
                var text = result.Ok ? $"{result.LatencyMs:0}ms" : "超时";
                runs.Add(new Run
                {
                    Text = text,
                    Color = LatencyColor(result),
                    Width = Measure(text, fontPx),
                });
            }
        }

        return runs;
    }

    /// <summary>延迟着色：&lt;120 ms 绿、&lt;400 ms 琥珀、其余红；不通直接红。</summary>
    private static int LatencyColor(ConnectivityResult result) => !result.Ok
        ? unchecked((int)0xFFFF746E)
        : result.LatencyMs switch
        {
            < 120 => unchecked((int)0xFF5EEA76),
            < 400 => unchecked((int)0xFFFFC65C),
            _ => unchecked((int)0xFFFF746E),
        };

    /// <summary>用量分档着色，与屏保图例一致：&lt;70 绿 / 70-89 琥珀 / ≥90 红。</summary>
    private static int UsageColor(double used) => used switch
    {
        >= 90 => unchecked((int)0xFFFF746E),
        >= 70 => unchecked((int)0xFFFFC65C),
        _ => unchecked((int)0xFF5EEA76),
    };

    /// <summary>剩余额度着色：剩余越少越红（刻度与 UsageColor 相反）。</summary>
    private static int RemainingColor(double remaining) => remaining switch
    {
        <= 10 => unchecked((int)0xFFFF746E),
        <= 30 => unchecked((int)0xFFFFC65C),
        _ => unchecked((int)0xFF5EEA76),
    };

    /// <summary>点阵色板：auto 按余量分档，multi 按供应商轮换，其余固定色。</summary>
    private static int DotPaletteColor(double remaining, int providerIndex)
    {
        var palette = BarPaletteCatalog.Get(UiSettings.Current.BarPalette);
        if (palette.Id == "auto") return RemainingColor(remaining);
        if (palette.Id == "multi") return BarPaletteCatalog.Multi(providerIndex);
        return palette.Color;
    }

    private static int Dangerish = unchecked((int)0xFFFF746E);

    private static readonly object SystemSampleGate = new();
    private static DateTime _lastGoodSystemAt = DateTime.MinValue;
    private static double _lastGoodCpu = double.NaN;
    private static double _lastGoodMem = double.NaN;

    /// <summary>
    /// #30 的卡片每秒会重画；core 的 sysmon 偶尔会在两次采样间给出 -1 或 0，
    /// 直接画出来就是「突然没数据/突然 0」。这里用 HostMetrics 兜底，并保留
    /// 最近 60 秒的上一次有效值，避免任务栏闪烁。
    /// </summary>
    private static (Models.SysStatsSnapshot Sys, HostMetrics Host) StableSystemSample()
    {
        lock (SystemSampleGate)
        {
            var sys = AppServices.Sysmon.Sample();
            var host = HostMetricsService.Sample(includeGpu: !(sys.HasCuda && sys.Cuda >= 0));
            var now = DateTime.UtcNow;
            bool cacheFresh = _lastGoodSystemAt != DateTime.MinValue
                && (now - _lastGoodSystemAt) < TimeSpan.FromSeconds(60);

            double cpu = sys.Cpu;
            if (!double.IsFinite(cpu) || cpu < 0)
            {
                cpu = HostMetricsService.SampleSystemCpu();
                if (!double.IsFinite(cpu) || cpu < 0) cpu = cacheFresh ? _lastGoodCpu : -1;
            }
            else if (cpu == 0 && cacheFresh && _lastGoodCpu > 0
                     && (now - _lastGoodSystemAt) < TimeSpan.FromSeconds(8))
            {
                // 两次 core 采样间隔太短时可能瞬时算出 0；短窗口内沿用上次，
                // 真正常驻 0% 的情况在 8 秒后仍会正常显示 0。
                cpu = _lastGoodCpu;
            }

            double mem = sys.Mem;
            if (!double.IsFinite(mem) || mem <= 0)
            {
                mem = HostMemPercent(host);
                if (!double.IsFinite(mem) || mem <= 0) mem = cacheFresh ? _lastGoodMem : -1;
            }

            if (double.IsFinite(cpu) && cpu >= 0 && double.IsFinite(mem) && mem >= 0)
            {
                _lastGoodCpu = cpu;
                _lastGoodMem = mem;
                _lastGoodSystemAt = now;
            }

            return (new Models.SysStatsSnapshot
            {
                Cpu = cpu,
                Mem = mem,
                Cuda = sys.Cuda,
                Vram = sys.Vram,
                HasGpu = sys.HasGpu,
                HasCuda = sys.HasCuda,
                SampledAt = sys.SampledAt,
                Error = sys.Error,
            }, host);
        }
    }

    private static double HostMemPercent(HostMetrics host)
    {
        if (host.MemTotalBytes == 0) return double.NaN;
        double used = (host.MemTotalBytes - host.MemAvailBytes) * 100.0 / host.MemTotalBytes;
        return double.IsFinite(used) ? Math.Clamp(used, 0, 100) : double.NaN;
    }

    private static List<(string Label, string Value, int Color)> SystemCells(int fontPx)
    {
        var settings = UiSettings.Current;
        var cells = new List<(string, string, int)>();
        if (!settings.BarSystem) return cells;

        var (sys, host) = StableSystemSample();
        // core 已经给出 CUDA 百分比时，不再注册/采集 PDH 的 GPU Engine。
        bool ok = sys.Cpu >= 0 && sys.Mem >= 0;

        if (settings.BarShowCpu) Add("CPU", ok ? sys.Cpu : -1);
        if (settings.BarShowRam) Add("RAM", ok ? sys.Mem : -1);
        /* CUDA / VRAM 优先用 core 的 sysmon（ccm_sysmon_sample 会填 cuda/vram，
         * has_cuda 为真才有效）；core 没给就退回本机主机指标。
         *
         * 这里以前是 `Add("VRAM", -1)` —— 直接写死 -1，所以无论显卡有没有
         * 显存读数，悬浮条永远显示「—」。 */
        var gpu = HostMetrics.HasNvidia && !double.IsNaN(host.GpuPercent) ? host.GpuPercent : -1;
        var cuda = sys.HasCuda && sys.Cuda >= 0 ? sys.Cuda : gpu;
        var vram = sys.HasCuda && sys.Vram >= 0 ? sys.Vram : -1;
        if (settings.BarShowGpu) Add("CUDA", cuda);
        if (settings.BarShowVram) Add("VRAM", vram);

        return cells;

        void Add(string label, double value)
        {
            string shownLabel = _style.Uppercase ? label.ToUpperInvariant() : label;
            var text = value < 0
                ? "—"
                : _style.ValueText(value);
            cells.Add((shownLabel, text, StatusColor(value)));
        }
    }

    private static int StatusColor(double value)
    {
        // v2 bar_status_color: <0 muted, >=90 red, >=70 amber, else green.
        if (value < 0) return unchecked((int)0xFF8E8E98);
        if (value >= 90) return unchecked((int)0xFFFF7474);
        if (value >= 70) return unchecked((int)0xFFFFCF66);
        return unchecked((int)0xFF5EEA76);
    }

    private static int Normalize(int argb)
    {
        if (argb == 0) return unchecked((int)0xFF3F8FEA);
        return unchecked((int)0xFF000000) | (argb & 0x00FFFFFF);
    }

    private static void Paint(IntPtr hwnd, int width, int height, int x, int y, int fontPx,
        bool capsule, int opacity, List<BarLine> lines, List<(string Label, string Value, int Color)> grid)
    {
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = 40,
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
                biSizeImage = (uint)(width * height * 4),
            },
        };
        IntPtr bits;
        var dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        var oldBitmap = SelectObject(memDc, dib);
        try
        {
            var buffer = new int[width * height];

            // 4.5.0 胶囊：带深色背板；当前默认「原生嵌字」：不画背板。
            if (!BareText)
            {
                int radius = capsule ? Math.Max(4, height / 2) : (height <= 32 ? 4 : 7);
                FillRoundRectShadow(buffer, width, height, radius, 0x000000, 30 * opacity / 100, 3, 2);
                FillRoundRect(buffer, width, height, radius, PlateColor, Math.Max(82, 94 * opacity / 100));
                StrokeRoundRect(buffer, width, height, radius, PlateEdge, 28, 1);
                if (capsule)
                {
                    // 顶部一条高光，让深色胶囊仍有“玻璃”层次。
                    StrokeRoundRect(buffer, width, height, radius, PlateEdge, 42, -0.5);
                }
            }

            int lineH = _style.IsStacked ? fontPx * 2 + 4 : fontPx + 3;
            int textH = lines.Count * lineH + (lines.Count - 1) * 2;
            int textTop = Math.Max(PadY, (height - textH) / 2);

            // Left: one line per wrapped row; one dot per segment (a name run
            // starts a segment), values stay glued to their name. Pulsar 的
            // 「标签在上」把名称和数值拆成上下两行；仍是裸文字，不加背板。
            for (int rowIndex = 0; rowIndex < lines.Count; rowIndex++)
            {
                int cx = PadX;
                bool first = true;
                int ty = textTop + rowIndex * (lineH + 2);

                if (_style.IsStacked)
                {
                    var nameRun = lines[rowIndex].Runs.FirstOrDefault(r => r.IsName);
                    var flagRun = lines[rowIndex].Runs.FirstOrDefault(r => r.IsFlag);
                    if (flagRun is not null)
                    {
                        int flagH = Math.Max(8, fontPx);
                        int flagW = flagRun.Width > 0 ? flagRun.Width : (int)Math.Round(flagH * FlagKit.Aspect);
                        FlagKit.Draw(buffer, width, height, cx, ty + (fontPx - flagH) / 2,
                            flagW, flagH, flagRun.FlagCode);
                        cx += flagW + GapLabel;
                    }
                    int nameX = cx + (_style.Dots ? Dot + GapDot : 0);
                    if (_style.Dots && nameRun is not null)
                        DrawDot(buffer, width, height, cx + Dot / 2, ty + fontPx / 2,
                            Dot / 2, nameRun.Color, 255);
                    if (nameRun is not null)
                        TextWithShadow(buffer, width, height, memDc, nameRun.Text,
                            fontPx, nameX, ty, nameRun.Color);

                    int valueX = nameX;
                    int valueY = ty + fontPx + 2;
                    foreach (var run in lines[rowIndex].Runs)
                    {
                        if (run.IsName || run.IsFlag) continue;
                        TextWithShadow(buffer, width, height, memDc, run.Text,
                            fontPx, valueX, valueY, run.Color);
                        valueX += run.Width + GapLabel;
                    }
                    continue;
                }

                int tyInline = ty + (lineH - fontPx) / 2 - 1;
                foreach (var run in lines[rowIndex].Runs)
                {
                    if (run.IsFlag)
                    {
                        int flagH = Math.Max(8, run.TextPx > 0 ? run.TextPx : fontPx);
                        int flagW = run.Width > 0 ? run.Width : (int)Math.Round(flagH * FlagKit.Aspect);
                        FlagKit.Draw(buffer, width, height, cx,
                            tyInline + (fontPx - flagH) / 2, flagW, flagH, run.FlagCode);
                        cx += flagW + GapLabel;
                        first = false;
                        continue;
                    }

                    if (run.IsDots)
                    {
                        int filled = (int)Math.Round(Math.Clamp(run.Percent, 0, 100) / 100.0 * NativeDotCount);
                        for (int i = 0; i < NativeDotCount; i++)
                        {
                            int dotX = cx + i * (NativeDotSize + NativeDotGap) + NativeDotSize / 2;
                            DrawDot(buffer, width, height, dotX, tyInline + fontPx / 2,
                                NativeDotSize / 2, run.Color, i < filled ? 225 : 55);
                        }
                        TextWithShadow(buffer, width, height, memDc, run.Text,
                            run.TextPx > 0 ? run.TextPx : fontPx,
                            cx + NativeDotsWidth + GapLabel,
                            tyInline + (fontPx - (run.TextPx > 0 ? run.TextPx : fontPx)) / 2,
                            run.Color);
                        cx += run.Width + GapLabel;
                        first = false;
                        continue;
                    }

                    bool segStart = first || run.IsName;
                    if (segStart && !first) cx += SegGap - GapLabel;
                    if (segStart)
                    {
                        if (_style.Dots)
                            DrawDot(buffer, width, height, cx + Dot / 2, tyInline + fontPx / 2, Dot / 2, run.Color, 255);
                        cx += _style.Dots ? Dot + GapDot : 0;
                    }
                    TextWithShadow(buffer, width, height, memDc, run.Text, fontPx, cx, tyInline, run.Color);
                    cx += run.Width + GapLabel;
                    first = false;
                }
            }

            // Right: label + colored value, two columns, as many rows as the user
            // left enabled (0..4 cells).
            if (grid.Count > 0)
            {
                var labelW = new int[2];
                var valueW = new int[2];
                for (int i = 0; i < grid.Count; i++)
                {
                    labelW[i % 2] = Math.Max(labelW[i % 2], Measure(grid[i].Label, fontPx) + GapLabel);
                    valueW[i % 2] = Math.Max(valueW[i % 2], Measure(grid[i].Value, fontPx));
                }

                int col1 = labelW[0] + valueW[0];
                int col2 = grid.Count > 1 ? labelW[1] + valueW[1] : 0;
                int blockW = col2 > 0 ? col1 + ColGap + col2 : col1;
                int gridLeft = width - PadX - blockW;
                int rowH = fontPx + 4;
                int rows = (grid.Count + 1) / 2;
                int top = (height - rowH * rows) / 2;

                // v2 bar_render.c gdi_vline(): a hairline separates the segment runs
                // from the metric grid; without it the two blocks read as one.
                if (!BareText && capsule)
                {
                    int lineRgb = LineColor & 0x00FFFFFF;
                    int lineAlpha = 60;
                    VLine(buffer, width, height, gridLeft - GridGap / 2, PadY + 2, height - PadY - 2,
                        lineRgb, lineAlpha);
                }

                for (int i = 0; i < grid.Count; i++)
                {
                    int col = i % 2;
                    int row = i / 2;
                    int gx = col == 0 ? gridLeft : gridLeft + col1 + ColGap;
                    int gy = top + row * rowH;
                    TextWithShadow(buffer, width, height, memDc, grid[i].Label, fontPx, gx, gy, MutedColor);
                    TextWithShadow(buffer, width, height, memDc, grid[i].Value, fontPx, gx + labelW[col], gy, grid[i].Color);
                }
            }

            Marshal.Copy(buffer, 0, bits, width * height);

            var size = new SIZE { cx = width, cy = height };
            var src = new POINT { x = 0, y = 0 };
            var dst = new POINT { x = x, y = y };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA,
            };
            // 必须把 pptDst 一起传进去。旧实现传 NULL，只指望 SetWindowPos
            // 定位置；在 26H2 的 DWM 合成路径下会出现“窗口存在、PrintWindow
            // 有图、屏幕上却完全透明”的假可见状态。
            var ok = UpdateLayeredWindow(hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            if (!ok)
                Program.Log("TaskbarBarWindow.UpdateLayeredWindow",
                    new InvalidOperationException($"UpdateLayeredWindow failed err={Marshal.GetLastWin32Error()} size={width}x{height}"));
        }
        finally
        {
            SelectObject(memDc, oldBitmap);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static int Measure(string text, int fontPx, string? fontFace = null)
    {
        var screenDc = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screenDc);
        var font = CreateFont(-fontPx, 0, 0, 0, 700, 0, 0, 0, 134, 0, 0, 4, 0, fontFace ?? _style.FontFace);
        var old = SelectObject(dc, font);
        int w = 0;
        try
        {
            if (GetTextExtentPoint32W(dc, text, text.Length, out var size))
            {
                w = size.cx;
            }
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(font);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        return Math.Max(0, w);
    }

    /// <summary>Supersampling factor for glyph coverage. GDI's DrawText into a
    /// 1x DIB returns hard binary edges; rendering at 4x and box-filtering down
    /// yields a properly graded antialiased mask.</summary>
    private const int TextSs = 4;

    /// <summary>Renders one run into a scratch DIB, reads its coverage and composites it
    /// with the requested colour as premultiplied BGRA.</summary>
    /// <summary>
    /// 原生嵌字时直接按任务栏深浅色绘制，不额外加 1px 阴影（阴影会把
    /// 抗锯齿灰度二次叠黑，边缘看起来更钝、更重，和原生任务栏不一致）。
    /// </summary>
    private static void TextWithShadow(int[] dst, int dstW, int dstH, IntPtr dc,
        string text, int fontPx, int x, int y, int argb)
    {
        DrawText(dst, dstW, dstH, dc, text, fontPx, x, y, argb, 255);
    }

    public static void DrawText(int[] dst, int dstW, int dstH, IntPtr scratchDc,
        string text, int fontPx, int x, int y, int argb, int opacity, string? fontFace = null)
    {
        int w = Math.Max(4, Measure(text, fontPx, fontFace) + 6);
        int h = fontPx + 10;
        int sw = w * TextSs;
        int sh = h * TextSs;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = 40,
                biWidth = sw,
                biHeight = -sh,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
                biSizeImage = (uint)(sw * sh * 4),
            },
        };

        IntPtr bits;
        var dib = CreateDIBSection(scratchDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        var old = SelectObject(scratchDc, dib);
        try
        {
            var full = new RECT { Left = 0, Top = 0, Right = sw, Bottom = sh };
            var black = CreateSolidBrush(0x000000);
            FillRect(scratchDc, ref full, black);
            DeleteObject(black);

            SetBkMode(scratchDc, 1 /* TRANSPARENT */);
            SetTextColor(scratchDc, 0x00FFFFFF);
            var font = CreateFont(-fontPx * TextSs, 0, 0, 0, 700, 0, 0, 0, 134, 0, 0, 4, 0, fontFace ?? _style.FontFace);
            var oldFont = SelectObject(scratchDc, font);
            var rc = new RECT { Left = 2 * TextSs, Top = 0, Right = sw, Bottom = sh };
            DrawTextW(scratchDc, text, -1, ref rc, 0);
            SelectObject(scratchDc, oldFont);
            DeleteObject(font);

            var len = sw * sh * 4;
            var raw = new byte[len];
            Marshal.Copy(bits, raw, 0, len);

            int a = (argb >> 24) & 0xFF;
            int r = (argb >> 16) & 0xFF;
            int g = (argb >> 8) & 0xFF;
            int b = argb & 0xFF;
            const int area = TextSs * TextSs;

            for (int yy = 0; yy < h; yy++)
            {
                int dy = y + yy;
                if (dy < 0 || dy >= dstH) continue;
                int sy0 = yy * TextSs;
                for (int xx = 0; xx < w; xx++)
                {
                    int dx2 = x + xx;
                    if (dx2 < 0 || dx2 >= dstW) continue;
                    int sum = 0;
                    int sx0 = xx * TextSs;
                    for (int sy = 0; sy < TextSs; sy++)
                    {
                        int rowBase = ((sy0 + sy) * sw + sx0) * 4;
                        for (int sx = 0; sx < TextSs; sx++)
                        {
                            sum += raw[rowBase + sx * 4 + 1];
                        }
                    }
                    int cov = sum / area;
                    if (cov <= 0) continue;
                    // opacity 与 argb alpha 都是 0..255；旧实现把 255 当成
                    // 0..100 再除 100，导致边缘覆盖率一超过 39% 就被钳到
                    // 全不透明，抗锯齿灰度被吃掉，文字看起来全是硬锯齿。
                    int sa = cov * a * opacity / (255 * 255);
                    if (sa <= 0) continue;
                    BlendPixel(dst, dstW, dstH, dx2, dy, r, g, b, sa);
                }
            }
        }
        finally
        {
            SelectObject(scratchDc, old);
            DeleteObject(dib);
        }
    }

    public static void DrawDot(int[] dst, int w, int h, int cx, int cy, int radius, int argb, int opacity)
    {
        int a = (argb >> 24) & 0xFF;
        int r = (argb >> 16) & 0xFF;
        int g = (argb >> 8) & 0xFF;
        int b = argb & 0xFF;
        int reach = radius + 1;
        for (int yy = -reach; yy <= reach; yy++)
        {
            for (int xx = -reach; xx <= reach; xx++)
            {
                double dist = Math.Sqrt((double)xx * xx + (double)yy * yy);
                double cov = Math.Clamp(radius - dist + 0.5, 0, 1);
                if (cov <= 0) continue;
                int sa = (int)Math.Round(a * opacity / 100.0 * cov);
                if (sa <= 0) continue;
                BlendPixel(dst, w, h, cx + xx, cy + yy, r, g, b, sa);
            }
        }
    }

    public static void BlendPixel(int[] dst, int w, int h, int x, int y, int r, int g, int b, int alpha)
    {
        if (x < 0 || y < 0 || x >= w || y >= h || alpha <= 0) return;
        int i = y * w + x;
        int sa = Math.Min(255, alpha);
        int dr = (dst[i] >> 16) & 0xFF;
        int dg = (dst[i] >> 8) & 0xFF;
        int db = dst[i] & 0xFF;
        int da = (dst[i] >> 24) & 0xFF;

        int outA = sa + da * (255 - sa) / 255;
        if (outA <= 0) return;
        int outR = (r * sa + dr * (255 - sa)) / 255;
        int outG = (g * sa + dg * (255 - sa)) / 255;
        int outB = (b * sa + db * (255 - sa)) / 255;
        dst[i] = (Math.Min(255, outA) << 24) | (Math.Min(255, outR) << 16) |
                 (Math.Min(255, outG) << 8) | Math.Min(255, outB);
    }

    /// <summary>Signed distance from a pixel centre to the rounded-rect edge
    /// (negative inside). Used to get a smooth 1 px coverage ramp instead of the
    /// old binary inside/outside test that made the capsule look jagged.</summary>
    private static double RoundSdf(int x, int y, int w, int h, double radius)
    {
        double px = x + 0.5;
        double py = y + 0.5;
        double hx = w / 2.0 - radius;
        double hy = h / 2.0 - radius;
        double qx = Math.Abs(px - w / 2.0) - hx;
        double qy = Math.Abs(py - h / 2.0) - hy;
        double ox = Math.Max(qx, 0);
        double oy = Math.Max(qy, 0);
        return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;
    }

    private static void FillRoundRect(int[] dst, int w, int h, int radius, int rgb, int alpha)
    {
        if (alpha <= 0) return;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double d = RoundSdf(x, y, w, h, radius);
                double cov = Math.Clamp(0.5 - d, 0, 1);
                int a2 = (int)Math.Round(alpha * cov);
                if (a2 <= 0) continue;
                BlendPixel(dst, w, h, x, y, r, g, b, a2);
            }
        }
    }

    private static void StrokeRoundRect(int[] dst, int w, int h, double radius, int rgb, int alpha, double inset = 0.5)
    {
        if (alpha <= 0) return;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double d = RoundSdf(x, y, w, h, radius);
                // 1 px hairline sitting just inside the edge (inset in device px).
                double cov = Math.Clamp(0.5 - Math.Abs(d + inset), 0, 1);
                int a2 = (int)Math.Round(alpha * cov);
                if (a2 <= 0) continue;
                BlendPixel(dst, w, h, x, y, r, g, b, a2);
            }
        }
    }

    private static bool InsideRound(int x, int y, int w, int h, int radius)
    {
        if (x < 0 || y < 0 || x >= w || y >= h) return false;
        if (radius <= 0) return true;
        int cx = x < radius ? radius : x > w - radius - 1 ? w - radius - 1 : x;
        int cy = y < radius ? radius : y > h - radius - 1 ? h - radius - 1 : y;
        int dx = x - cx, dy = y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }

    /// <summary>Soft outer shadow: the rounded-rect SDF grown by <paramref name="spread"/> px and nudged down.</summary>
    private static void FillRoundRectShadow(int[] dst, int w, int h, double radius,
        int rgb, int alpha, double spread = 3, double offsetY = 2)
    {
        if (alpha <= 0) return;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double d = RoundSdf(x, (int)Math.Round(y - offsetY), w, h, radius + spread);
                if (d <= 0) continue; // never darken the card interior
                double cov = Math.Clamp(1.0 - d / (spread + 1.2), 0, 1);
                int a2 = (int)Math.Round(alpha * cov);
                if (a2 <= 0) continue;
                BlendPixel(dst, w, h, x, y, r, g, b, a2);
            }
        }
    }

    /// <summary>Vertical white gradient (bright at the top, softer at the bottom).</summary>
    private static void FillRoundRectGradient(int[] dst, int w, int h, double radius,
        int rgb, int topAlpha, int bottomAlpha)
    {
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int y = 0; y < h; y++)
        {
            double t = h <= 1 ? 0 : (double)y / (h - 1);
            int alpha = (int)Math.Round(topAlpha + (bottomAlpha - topAlpha) * t);
            if (alpha <= 0) continue;
            for (int x = 0; x < w; x++)
            {
                double d = RoundSdf(x, y, w, h, radius);
                double cov = Math.Clamp(0.5 - d, 0, 1);
                if (cov <= 0) continue;
                int a2 = (int)Math.Round(alpha * cov);
                if (a2 <= 0) continue;
                BlendPixel(dst, w, h, x, y, r, g, b, a2);
            }
        }
    }

    /// <summary>v2 draw_inner_strips: 1 px hi along the top, inner_dark along the bottom.</summary>
    private static void FillInnerStrips(int[] dst, int w, int h, int radius, int opacity)
    {
        int inset = (int)Math.Round(radius * 0.5);
        if (inset * 2 >= w) inset = w / 2;
        if (w - inset * 2 <= 0) return;
        for (int x = inset; x < w - inset; x++)
        {
            BlendPixel(dst, w, h, x, 0, 255, 255, 255, (int)Math.Round(96 * opacity / 100.0));
            if (h > 1)
                BlendPixel(dst, w, h, x, h - 1, 255, 255, 255, (int)Math.Round(34 * opacity / 100.0));
        }
    }

    /// <summary>Two-row specular line along the top edge (glass_draw_highlight).</summary>
    private static void DrawTopHighlight(int[] dst, int w, int h, double radius, int opacity)
    {
        int inset = (int)Math.Max(2, radius * 0.7);
        int from = inset;
        int to = w - inset;
        if (to <= from) return;
        int span = to - from;
        for (int x = from; x < to; x++)
        {
            // Fade the two ends so the line does not stop with a hard cap.
            double edge = Math.Min(x - from, to - x) / Math.Max(1.0, span * 0.18);
            double fade = Math.Clamp(edge, 0, 1);
            int a1 = (int)Math.Round(112 * opacity / 100.0 * fade);
            int a2 = (int)Math.Round(48 * opacity / 100.0 * fade);
            BlendPixel(dst, w, h, x, 1, 255, 255, 255, a1);
            BlendPixel(dst, w, h, x, 2, 255, 255, 255, a2);
        }
    }

    /// <summary>1 px vertical hairline (v2 gdi_vline).</summary>
    public static void VLine(int[] dst, int w, int h, int x, int y0, int y1, int rgb, int alpha)
    {
        if (alpha <= 0 || x < 0 || x >= w) return;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        for (int y = Math.Max(0, y0); y <= Math.Min(h - 1, y1); y++)
        {
            BlendPixel(dst, w, h, x, y, r, g, b, alpha);
        }
    }

    private static List<IntPtr> EnumerateTaskbars()
    {
        var list = new List<IntPtr>();
        var primary = FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) list.Add(primary);

        EnumWindows((hwnd, _) =>
        {
            var buffer = new StringBuilder(256);
            GetClassName(hwnd, buffer, buffer.Capacity);
            var cls = buffer.ToString();
            if (string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
                && IsWindowVisible(hwnd))
            {
                list.Add(hwnd);
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    // --------------------------- input ---------------------------

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            bool ours = Bars.Values.Any(b => b.Hwnd == hwnd);
            if (ours)
            {
                switch (msg)
                {
                    case WM_LBUTTONDOWN:
                        // 原生任务栏模式：条是任务栏子窗口，不允许拖动。
                        return IntPtr.Zero;
                    case WM_MOUSEMOVE:
                        return IntPtr.Zero;
                    case WM_LBUTTONUP:
                        return IntPtr.Zero;
                    case WM_RBUTTONUP:
                        OpenMainWindow();
                        return IntPtr.Zero;
                }
            }
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.WndProc", ex);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static void BeginDrag(IntPtr hwnd)
    {
        GetCursorPos(out _dragStartCursor);
        if (!GetWindowRect(hwnd, out _dragStartRect)) return;
        _dragHwnd = hwnd;
        _dragMoved = false;
        SetCapture(hwnd);
    }

    private static void TrackDrag()
    {
        GetCursorPos(out var pt);
        var dx = pt.x - _dragStartCursor.x;
        var dy = pt.y - _dragStartCursor.y;
        if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _dragMoved = true;

        int sx = _dragStartRect.Left + dx;
        int sy = _dragStartRect.Top + dy;

        // Embedded strips live in the taskbar's client space.
        var parent = GetAncestor(_dragHwnd, GA_PARENT);
        if (parent != IntPtr.Zero)
        {
            var origin = new POINT();
            if (ClientToScreen(parent, ref origin))
            {
                sx -= origin.x;
                sy -= origin.y;
            }
            SetWindowPos(_dragHwnd, HWND_TOP, sx, sy, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE);
            return;
        }

        SetWindowPos(_dragHwnd, HWND_TOPMOST, sx, sy, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE);
    }

    private static void EndDrag()
    {
        ReleaseCapture();
        var hwnd = _dragHwnd;
        _dragHwnd = IntPtr.Zero;

        if (!_dragMoved)
        {
            OpenMainWindow();
            return;
        }

        if (GetWindowRect(hwnd, out var rect))
        {
            var settings = UiSettings.Current;
            var parent = GetAncestor(hwnd, GA_PARENT);
            var origin = new POINT();
            if (parent != IntPtr.Zero && ClientToScreen(parent, ref origin))
            {
                // Embedded: persist parent-client coordinates, matching PositionAndPaint.
                settings.BarX = rect.Left - origin.x;
                settings.BarY = rect.Top - origin.y;
            }
            else
            {
                settings.BarX = rect.Left;
                settings.BarY = rect.Top;
            }
            settings.Save();
        }
    }

    private static void OpenMainWindow()
    {
        try
        {
            MainWindow.Instance?.Activate();
        }
        catch (Exception ex)
        {
            Program.Log("TaskbarBarWindow.OpenMainWindow", ex);
        }
    }

    // --------------------------- win32 ---------------------------

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx, cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string cls, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder cls, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string title, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr dc, uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation,
        int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision,
        uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr dc, string text, int count, ref RECT rect, uint flags);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentPoint32W(IntPtr dc, string text, int count, out SIZE size);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size,
        IntPtr srcDc, ref POINT src, int colorKey, ref BLENDFUNCTION blend, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
}









