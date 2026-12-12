using System.Runtime.InteropServices;

namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class CoreSysmonService
{
    public Models.SysStatsSnapshot Sample()
    {
        if (CoreRuntime.Core == IntPtr.Zero)
        {
            return Models.SysStatsSnapshot.Unavailable(CoreRuntime.InitError ?? "core 未初始化");
        }

        try
        {
            var sample = NativeCore.ccm_sysmon_sample_v1.Create();
            int rc = NativeCore.ccm_sysmon_sample(ref sample);
            if (rc != NativeCore.CCM_OK)
            {
                return Models.SysStatsSnapshot.Unavailable($"ccm_sysmon_sample: {NativeCore.ResultName(rc)}");
            }

            return new Models.SysStatsSnapshot
            {
                Cpu = sample.cpu,
                Mem = sample.mem,
                Cuda = sample.cuda,
                Vram = sample.vram,
                HasGpu = sample.has_gpu != 0,
                HasCuda = sample.has_cuda != 0,
                SampledAt = DateTime.Now,
            };
        }
        catch (Exception ex)
        {
            Program.Log("CoreSysmonService.Sample", ex);
            return Models.SysStatsSnapshot.Unavailable(ex.Message);
        }
    }
}
