using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Router;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>
/// 统一采样入口：本机走 core + PDH，远程走一条长连 SSH 会话。
/// 同一台设备的两次采样互斥（上一轮没回来就跳过这一轮），不会堆连接。
/// </summary>
public static class DeviceProbeService
{
    private sealed class SessionHolder
    {
        public required DeviceEntry Device { get; init; }
        public required RouterSshSession Session { get; init; }
        public RemoteCounters? Counters { get; set; }

        public bool Matches(DeviceEntry device)
            => Device.Host == device.Host && Device.Port == device.Port && Device.User == device.User
            && Device.Password == device.Password
            && (Device.Fingerprint == device.Fingerprint || Session.ObservedFingerprint == device.Fingerprint);
    }

    private sealed class DeviceSampler
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile bool Retired;
        public SessionHolder? Holder;

        public void ReleaseRetiredSession()
        {
            if (!Retired || !Gate.Wait(0)) return;
            try
            {
                var holder = Holder;
                Holder = null;
                holder?.Session.Dispose();
            }
            catch (Exception ex)
            {
                Program.Log("DeviceProbeService.DisposeSession", ex);
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    private static readonly ConcurrentDictionary<string, DeviceSampler> Samplers = new(StringComparer.Ordinal);

    public static async Task<DeviceSnapshot?> SampleAsync(DeviceEntry device, CancellationToken token = default)
    {
        var sampler = Samplers.GetOrAdd(device.Id, _ => new DeviceSampler());
        if (token.IsCancellationRequested || !sampler.Gate.Wait(0)) return null;

        try
        {
            var snapshot = await Task.Run(() =>
            {
                if (sampler.Retired) return null;
                if (device.IsLocal) return SampleLocal();

                if (sampler.Holder is null || !sampler.Holder.Matches(device))
                {
                    sampler.Holder?.Session.Dispose();
                    sampler.Holder = Create(device);
                }

                return SampleRemote(device, sampler.Holder, persistFingerprint: true, token);
            }, token).ConfigureAwait(false);
            return sampler.Retired || token.IsCancellationRequested ? null : snapshot;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Program.Log("DeviceProbeService.Sample", ex);
            return DeviceSnapshot.Offline(ex.Message);
        }
        finally
        {
            sampler.Gate.Release();
            sampler.ReleaseRetiredSession();
        }
    }

    /// <summary>单独测试编辑表单，不复用或改写已保存设备的 SSH 会话和指纹。</summary>
    public static Task<DeviceSnapshot> ProbeDraftAsync(DeviceEntry draft)
        => Task.Run(() =>
        {
            if (draft.IsLocal) return SampleLocal();
            var holder = Create(draft);
            using var session = holder.Session;
            return SampleRemote(draft, holder, persistFingerprint: false, CancellationToken.None);
        });

    /// <summary>设备被删除或改地址时，丢掉旧会话与计数器。</summary>
    public static void Forget(string id)
    {
        if (!Samplers.TryRemove(id, out var sampler)) return;
        sampler.Retired = true;
        _ = Task.Run(sampler.ReleaseRetiredSession);
    }

    /// <summary>导入或退出时释放所有已缓存的 SSH 会话，正在采样的会话在返回时释放。</summary>
    public static void ForgetAll()
    {
        foreach (var id in Samplers.Keys) Forget(id);
    }

    private static DeviceSnapshot SampleLocal()
    {
        var sys = AppServices.Sysmon.Sample();
        var host = HostMetricsService.Sample(includeGpu: true);
        var cores = HostMetricsService.SamplePerCoreCpu();
        var top = TopProcessService.Sample(3);

        return new DeviceSnapshot
        {
            Online = true,
            SampledAt = DateTime.Now,
            HostName = Environment.MachineName,
            OsName = "Windows " + Environment.OSVersion.Version.ToString(3),
            Kernel = Environment.OSVersion.VersionString,
            Uptime = LinuxProbe.FormatUptime(Environment.TickCount64 / 1000),
            Cores = Environment.ProcessorCount,
            CpuPercent = sys.Cpu,
            CorePercents = cores,
            CpuTempC = host.ThermalCelsius,
            MemPercent = sys.Mem,
            MemTotalBytes = host.MemTotalBytes,
            MemUsedBytes = host.MemTotalBytes > host.MemAvailBytes
                ? host.MemTotalBytes - host.MemAvailBytes
                : 0,
            NetDownBps = host.NetDownBytesPerSec,
            NetUpBps = host.NetUpBytesPerSec,
            NetInterface = host.NetAdapter,
            DiskReadBps = host.DiskReadBytesPerSec,
            DiskWriteBps = host.DiskWriteBytesPerSec,
            TopProcesses = top.Select(t => $"{t.Name} {t.Percent:0.#}%").ToArray(),
            Gpus = LocalGpuProbe.Sample(host.MemTotalBytes),
        };
    }

    private static DeviceSnapshot SampleRemote(DeviceEntry device, SessionHolder holder, bool persistFingerprint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!holder.Session.IsConnected && !holder.Session.Connect(device.Password, out var error))
        {
            Program.Log($"DeviceProbe {device.Name}: connect failed {error}");
            return DeviceSnapshot.Offline(error);
        }

        // 首次握手时 RouterSshSession 会把观测到的指纹写回 profile，这里同步回设备台账。
        if (persistFingerprint && string.IsNullOrWhiteSpace(device.Fingerprint))
        {
            DeviceStore.SetFingerprint(device, holder.Session.ObservedFingerprint);
        }

        token.ThrowIfCancellationRequested();
        // Authentication secrets belong to the SSH handshake only. Optional GPU
        // counters that require elevated access stay unavailable for this user.
        var text = holder.Session.Run(device.Kind == DeviceKind.OpenWrt ? LinuxProbe.RouterScript : LinuxProbe.Script, 15, out _, out var runError);

        if (string.IsNullOrWhiteSpace(text))
        {
            var reason = string.IsNullOrWhiteSpace(runError) ? "SSH 无输出" : runError;
            Program.Log($"DeviceProbe {device.Name}: empty output {reason}");
            return DeviceSnapshot.Offline(reason);
        }

        try
        {
            var snapshot = LinuxProbe.Parse(text, holder.Counters, out var counters);
            if (snapshot.Online) holder.Counters = counters;
            if (string.IsNullOrWhiteSpace(snapshot.HostName)) snapshot.HostName = device.Name;
            if (string.IsNullOrWhiteSpace(snapshot.OsName)) snapshot.OsName = device.KindName;
            return snapshot;
        }
        catch (Exception ex)
        {
            Program.Log($"DeviceProbe {device.Name}: parse failed", ex);
            return DeviceSnapshot.Offline("采集结果解析失败：" + ex.Message);
        }
    }

    private static SessionHolder Create(DeviceEntry device)
    {
        var profile = new RouterProfile
        {
            Id = device.Id,
            Alias = device.Name,
            Host = device.Host,
            Port = device.Port <= 0 ? 22 : device.Port,
            User = device.User,
            Fingerprint = device.Fingerprint,
        };
        return new SessionHolder
        {
            Device = device.Clone(),
            Session = new RouterSshSession(profile),
        };
    }
}
