namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>Config / proxy / provider writes (ccm_api.h #9-#11, #15-#20, #30).</summary>
public static class CoreConfigService
{
    public static (int rc, string json) GetConfigJson()
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return (NativeCore.CCM_ERR_STATE, string.Empty);
            IntPtr ptr = IntPtr.Zero;
            try
            {
                int rc = NativeCore.ccm_core_get_config_json(core, out ptr);
                if (rc != NativeCore.CCM_OK || ptr == IntPtr.Zero)
                    return (rc, string.Empty);
                return (rc, System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
            }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.GetConfigJson", ex);
                return (NativeCore.CCM_ERR_INTERNAL, string.Empty);
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { NativeCore.ccm_free(ptr); } catch { /* ignore */ }
                }
            }
        }
    }

    public static int SetProxy(string proxy)
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try { return NativeCore.ccm_core_set_proxy(core, proxy ?? string.Empty); }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.SetProxy", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static int SaveConfig()
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try { return NativeCore.ccm_core_save_config(core); }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.SaveConfig", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static (int rc, string proxy) DetectProxy()
    {
        try
        {
            int rc = NativeCore.ccm_net_detect_proxy(null, 0, out nuint needed);
            if (rc != NativeCore.CCM_OK && rc != NativeCore.CCM_ERR_BUFFER_TOO_SMALL)
                return (rc, string.Empty);
            if (needed == 0) return (NativeCore.CCM_OK, string.Empty);
            var buf = new byte[(int)needed];
            rc = NativeCore.ccm_net_detect_proxy(buf, (nuint)buf.Length, out _);
            if (rc != NativeCore.CCM_OK) return (rc, string.Empty);
            return (rc, NativeCore.BytesToUtf8(buf));
        }
        catch (Exception ex)
        {
            Program.Log("CoreConfigService.DetectProxy", ex);
            return (NativeCore.CCM_ERR_INTERNAL, string.Empty);
        }
    }

    public static (int rc, string version) CoreVersion()
    {
        try
        {
            int rc = NativeCore.ccm_core_version(null, 0, out nuint needed);
            if (rc != NativeCore.CCM_OK && rc != NativeCore.CCM_ERR_BUFFER_TOO_SMALL)
                return (rc, string.Empty);
            if (needed == 0) return (NativeCore.CCM_OK, string.Empty);
            var buf = new byte[(int)needed];
            rc = NativeCore.ccm_core_version(buf, (nuint)buf.Length, out _);
            return (rc, rc == NativeCore.CCM_OK ? NativeCore.BytesToUtf8(buf) : string.Empty);
        }
        catch (Exception ex)
        {
            Program.Log("CoreConfigService.CoreVersion", ex);
            return (NativeCore.CCM_ERR_INTERNAL, string.Empty);
        }
    }

    public static int AddProvider(int kind, string name, out string id)
    {
        lock (CoreRuntime.Sync)
        {
            id = string.Empty;
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try
            {
                var buf = new byte[32];
                int rc = NativeCore.ccm_provider_add(core, kind, name, buf, (nuint)buf.Length, out nuint len);
                if (rc == NativeCore.CCM_OK) id = NativeCore.BytesToUtf8(buf);
                return rc;
            }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.AddProvider", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static int RemoveProvider(string id)
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try { return NativeCore.ccm_provider_remove(core, id); }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.RemoveProvider", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static int SetProviderEnabled(string id, bool enabled)
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try { return NativeCore.ccm_provider_set_enabled(core, id, enabled ? (byte)1 : (byte)0); }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.SetProviderEnabled", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static int SetProviderField(string id, int field, string value)
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return NativeCore.CCM_ERR_STATE;
            try { return NativeCore.ccm_provider_set_field(core, id, field, value); }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.SetProviderField", ex);
                return NativeCore.CCM_ERR_INTERNAL;
            }
        }
    }

    public static (int rc, string value) GetProviderField(string id, int field, bool reveal)
    {
        lock (CoreRuntime.Sync)
        {
            var core = CoreRuntime.Core;
            if (!CoreRuntime.IsAvailable) return (NativeCore.CCM_ERR_STATE, string.Empty);
            try
            {
                int rc = NativeCore.ccm_provider_get_field(core, id, field, reveal ? (byte)1 : (byte)0, null, 0, out nuint needed);
                if (rc != NativeCore.CCM_OK && rc != NativeCore.CCM_ERR_BUFFER_TOO_SMALL) return (rc, string.Empty);
                if (needed == 0) return (NativeCore.CCM_OK, string.Empty);
                var buf = new byte[(int)needed];
                rc = NativeCore.ccm_provider_get_field(core, id, field, reveal ? (byte)1 : (byte)0, buf, (nuint)buf.Length, out _);
                return (rc, rc == NativeCore.CCM_OK ? NativeCore.BytesToUtf8(buf) : string.Empty);
            }
            catch (Exception ex)
            {
                Program.Log("CoreConfigService.GetProviderField", ex);
                return (NativeCore.CCM_ERR_INTERNAL, string.Empty);
            }
        }
    }
}
