using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace CCMonitor.V4.Prototype.Models;

/// <summary>设备类型：决定图标、探测方式与点击卡片后进入的详情页。</summary>
public enum DeviceKind
{
    Windows = 0,
    OpenWrt = 1,
    Ubuntu = 2,
    FnOS = 3,
}

/// <summary>显卡类型：核显只有 3D 与共享显存，独显才有 CUDA / 专用显存 / 温度。</summary>
public enum GpuKind
{
    Discrete = 0,
    Integrated = 1,
    Other = 2,
}

/// <summary>
/// 一台被监控的设备。密码按用户要求明文存放（与密码本/软路由口径一致），
/// 落在 %APPDATA%\CCMonitor\devices.json，不进安装包。
/// </summary>
public sealed class DeviceEntry
{
    [JsonRequired]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public DeviceKind Kind { get; set; } = DeviceKind.Ubuntu;

    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string User { get; set; } = "root";
    public string Password { get; set; } = string.Empty;

    /// <summary>首次连接后钉住的主机密钥指纹；为空表示尚未确认。</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>这台设备独立的采样间隔（秒）。</summary>
    public int RefreshSeconds { get; set; } = 5;

    /// <summary>添加设备时探测到的显卡数量（0 表示还没探测过）。</summary>
    public int GpuCount { get; set; }

    /// <summary>探测到的显卡摘要，例如「NVIDIA RTX 4080（独显）· Intel UHD 770（核显）」。</summary>
    public string GpuSummary { get; set; } = string.Empty;

    /// <summary>被用户删掉的显卡卡（键为「名字#类型#序号」），详情页不再显示。</summary>
    public List<string> HiddenGpus { get; set; } = new();

    [JsonIgnore]
    public bool IsLocal => Kind == DeviceKind.Windows && string.IsNullOrWhiteSpace(Host);

    [JsonIgnore]
    public string KindName => Kind switch
    {
        DeviceKind.Windows => "Windows",
        DeviceKind.OpenWrt => "OpenWrt",
        DeviceKind.Ubuntu => "Ubuntu",
        DeviceKind.FnOS => "fnOS",
        _ => "设备",
    };

    [JsonIgnore]
    public string Target => IsLocal ? "本机" : $"{User}@{Host}:{Port}";

    public DeviceEntry Clone() => (DeviceEntry)MemberwiseClone();
}

/// <summary>一张显卡的指标。核显只填 3D 与共享显存，独显再加 CUDA / 专用显存 / 温度 / 功耗。</summary>
public sealed class GpuMetric
{
    public bool HasGpu { get; set; }
    public string Name { get; set; } = string.Empty;
    public GpuKind Kind { get; set; } = GpuKind.Other;

    /// <summary>同机内序号，0 起；用于卡片标题与去重。</summary>
    public int Index { get; set; }

    /// <summary>3D 引擎占用（Windows PDH \GPU Engine 的 engtype_3D）。</summary>
    public double GpuPercent { get; set; } = double.NaN;

    /// <summary>CUDA 核占用（nvidia-smi utilization.gpu）。</summary>
    public double CudaPercent { get; set; } = double.NaN;

    public double TempC { get; set; } = double.NaN;

    /// <summary>专用显存（独显 VRAM），MB。</summary>
    public double MemUsedMb { get; set; } = double.NaN;
    public double MemTotalMb { get; set; } = double.NaN;

    /// <summary>共享显存（核显的「虚拟显存」），MB。</summary>
    public double SharedUsedMb { get; set; } = double.NaN;
    public double SharedTotalMb { get; set; } = double.NaN;

    public double PowerW { get; set; } = double.NaN;
    public string Driver { get; set; } = string.Empty;
    public string CudaVersion { get; set; } = string.Empty;

    public bool IsIntegrated => Kind == GpuKind.Integrated;

    /// <summary>独显才展示 CUDA / 专用显存 / 温度那一组。</summary>
    public bool HasCuda => HasGpu && Kind != GpuKind.Integrated;

    public double MemPercent => MemTotalMb > 0 && !double.IsNaN(MemUsedMb)
        ? Math.Clamp(MemUsedMb / MemTotalMb * 100, 0, 100)
        : double.NaN;

    public double SharedPercent => SharedTotalMb > 0 && !double.IsNaN(SharedUsedMb)
        ? Math.Clamp(SharedUsedMb / SharedTotalMb * 100, 0, 100)
        : double.NaN;

    /// <summary>温度按 100 °C 归一，卡片上与其它占用同口径显示。</summary>
    public double TempPercent => double.IsNaN(TempC) || TempC <= 0
        ? double.NaN
        : Math.Clamp(TempC, 0, 100);

    public GpuMetric Clone() => (GpuMetric)MemberwiseClone();
}

/// <summary>一次采样结果。本地与 SSH 设备共用一个形状，页面只认它。</summary>
public sealed class DeviceSnapshot
{
    public bool Online { get; set; }
    public string Error { get; set; } = string.Empty;

    public string HostName { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string Kernel { get; set; } = string.Empty;
    public string Uptime { get; set; } = string.Empty;

    public double CpuPercent { get; set; } = double.NaN;
    public double[] CorePercents { get; set; } = Array.Empty<double>();
    public int Cores { get; set; }
    public int? LanDeviceCount { get; set; }
    public double CpuTempC { get; set; } = double.NaN;

    public double MemPercent { get; set; } = double.NaN;
    public ulong MemTotalBytes { get; set; }
    public ulong MemUsedBytes { get; set; }

    /// <summary>本机探测到的全部显卡，一张一行；没有显卡时为空。</summary>
    public List<GpuMetric> Gpus { get; set; } = new();

    /// <summary>
    /// 本轮的显卡段没读到（脚本输出被截断、sudo 读不到 /sys 等）。
    /// 真为 true 时页面应沿用上一帧，而不是把显卡卡清空。
    /// </summary>
    public bool GpuUnknown { get; set; }

    /// <summary>卡片速览用：优先独显，其次第一张。</summary>
    [JsonIgnore]
    public GpuMetric Gpu =>
        Gpus.FirstOrDefault(g => g.HasGpu && g.Kind == GpuKind.Discrete)
        ?? Gpus.FirstOrDefault(g => g.HasGpu)
        ?? new GpuMetric();

    public double NetDownBps { get; set; } = double.NaN;
    public double NetUpBps { get; set; } = double.NaN;
    public string NetInterface { get; set; } = string.Empty;

    public double DiskReadBps { get; set; } = double.NaN;
    public double DiskWriteBps { get; set; } = double.NaN;

    public double Load1 { get; set; } = double.NaN;
    public double Load5 { get; set; } = double.NaN;
    public double Load15 { get; set; } = double.NaN;

    public string[] TopProcesses { get; set; } = Array.Empty<string>();

    public DateTime SampledAt { get; set; } = DateTime.Now;

    public static DeviceSnapshot Offline(string error) => new()
    {
        Online = false,
        Error = error,
        SampledAt = DateTime.Now,
    };
}
