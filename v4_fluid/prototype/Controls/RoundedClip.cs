using System;
using System.Numerics;

using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>把元素内容裁到圆角矩形（用于让铺满卡片的电池柱不越出卡片圆角）。</summary>
internal static class RoundedClip
{
    public static void Apply(FrameworkElement element, double radius)
    {
        element.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
            geometry.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            geometry.CornerRadius = new Vector2((float)radius, (float)radius);
            visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
        };
    }
}
