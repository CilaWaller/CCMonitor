namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class BarSegment
{
    public string Name { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public int Color { get; init; }
    public IReadOnlyList<(string Value, int Color)> Values { get; init; } = Array.Empty<(string, int)>();

    public string Display => string.IsNullOrWhiteSpace(Text) ? Name : Text;
}

/// <summary>Floating-bar segments prepared by core (ccm_api.h #28).</summary>
public static class CoreBarService
{
    public static (int rc, string error, IReadOnlyList<BarSegment> items) GetSegments()
    {
        lock (CoreRuntime.Sync) return ReadSegments();
    }

    private static (int rc, string error, IReadOnlyList<BarSegment> items) ReadSegments()
    {
        var core = CoreRuntime.Core;
        var items = new List<BarSegment>();
        if (core == IntPtr.Zero) return (NativeCore.CCM_ERR_STATE, "core 未初始化", items);

        try
        {
            nuint cap = 12;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var arr = new NativeCore.ccm_bar_segment_v1[(int)cap];
                for (int i = 0; i < arr.Length; i++) arr[i] = NativeCore.ccm_bar_segment_v1.Create();

                int rc = NativeCore.ccm_query_get_bar_segments(core, arr, cap, out nuint count);
                if (rc == NativeCore.CCM_ERR_BUFFER_TOO_SMALL && count > cap)
                {
                    cap = count;
                    continue;
                }
                if (rc != NativeCore.CCM_OK)
                {
                    return (rc, NativeCore.ResultName(rc), items);
                }

                nuint n = count < cap ? count : cap;
                for (nuint i = 0; i < n; i++)
                {
                    var seg = arr[(int)i];
                    var values = new List<(string, int)>();
                    int nvals = Math.Clamp(seg.nvals, 0, 4);
                    for (int v = 0; v < nvals; v++)
                    {
                        var text = seg.ValueText(v);
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        int color = BitConverter.ToInt32(seg.vcolor, v * 4);
                        values.Add((text, color));
                    }

                    items.Add(new BarSegment
                    {
                        Name = NativeCore.BytesToUtf8(seg.name),
                        Text = NativeCore.BytesToUtf8(seg.text),
                        Color = seg.color,
                        Values = values,
                    });
                }
                return (NativeCore.CCM_OK, string.Empty, items);
            }
            return (NativeCore.CCM_ERR_INTERNAL, "段读取失败", items);
        }
        catch (Exception ex)
        {
            Program.Log("CoreBarService.GetSegments", ex);
            return (NativeCore.CCM_ERR_INTERNAL, ex.Message, items);
        }
    }
}
