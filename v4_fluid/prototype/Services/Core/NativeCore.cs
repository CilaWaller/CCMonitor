using System.Runtime.InteropServices;

namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>
/// P/Invoke declarations aligned 1:1 with v4_fluid/core_dll/include/ccm_api.h.
/// Struct layouts are sequential; fixed char arrays are represented as unsafe fixed byte.
/// Caller must set struct_size = (uint)Marshal.SizeOf&lt;T&gt;() before passing structs that require it.
/// </summary>
internal static unsafe class NativeCore
{
    public const string Dll = "ccm_core.dll";
    public const CallingConvention CC = CallingConvention.Cdecl;

    // ---- ABI version (ccm_api.h:28-32) ----
    public const uint CCM_ABI_VERSION_MAJOR = 1u;
    public const uint CCM_ABI_VERSION_MINOR = 0u;
    public const uint CCM_ABI_VERSION_PATCH = 0u;
    public const uint CCM_ABI_VERSION =
        (CCM_ABI_VERSION_MAJOR << 24) | (CCM_ABI_VERSION_MINOR << 16) | CCM_ABI_VERSION_PATCH;

    // ---- result codes (ccm_api.h:37-53) ----
    public const int CCM_OK = 0;
    public const int CCM_ERR_INVALID_ARG = 1;
    public const int CCM_ERR_NOT_FOUND = 2;
    public const int CCM_ERR_NO_MEM = 3;
    public const int CCM_ERR_IO = 4;
    public const int CCM_ERR_PARSE = 5;
    public const int CCM_ERR_CRYPTO = 6;
    public const int CCM_ERR_NETWORK = 7;
    public const int CCM_ERR_BUSY = 8;
    public const int CCM_ERR_STATE = 9;
    public const int CCM_ERR_UNSUPPORTED = 10;
    public const int CCM_ERR_BUFFER_TOO_SMALL = 11;
    public const int CCM_ERR_ALREADY_EXISTS = 12;
    public const int CCM_ERR_CANCELLED = 13;
    public const int CCM_ERR_INTERNAL = 14;

    // ---- capabilities (ccm_api.h:56-63) ----
    public const uint CCM_CAP_CONFIG = 1u << 0;
    public const uint CCM_CAP_QUERY = 1u << 1;
    public const uint CCM_CAP_SYSMON = 1u << 2;
    public const uint CCM_CAP_VAULT = 1u << 3;
    public const uint CCM_CAP_BACKUP = 1u << 4;
    public const uint CCM_CAP_WEBDAV = 1u << 5;

    // ---- event types (ccm_api.h:95-99) ----
    public const uint CCM_EVENT_NONE = 0;
    public const uint CCM_EVENT_QUERY_DONE = 1;
    public const uint CCM_EVENT_ALERT = 2;

    // ---- provider kinds (ccm_api.h:227-233) ----
    public const int CCM_PROVIDER_KIND_VOLCENGINE = 0;
    public const int CCM_PROVIDER_KIND_OPENCODE = 1;
    public const int CCM_PROVIDER_KIND_CODEX = 2;
    public const int CCM_PROVIDER_KIND_DEEPSEEK = 3;
    public const int CCM_PROVIDER_KIND_COUNT = 4;

    // ---- provider field slots (ccm_api.h:236-244) ----
    public const int CCM_PROVIDER_FIELD_AK = 0;
    public const int CCM_PROVIDER_FIELD_SK = 1;
    public const int CCM_PROVIDER_FIELD_PROJECT = 2;
    public const int CCM_PROVIDER_FIELD_API_KEY = 3;
    public const int CCM_PROVIDER_FIELD_AUTH_PATH = 4;
    public const int CCM_PROVIDER_FIELD_ACCOUNT = 5;
    public const int CCM_PROVIDER_FIELD_COUNT = 6;

    // ---- POD: create options (ccm_api.h:71-77) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_create_options_v1
    {
        public uint struct_size;
        public uint abi_version;
        public IntPtr config_dir_utf8; // NULL = default %APPDATA%\CCMonitor
        public IntPtr log_dir_utf8;    // NULL = default
        public uint flags;
    }

    // ---- POD: config load status (ccm_api.h:80-83) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_config_load_status_v1
    {
        public uint struct_size;
        public int status; // 0=OK, 1=MISSING, 2=ERROR
    }

