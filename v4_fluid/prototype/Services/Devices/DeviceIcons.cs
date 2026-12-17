using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>
/// 设备品牌标：Windows 四格窗、OpenWrt 路由器、Ubuntu「圆环三人」、fnOS 双盘位 NAS。
/// 图形在 24×24 画布上按坐标绘制，再由 Viewbox 等比缩放，任何尺寸都不糊不变形。
/// </summary>
public static class DeviceIcons
{
    public static Color Accent(DeviceKind kind) => kind switch
    {
        DeviceKind.Windows => Color.FromArgb(255, 0x00, 0x78, 0xD4),
        DeviceKind.OpenWrt => Color.FromArgb(255, 0x00, 0xA6, 0xE0),
        DeviceKind.Ubuntu => Color.FromArgb(255, 0xE9, 0x54, 0x20),
        DeviceKind.FnOS => Color.FromArgb(255, 0x12, 0xA5, 0x94),
        _ => Color.FromArgb(255, 0x6B, 0x72, 0x80),
    };

    public static string KindLabel(DeviceKind kind) => kind switch
    {
        DeviceKind.Windows => "Windows 本机",
        DeviceKind.OpenWrt => "OpenWrt 路由",
        DeviceKind.Ubuntu => "Ubuntu / Linux",
        DeviceKind.FnOS => "fnOS NAS",
        _ => "设备",
    };

    public static string KindShort(DeviceKind kind) => kind switch
    {
        DeviceKind.Windows => "WIN",
        DeviceKind.OpenWrt => "WRT",
        DeviceKind.Ubuntu => "LNX",
        DeviceKind.FnOS => "FNS",
        _ => "DEV",
    };

    /// <summary>返回一个带底色与白色图形的方形徽标。</summary>
    public static Border Create(DeviceKind kind, double size = 40)
    {
        var accent = Accent(kind);
        var canvas = new Canvas { Width = 24, Height = 24 };
        AddGlyph(canvas, kind, accent);

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.26),
            Background = new SolidColorBrush(Color.FromArgb(255, accent.R, accent.G, accent.B)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Viewbox
            {
                Width = size * 0.68,
                Height = size * 0.68,
                Stretch = Stretch.Uniform,
                Child = canvas,
            },
        };
    }

    private static void AddGlyph(Canvas canvas, DeviceKind kind, Color accent)
    {
        var white = new SolidColorBrush(Colors.White);
        var soft = new SolidColorBrush(Color.FromArgb(210, 255, 255, 255));

        switch (kind)
        {
            case DeviceKind.Windows:
            {
                // 四格窗：2×2，中间留 1.4 的缝，外角微圆
                const double gap = 1.4;
                const double cell = (24 - gap) / 2;
                AddRect(canvas, 0, 0, cell, cell, white, 1.2);
                AddRect(canvas, cell + gap, 0, cell, cell, white, 1.2);
                AddRect(canvas, 0, cell + gap, cell, cell, white, 1.2);
                AddRect(canvas, cell + gap, cell + gap, cell, cell, white, 1.2);
                break;
            }
            case DeviceKind.OpenWrt:
            {
                // 路由器：底部机身 + 两根天线 + 三颗指示灯
                AddRect(canvas, 2.5, 13.5, 19, 7, white, 2.4);
                AddRect(canvas, 5.2, 5, 2, 9.5, white, 1);
                AddRect(canvas, 16.8, 8.2, 2, 6.3, white, 1);
                AddDot(canvas, 8, 17, 1.15, accent);
                AddDot(canvas, 12, 17, 1.15, accent);
                AddDot(canvas, 16, 17, 1.15, accent);
                break;
            }
            case DeviceKind.Ubuntu:
            {
                // Ubuntu「圆环三人」：中心圆环 + 环绕三点
                canvas.Children.Add(new Ellipse
                {
                    Width = 8.4,
                    Height = 8.4,
                    Stroke = white,
                    StrokeThickness = 2.2,
                    Fill = new SolidColorBrush(Colors.Transparent),
                });
                Canvas.SetLeft(canvas.Children[^1], 12 - 4.2);
                Canvas.SetTop(canvas.Children[^1], 12 - 4.2);

                AddDotAtAngle(canvas, 12, 12, 8.6, 90, 2.5, white);
                AddDotAtAngle(canvas, 12, 12, 8.6, 210, 2.5, white);
                AddDotAtAngle(canvas, 12, 12, 8.6, 330, 2.5, white);
                break;
            }
            case DeviceKind.FnOS:
            default:
            {
                // NAS：外框 + 两个盘位 + 右侧指示灯
                canvas.Children.Add(new Rectangle
                {
                    Width = 18,
                    Height = 15,
                    RadiusX = 4,
                    RadiusY = 4,
                    Stroke = white,
                    StrokeThickness = 1.8,
                    Fill = new SolidColorBrush(Colors.Transparent),
                });
                Canvas.SetLeft(canvas.Children[^1], 3);
                Canvas.SetTop(canvas.Children[^1], 4.5);

                AddRect(canvas, 5.6, 7.2, 12.8, 4, soft, 1.2);
                AddRect(canvas, 5.6, 12.8, 12.8, 4, soft, 1.2);
                AddDot(canvas, 16.3, 9.2, 0.9, accent);
                AddDot(canvas, 16.3, 14.8, 0.9, accent);
                break;
            }
        }
    }

    private static void AddRect(Canvas canvas, double x, double y, double w, double h, Brush fill, double radius)
    {
        var rect = new Rectangle { Width = w, Height = h, RadiusX = radius, RadiusY = radius, Fill = fill };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        canvas.Children.Add(rect);
    }

    private static void AddDot(Canvas canvas, double cx, double cy, double r, Color color)
    {
        var dot = new Ellipse { Width = r * 2, Height = r * 2, Fill = new SolidColorBrush(color) };
        Canvas.SetLeft(dot, cx - r);
        Canvas.SetTop(dot, cy - r);
        canvas.Children.Add(dot);
    }

    private static void AddDotAtAngle(Canvas canvas, double cx, double cy, double distance, double angleDeg, double r, Brush fill)
    {
        var rad = angleDeg * Math.PI / 180.0;
        var dot = new Ellipse { Width = r * 2, Height = r * 2, Fill = fill };
        Canvas.SetLeft(dot, cx + Math.Cos(rad) * distance - r);
        Canvas.SetTop(dot, cy + Math.Sin(rad) * distance - r);
        canvas.Children.Add(dot);
    }
}
