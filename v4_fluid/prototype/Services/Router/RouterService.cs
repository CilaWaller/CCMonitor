using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CCMonitor.V4.Prototype.Services.Router;

public enum RouterLinkState
{
    Idle,
    Connecting,
    Online,
    /// <summary>Page is not visible: sampling stopped and the SSH session is gone.</summary>
    Paused,
    AuthFailed,
    HostKeyMismatch,
    Unreachable,
    CommandFailed,
    Error,
}

public sealed record RouterStatus(RouterLinkState State, string Detail, DateTime AtUtc)
{
    public bool IsOnline => State == RouterLinkState.Online;
}

/// <summary>
/// Owns the single router session used by the page: connect, probe, periodic
/// collection, and the last-good snapshot. All work is off the UI thread; the
/// caller marshals <see cref="StatusChanged"/> itself.
/// </summary>
public sealed class RouterService : IDisposable
{
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _stateLock = new();

    // Capture before queuing work. A stale task must not connect, publish a
    // result or clear the replacement session, even on a quick A → B → A.
    private long _generation;
    private readonly record struct Request(RouterProfile? Profile, long Generation);
    private Request Capture() { lock (_stateLock) return new(_profile, _generation); }
    private RouterProfile? _profile;
    private RouterSshSession? _session;
    private RouterMetrics? _lastMetrics;
    private RouterStatus _status = new(RouterLinkState.Idle, "未配置", DateTime.UtcNow);
    private CancellationTokenSource? _monitorCts;
    private RouterInventory? _lastInventory;
    private DateTime _inventoryAtUtc = DateTime.MinValue;

    /// <summary>Seconds between samples while the router page is visible.</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>Clients/ports/DHCP change slowly; refresh them every 20 s inside the same loop.</summary>
    public int InventorySeconds { get; set; } = 20;

    /// <summary>Last inventory snapshot (clients, ports, DHCP pool); null until the first read.</summary>
    public RouterInventory? LastInventory
    {
        get { lock (_stateLock) return _lastInventory; }
    }

    /// <summary>True only while the page is open; the loop stops the moment it closes.</summary>
    public bool IsMonitoring => Volatile.Read(ref _monitorCts) is not null;

    public RouterStatus Status
    {
        get { lock (_stateLock) return _status; }
    }

    public RouterMetrics? LastMetrics
    {
        get { lock (_stateLock) return _lastMetrics; }
    }

    public RouterProfile? Profile
    {
        get { lock (_stateLock) return _profile; }
    }

    public event Action<RouterStatus>? StatusChanged;

    public void UseProfile(RouterProfile? profile)
    {
        Reset(profile);
        SetState(RouterLinkState.Idle, profile is null ? "未配置" : "等待连接");
    }

    public void Activate(RouterProfile profile)
    {
        if (IsMonitoring && ReferenceEquals(Profile, profile)) return;
        Reset(profile);
        var cts = new CancellationTokenSource();
        Request request;
        lock (_stateLock)
        {
            _monitorCts = cts;
            request = new(profile, _generation);
        }
        SetState(RouterLinkState.Connecting, "页面已打开，正在连接", request);
        _ = MonitorLoopAsync(cts, request);
    }

    public void Deactivate()
    {
        Reset(Profile);
        SetState(RouterLinkState.Paused, "页面已离开，采集已停止");
    }

    private void Reset(RouterProfile? profile)
    {
        RouterSshSession? retired;
        lock (_stateLock)
        {
            ++_generation;
            _monitorCts?.Cancel();
            _monitorCts = null;
            retired = _session;
            _session = null;
            _profile = profile;
            _lastMetrics = null;
            _lastInventory = null;
            _inventoryAtUtc = DateTime.MinValue;
        }
        // Only dispose the captured old session. A deferred Disconnect() could
        // otherwise tear down the next router just after it has connected.
        if (retired is not null) _ = Task.Run(retired.Dispose);
    }