    // ---- POD: event (ccm_api.h:86-93) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_event_v1
    {
        public uint struct_size;
        public uint type;
        public ulong seq;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] id_utf8;
        public int code;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)]
        public byte[] message_utf8;

        public static ccm_event_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_event_v1>(),
            id_utf8 = new byte[24],
            message_utf8 = new byte[160],
        };
    }

    // ---- POD: event sink (ccm_api.h:102-107) ----
    [UnmanagedFunctionPointer(CC)]
    public delegate void ccm_event_post_cb(IntPtr user_data);

    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_event_sink_v1
    {
        public uint struct_size;
        public IntPtr post_cb; // ccm_event_post_cb, hint only
        public IntPtr user_data;
    }

    // ---- POD: provider info (ccm_api.h:110-118) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_provider_info_v1
    {
        public uint struct_size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] id;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] name;
        public int kind;
        public byte enabled;
        public byte has_credentials;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public byte[] reserved;

        public static ccm_provider_info_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_provider_info_v1>(),
            id = new byte[24],
            name = new byte[128],
            reserved = new byte[2],
        };
    }

    // ---- POD: provider kind field meta (ccm_api.h:121-126) ----
    // Size: int32(4) + 64 + 1 + 3(pad) = 72 bytes each; 6 slots = 432 bytes.
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_provider_kind_field_v1
    {
        public int field;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] label_utf8;
        public byte secret;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] reserved;
    }

    // ---- POD: provider kind info (ccm_api.h:129-136) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_provider_kind_v1
    {
        public uint struct_size;
        public int kind;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] slug;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] default_name;
        public int field_count;
        // 6 * sizeof(ccm_provider_kind_field_v1) == 6 * 72 == 432 bytes.
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 432)]
        public byte[] fields_blob;

        public static ccm_provider_kind_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_provider_kind_v1>(),
            slug = new byte[24],
            default_name = new byte[64],
            fields_blob = new byte[432],
        };
    }

    // ---- POD: window (ccm_api.h:139-144) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_window_v1
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] level;
        public double used_percent;
        public long reset_ms;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 96)]
        public byte[] extra;

        public static ccm_window_v1 Create() => new()
        {
            level = new byte[24],
            extra = new byte[96],
        };
    }

    // ---- POD: provider snapshot (ccm_api.h:147-158) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_provider_snapshot_v1
    {
        public uint struct_size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] id;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] name;
        public int kind;
        public byte enabled;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] reserved;
        public int status;
        public int window_count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public ccm_window_v1[] windows;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)]
        public byte[] error;

        public static ccm_provider_snapshot_v1 Create()
        {
            var s = new ccm_provider_snapshot_v1
            {
                struct_size = (uint)Marshal.SizeOf<ccm_provider_snapshot_v1>(),
                id = new byte[24],
                name = new byte[128],
                reserved = new byte[3],
                windows = new ccm_window_v1[8],
                error = new byte[160],
            };
            for (int i = 0; i < 8; i++) s.windows[i] = ccm_window_v1.Create();
            return s;
        }
    }

    // ---- POD: sysmon sample (ccm_api.h:171-180) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_sysmon_sample_v1
    {
        public uint struct_size;
        public double cpu;
        public double mem;
        public double cuda;
        public double vram;
        public byte has_gpu;
        public byte has_cuda;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] reserved;

        public static ccm_sysmon_sample_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_sysmon_sample_v1>(),
            reserved = new byte[6],
        };
    }

    // ---- POD: bar segment (ccm_api.h:161-168) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_bar_segment_v1
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] name;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] text;
        public int color;
        public int nvals;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] val;      // 4 x char[12]
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] vcolor;   // 4 x int32

        public static ccm_bar_segment_v1 Create() => new()
        {
            name = new byte[24],
            text = new byte[32],
            val = new byte[48],
            vcolor = new byte[16],
        };

        public string ValueText(int index)
        {
            int offset = index * 12;
            if (offset + 12 > val.Length) return string.Empty;
            int len = 0;
            while (len < 12 && val[offset + len] != 0) len++;
            return len == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(val, offset, len);
        }
    }

    // ---- POD: vault item view (ccm_api.h:183-188) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_vault_item_view_v1
    {
        public uint struct_size;
        public int kind;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] name;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 448)]
        public byte[] masked; // 7 x char[64]

        public static ccm_vault_item_view_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_vault_item_view_v1>(),
            name = new byte[128],
            masked = new byte[448],
        };

        public string MaskedText(int slot)
        {
            int offset = slot * 64;
            if (offset + 64 > masked.Length) return string.Empty;
            int len = 0;
            while (len < 64 && masked[offset + len] != 0) len++;
            return len == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(masked, offset, len);
        }
    }

    // ---- POD: backup cfg (ccm_api.h:192-209) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_backup_cfg_v1
    {
        public uint struct_size;
        public byte enabled;
        public byte daily_snapshot;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public byte[] reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)]
        public byte[] url;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] save_path;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] user;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] pass;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] passphrase;
        public int keep_days;
        public int auto_interval;
        public long last_run;
        public long last_try;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] last_ok;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)]
        public byte[] last_err;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] last_err_at;

        public static ccm_backup_cfg_v1 Create() => new()
        {
            struct_size = (uint)Marshal.SizeOf<ccm_backup_cfg_v1>(),
            reserved = new byte[2],
            url = new byte[512],
            save_path = new byte[256],
            user = new byte[128],
            pass = new byte[256],
            passphrase = new byte[256],
            last_ok = new byte[24],
            last_err = new byte[160],
            last_err_at = new byte[24],
        };

        public static void SetBytes(byte[] target, string value)
        {
            Array.Clear(target, 0, target.Length);
            if (string.IsNullOrEmpty(value)) return;
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            int n = Math.Min(bytes.Length, target.Length - 1);
            Array.Copy(bytes, target, n);
        }
    }

    // ---- POD: snapshot (ccm_api.h:216-217) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct ccm_snapshot_v1
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)]
        public byte[] name;
        public long size;
        public long mtime;

        public static ccm_snapshot_v1 Create() => new() { name = new byte[160] };
    }

    // ---- ABI functions used by S2 binding ----

    // #1 (ccm_api.h:263)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern uint ccm_abi_version();

    // #4 (ccm_api.h:266-268)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_last_error_message(IntPtr core, byte[]? buf, nuint cap, out nuint out_len);

    // #6 (ccm_api.h:271-272)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_create(ref ccm_create_options_v1 opt, out IntPtr out_core);

    // #7 (ccm_api.h:273)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_destroy(IntPtr core);

    // #8 (ccm_api.h:274-275)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_load_config(IntPtr core, ref ccm_config_load_status_v1 out_status);

    // #12 (ccm_api.h:282)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_count(IntPtr core, out nuint out_count);

    // #13 (ccm_api.h:283-284)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_get(IntPtr core, nuint index, ref ccm_provider_info_v1 out_info);

    // #21 (ccm_api.h:301-302)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_kind_info(int kind, ref ccm_provider_kind_v1 out_info);

    // #22 (ccm_api.h:304-305)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_start(IntPtr core, ccm_event_sink_v1 sink, IntPtr user_data);

    // #23 (ccm_api.h:306)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_stop(IntPtr core);

    // #24 (ccm_api.h:307)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_refresh_all(IntPtr core, byte force);

    [DllImport("ccm_core.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ccm_query_refresh_one(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8);

    // #27 (ccm_api.h:311-313)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_get_overview(
        IntPtr core,
        [In, Out] ccm_provider_snapshot_v1[]? out_arr,
        nuint cap,
        out nuint out_count);

    // #29 (ccm_api.h:317-318)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_poll_event(IntPtr core, ref ccm_event_v1 out_event, uint timeout_ms);

    // #51 (ccm_api.h:355)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_sysmon_sample(ref ccm_sysmon_sample_v1 out_sample);

    // #2 (ccm_api.h:264)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_version(byte[]? buf, nuint cap, out nuint out_len);

    // #3 (ccm_api.h:265)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_capabilities(out ulong out_caps);

    // #5 (ccm_api.h:269)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern void ccm_free(IntPtr p);

    // #9 (ccm_api.h:276)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_save_config(IntPtr core);

    // #10 (ccm_api.h:277-278)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_get_config_json(IntPtr core, out IntPtr out_json_utf8);

    // #11 (ccm_api.h:279-280)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_core_set_proxy(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string proxy_utf8);

    // #14 (ccm_api.h:285-286)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_find(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, out nuint out_index);

    // #15 (ccm_api.h:287-291)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_add(
        IntPtr core, int kind, [MarshalAs(UnmanagedType.LPUTF8Str)] string name_utf8, byte[]? out_id, nuint cap, out nuint out_len);

    // #16 (ccm_api.h:292)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_remove(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8);

    [DllImport("ccm_core.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ccm_provider_move(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, int delta);

    // #18 (ccm_api.h:293-294)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_set_enabled(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, byte enabled);

    // #19 (ccm_api.h:295-296)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_set_field(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, int field, [MarshalAs(UnmanagedType.LPUTF8Str)] string value_utf8);

    // #20 (ccm_api.h:297-300)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_provider_get_field(
        IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, int field, byte reveal_secret,
        byte[]? buf, nuint cap, out nuint out_len);

    // #26 (ccm_api.h:309-310)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_get_snapshot(IntPtr core, [MarshalAs(UnmanagedType.LPUTF8Str)] string id_utf8, ref ccm_provider_snapshot_v1 out_snapshot);

    // #28 (ccm_api.h:314-316)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_query_get_bar_segments(
        IntPtr core, [In, Out] ccm_bar_segment_v1[]? out_arr, nuint cap, out nuint out_count);

    // #30 (ccm_api.h:320)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_net_detect_proxy(byte[]? buf, nuint cap, out nuint out_len);

    // #36-#44 (ccm_api.h:322-335)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_open(IntPtr core, out IntPtr out_vault);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_close(IntPtr vault);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_save(IntPtr vault);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_count(IntPtr vault, out nuint out_count);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_get_item(IntPtr vault, nuint index, ref ccm_vault_item_view_v1 out_item);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_add(IntPtr vault, int kind, [MarshalAs(UnmanagedType.LPUTF8Str)] string name_utf8, out nuint out_index);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_set_field(IntPtr vault, nuint index, int field, [MarshalAs(UnmanagedType.LPUTF8Str)] string? plain_utf8);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_get_field(
        IntPtr vault, nuint index, int field, byte reveal_secret,
        byte[]? buf, nuint cap, out nuint out_len);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_vault_remove(IntPtr vault, nuint index);

    // #45-#50 (ccm_api.h:337-353)
    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_test(ref ccm_backup_cfg_v1 cfg, byte[] err, nuint err_cap);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_run(ref ccm_backup_cfg_v1 cfg, byte[] err, nuint err_cap);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_list_snapshots(
        ref ccm_backup_cfg_v1 cfg, [In, Out] ccm_snapshot_v1[]? out_arr, nuint cap,
        out nuint out_count, byte[] err, nuint err_cap);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_preview_open(
        ref ccm_backup_cfg_v1 cfg, string snapshot_name_utf8, out IntPtr out_preview,
        out int out_items, byte[] err, nuint err_cap);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_restore_preview(IntPtr preview, byte merge, byte[] err, nuint err_cap);

    [DllImport(Dll, CallingConvention = CC)]
    public static extern int ccm_backup_preview_free(IntPtr preview);

    // ---- helpers ----

    public static string PtrToUtf8(byte* ptr, int maxBytes)
    {
        if (ptr == null) return string.Empty;
        int len = 0;
        while (len < maxBytes && ptr[len] != 0) len++;
        if (len == 0) return string.Empty;
        return System.Text.Encoding.UTF8.GetString(ptr, len);
    }

    public static string BytesToUtf8(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return string.Empty;
        int len = Array.IndexOf(bytes, (byte)0);
        if (len < 0) len = bytes.Length;
        if (len == 0) return string.Empty;
        return System.Text.Encoding.UTF8.GetString(bytes, 0, len);
    }

    public static string LastError(IntPtr core)
    {
        try
        {
            int rc = ccm_last_error_message(core, null, 0, out nuint needed);
            if (rc != CCM_OK && rc != CCM_ERR_BUFFER_TOO_SMALL) return $"(err {rc})";
            if (needed == 0) return string.Empty;
            var buf = new byte[(int)needed];
            rc = ccm_last_error_message(core, buf, (nuint)buf.Length, out _);
            if (rc != CCM_OK) return $"(err {rc})";
            int n = Array.IndexOf(buf, (byte)0);
            if (n < 0) n = buf.Length;
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch
        {
            return "(last_error unavailable)";
        }
    }

    public static string ResultName(int rc) => rc switch
    {
        CCM_OK => "OK",
        CCM_ERR_INVALID_ARG => "INVALID_ARG",
        CCM_ERR_NOT_FOUND => "NOT_FOUND",
        CCM_ERR_NO_MEM => "NO_MEM",
        CCM_ERR_IO => "IO",
        CCM_ERR_PARSE => "PARSE",
        CCM_ERR_CRYPTO => "CRYPTO",
        CCM_ERR_NETWORK => "NETWORK",
        CCM_ERR_BUSY => "BUSY",
        CCM_ERR_STATE => "STATE",
        CCM_ERR_UNSUPPORTED => "UNSUPPORTED",
        CCM_ERR_BUFFER_TOO_SMALL => "BUFFER_TOO_SMALL",
        CCM_ERR_ALREADY_EXISTS => "ALREADY_EXISTS",
        CCM_ERR_CANCELLED => "CANCELLED",
        CCM_ERR_INTERNAL => "INTERNAL",
        _ => $"ERR_{rc}"
    };
}

