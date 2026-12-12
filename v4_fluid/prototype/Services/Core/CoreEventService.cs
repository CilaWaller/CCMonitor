namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class CoreEventEntry
{
    public DateTime At { get; init; }
    public uint Type { get; init; }
    public string Id { get; init; } = string.Empty;
    public int Code { get; init; }
    public string Message { get; init; } = string.Empty;

    public string TypeName => Type switch
    {
        NativeCore.CCM_EVENT_QUERY_DONE => "查询完成",
        NativeCore.CCM_EVENT_ALERT => "告警",
        _ => "事件",
    };

    public string Summary
    {
        get
        {
            var msg = Message;
            if (string.IsNullOrWhiteSpace(msg)) msg = Id;
            if (string.IsNullOrWhiteSpace(msg)) msg = NativeCore.ResultName(Code);
            return msg;
        }
    }
}

/// <summary>
/// Drains core query events (ccm_api.h #29) into an in-memory ring buffer
/// so the overview page can render the real recent-event list.
/// </summary>
public static class CoreEventService
{
    private const int MaxEntries = 40;
    private static readonly object Sync = new();
    private static readonly List<CoreEventEntry> Log = new();

    public static event EventHandler? Updated;

    public static IReadOnlyList<CoreEventEntry> Entries
    {
        get { lock (Sync) return Log.ToArray(); }
    }

    /// <summary>Polls up to 32 queued events; returns how many were drained.</summary>
    public static int Poll()
    {
        int drained = 0;
        try
        {
            for (int i = 0; i < 32; i++)
            {
                var ev = NativeCore.ccm_event_v1.Create();
                int rc;
                lock (CoreRuntime.Sync)
                {
                    var core = CoreRuntime.Core;
                    if (core == IntPtr.Zero) break;
                    rc = NativeCore.ccm_query_poll_event(core, ref ev, 0);
                }
                if (rc != NativeCore.CCM_OK || ev.type == NativeCore.CCM_EVENT_NONE) break;

                var entry = new CoreEventEntry
                {
                    At = DateTime.Now,
                    Type = ev.type,
                    Id = NativeCore.BytesToUtf8(ev.id_utf8),
                    Code = ev.code,
                    Message = NativeCore.BytesToUtf8(ev.message_utf8),
                };

                lock (Sync)
                {
                    Log.Insert(0, entry);
                    if (Log.Count > MaxEntries) Log.RemoveRange(MaxEntries, Log.Count - MaxEntries);
                }
                drained++;
            }
        }
        catch (Exception ex)
        {
            Program.Log("CoreEventService.Poll", ex);
            return drained;
        }

        if (drained > 0)
        {
            try { Updated?.Invoke(null, EventArgs.Empty); } catch { /* ignore */ }
        }
        return drained;
    }

    public static void Clear()
    {
        lock (Sync) Log.Clear();
    }
}