    private async Task MonitorLoopAsync(CancellationTokenSource cts, Request request)
    {
        var token = cts.Token;
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var metrics = await Task.Run(() => RefreshCoreAsync(request)).ConfigureAwait(false);
                if (token.IsCancellationRequested) break;
                bool due;
                lock (_stateLock) due = (DateTime.UtcNow - _inventoryAtUtc).TotalSeconds >= Math.Max(5, InventorySeconds);
                if (metrics is not null && due)
                    await Task.Run(() => RefreshInventoryCoreAsync(request)).ConfigureAwait(false);
                if (token.IsCancellationRequested) break;

                failures = metrics is null ? failures + 1 : 0;
                var seconds = failures switch
                {
                    0 => Math.Max(2, IntervalSeconds),
                    1 => 10,
                    2 => 20,
                    _ => 60,
                };
                await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_monitorCts, cts)) _monitorCts = null;
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Runs the discovery script, folds the result into the profile, persists it.
    /// Offloaded to the pool: the SSH handshake is synchronous and would freeze the
    /// caller (settings page / router page) for up to the 8 s connect timeout.
    /// </summary>
    public Task<RouterProfile?> ProbeAsync(RouterProfile profile, string password) =>
        Task.Run(() => ProbeCoreAsync(profile, password));

    private async Task<RouterProfile?> ProbeCoreAsync(RouterProfile profile, string password)
    {
        Reset(Profile);
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Disconnect();                      // the loop's session is no longer needed
            SetState(RouterLinkState.Connecting, $"正在探测 {profile.Endpoint}");
            using var session = new RouterSshSession(profile);
            try
            {
                if (!session.Connect(password, out var connectError))
                {
                    SetState(session.Failure, connectError);
                    return null;
                }

                var output = session.Run(RouterProbe.Script, 10, out _, out var runError);
                if (string.IsNullOrWhiteSpace(output))
                {
                    SetState(RouterLinkState.CommandFailed, runError.Length > 0 ? runError : "探测命令无输出");
                    return null;
                }

                var result = RouterProbe.Parse(output);
                if (result.Model.Length == 0 && result.Kernel.Length == 0 && result.Distro.Length == 0)
                {
                    SetState(RouterLinkState.CommandFailed, "该设备未返回 OpenWrt/Linux 标识，可能不是标准 SSH 系统");
                    return null;
                }

                RouterProbe.Apply(profile, result);
                if (profile.Fingerprint.Length == 0 && session.ObservedFingerprint.Length > 0)
                    profile.Fingerprint = session.ObservedFingerprint;   // pin on first contact
                profile.LastSuccessUtc = DateTime.UtcNow;
                if (!RouterCredentials.Save(profile, password))
                {
                    SetState(RouterLinkState.Error, "无法保存路由器凭据");
                    return null;
                }
                RouterProfileStore.Upsert(profile);
                lock (_stateLock) _profile = profile;

                SetState(RouterLinkState.Online, $"已连接 {profile.DisplayName}");
                return profile;
            }
            catch (Exception ex)
            {
                SetState(RouterLinkState.Error, ex.Message);
                return null;
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Collects one two-sample cycle; returns null when the session cannot be used.
    /// Never runs on the caller's (UI) thread — the handshake and command are blocking.
    /// </summary>
    public Task<RouterMetrics?> RefreshAsync()
    {
        var request = Capture();
        return Task.Run(() => RefreshCoreAsync(request));
    }

    private async Task<RouterMetrics?> RefreshCoreAsync(Request request)
    {
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var profile = request.Profile;
            if (profile is null || string.IsNullOrEmpty(profile.Host))
            {
                SetState(RouterLinkState.Idle, "未配置", request);
                return null;
            }

            if (EnsureSession(request, profile, out var error, out var failure) is not { } session)
            {
                SetState(failure, error, request);
                return null;
            }

            var output = session.Run(RouterCollector.ScriptFor(profile), 12, out _, out var runError);
            if (string.IsNullOrWhiteSpace(output) || !output.Contains("==END==", StringComparison.Ordinal))
            {
                session.Disconnect();
                SetState(RouterLinkState.CommandFailed, runError.Length > 0 ? runError : "采集命令未完整返回", request);
                return null;
            }

            var metrics = RouterCollector.Parse(output);
            if (double.IsNaN(metrics.MemUsedPercent) && double.IsNaN(metrics.CpuPercent) && metrics.Interfaces.Count == 0)
            {
                SetState(RouterLinkState.CommandFailed, "采集结果无法解析", request);
                return null;
            }

            lock (_stateLock)
            {
                if (request.Generation != _generation) return null;
                _lastMetrics = metrics;
            }
            profile.LastSuccessUtc = DateTime.UtcNow;
            SetState(RouterLinkState.Online, $"已连接 {profile.DisplayName} · 采样 {metrics.SampleInterval.TotalSeconds:0.0} s", request);
            return metrics;
        }
        catch (Exception ex)
        {
            SetState(RouterLinkState.Error, ex.Message, request);
            return null;
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Reads clients / ports / DHCP pool with one extra fixed command. Called by the
    /// page loop only; it never runs when the page is away.
    /// </summary>
    public Task<RouterInventory?> RefreshInventoryAsync()
    {
        var request = Capture();
        return Task.Run(() => RefreshInventoryCoreAsync(request));
    }

    private async Task<RouterInventory?> RefreshInventoryCoreAsync(Request request)
    {
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var profile = request.Profile;
            if (profile is null || string.IsNullOrEmpty(profile.Host)) return null;

            if (EnsureSession(request, profile, out var error, out var failure) is not { } session)
            {
                SetState(failure, error, request);
                return null;
            }

            var output = session.Run(RouterInventoryReader.ScriptFor(profile), 14, out _, out var runError);
            if (string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            var inventory = RouterInventoryReader.Parse(output, profile);
            // A complete empty inventory means that all clients disconnected.
            // Ignore truncated output, never leave a valid empty result stale.
            if (!output.Contains("==END==", StringComparison.Ordinal)) return null;
            RouterStatus current;
            lock (_stateLock)
            {
                if (request.Generation != _generation) return null;
                _lastInventory = inventory;
                _inventoryAtUtc = DateTime.UtcNow;
                current = _status;
            }
            StatusChanged?.Invoke(current);
            return inventory;
        }
        catch (Exception ex)
        {
            SetState(RouterLinkState.Error, ex.Message, request);
            return null;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public void Disconnect()
    {
        lock (_stateLock)
        {
            _session?.Dispose();
            _session = null;
        }
    }

    /// <summary>
    /// Runs ping from the router to every target in one SSH command. On demand only
    /// (button press), so it never competes with the sampling loop unless the page
    /// asks for it.
    /// </summary>
    public Task<IReadOnlyList<RouterLatencyResult>> MeasureLatencyAsync(
        IReadOnlyList<RouterLatencyTarget> targets)
    {
        var request = Capture();
        return Task.Run(() => MeasureLatencyCoreAsync(request, targets));
    }

    private async Task<IReadOnlyList<RouterLatencyResult>> MeasureLatencyCoreAsync(
        Request request, IReadOnlyList<RouterLatencyTarget> targets)
    {
        if (targets.Count == 0) return Array.Empty<RouterLatencyResult>();

        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var profile = request.Profile;
            if (profile is null || string.IsNullOrEmpty(profile.Host)) return Array.Empty<RouterLatencyResult>();

            if (EnsureSession(request, profile, out var error, out var failure) is not { } session)
            {
                SetState(failure, error, request);
                return Array.Empty<RouterLatencyResult>();
            }

            var timeout = 10 + targets.Count * 10;
            var output = session.Run(RouterLatency.ScriptFor(targets), timeout, out _, out _);
            if (string.IsNullOrWhiteSpace(output)) return Array.Empty<RouterLatencyResult>();

            var results = RouterLatency.Parse(output, targets);
            SetState(RouterLinkState.Online, $"已连接 {profile.DisplayName}", request);
            return Capture().Generation == request.Generation ? results : Array.Empty<RouterLatencyResult>();
        }
        catch (Exception ex)
        {
            SetState(RouterLinkState.Error, ex.Message, request);
            return Array.Empty<RouterLatencyResult>();
        }
        finally
        {
            _opLock.Release();
        }
    }

    private RouterSshSession? EnsureSession(Request request, RouterProfile profile, out string error, out RouterLinkState failure)
    {
        error = string.Empty;
        failure = RouterLinkState.Error;
        lock (_stateLock)
        {
            if (request.Generation != _generation) return null;
            if (_session is { IsConnected: true }) return _session;
        }

        var source = profile.SourceDevice;
        var password = source is null ? RouterCredentials.Load(profile) : source.Password;
        if (string.IsNullOrEmpty(password))
        {
            error = "未保存密码，请在设备页编辑连接";
            return null;
        }

        if (source is not null && !string.IsNullOrEmpty(source.Fingerprint))
            profile.Fingerprint = source.Fingerprint;
        var session = new RouterSshSession(profile);
        var retained = false;
        try
        {
            if (!session.Connect(password, out var connectError))
            {
                error = connectError;
                failure = session.Failure;
                return null;
            }

            if (source is not null)
            {
                if (Capture().Generation != request.Generation) return null;
                Devices.DeviceStore.SetFingerprint(source, session.ObservedFingerprint);
                if (source.Fingerprint != session.ObservedFingerprint)
                {
                    failure = RouterLinkState.HostKeyMismatch;
                    error = "设备或主机密钥已变更，请重新选择设备";
                    return null;
                }

                // Discover using this very connection. Device-backed profiles are
                // never probed into the legacy credential store. Basic collection
                // still works if a minimal firmware has no discovery utilities.
                if (profile.LastProbeUtc is null)
                {
                    var output = session.Run(RouterProbe.Script, 10, out _, out _);
                    if (output.Contains("==END==", StringComparison.Ordinal))
                        RouterProbe.Apply(profile, RouterProbe.Parse(output));
                }
            }

            RouterSshSession? previous;
            lock (_stateLock)
            {
                if (request.Generation != _generation) return null;
                previous = _session;
                _session = session;
                retained = true;
            }
            previous?.Dispose();
            return session;
        }
        finally
        {
            if (!retained) session.Dispose();
        }
    }

    private void SetState(RouterLinkState state, string detail, Request? request = null)
    {
        RouterStatus status;
        lock (_stateLock)
        {
            if (request is { } r && r.Generation != _generation) return;
            _status = new RouterStatus(state, detail, DateTime.UtcNow);
            status = _status;
        }
        StatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        Reset(null);
        // In-flight workers still own the gate until their finally blocks run.
    }
}
