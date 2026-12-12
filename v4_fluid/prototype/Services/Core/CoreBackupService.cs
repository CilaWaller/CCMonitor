namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class BackupSnapshot
{
    public string Name { get; init; } = string.Empty;
    public long Size { get; init; }
    public long Mtime { get; init; }

    public DateTime LocalTime => DateTimeOffset.FromUnixTimeSeconds(Mtime).LocalDateTime;
}

/// <summary>Backup / WebDAV calls (ccm_api.h #45-#50).</summary>
public static class CoreBackupService
{
    private const int ErrCap = 512;

    internal static NativeCore.ccm_backup_cfg_v1 BuildCfg(string? url = null, string? user = null,
        string? pass = null, string? savePath = null, bool enabled = true)
    {
        var s = UiSettings.Current;
        var cfg = NativeCore.ccm_backup_cfg_v1.Create();
        cfg.enabled = enabled ? (byte)1 : (byte)0;
        cfg.keep_days = 7;
        NativeCore.ccm_backup_cfg_v1.SetBytes(cfg.url, url ?? s.BackupUrl);
        NativeCore.ccm_backup_cfg_v1.SetBytes(cfg.user, user ?? s.BackupUser);
        NativeCore.ccm_backup_cfg_v1.SetBytes(cfg.pass, pass ?? string.Empty);
        NativeCore.ccm_backup_cfg_v1.SetBytes(cfg.save_path,
            string.IsNullOrWhiteSpace(savePath) ? (string.IsNullOrWhiteSpace(s.BackupSavePath) ? UiSettings.DefaultBackupDir : s.BackupSavePath) : savePath);
        NativeCore.ccm_backup_cfg_v1.SetBytes(cfg.passphrase, string.Empty);
        return cfg;
    }

    public static (int rc, string error) Test()
    {
        var cfg = BuildCfg();
        var err = new byte[ErrCap];
        try
        {
            int rc = NativeCore.ccm_backup_test(ref cfg, err, (nuint)err.Length);
            return (rc, Decode(err));
        }
        catch (Exception ex)
        {
            Program.Log("CoreBackupService.Test", ex);
            return (NativeCore.CCM_ERR_INTERNAL, ex.Message);
        }
    }

    public static (int rc, string error) Run()
    {
        var cfg = BuildCfg();
        var err = new byte[ErrCap];
        try
        {
            int rc = NativeCore.ccm_backup_run(ref cfg, err, (nuint)err.Length);
            return (rc, Decode(err));
        }
        catch (Exception ex)
        {
            Program.Log("CoreBackupService.Run", ex);
            return (NativeCore.CCM_ERR_INTERNAL, ex.Message);
        }
    }

    public static (int rc, string error, IReadOnlyList<BackupSnapshot> items) ListSnapshots()
    {
        var cfg = BuildCfg();
        var err = new byte[ErrCap];
        var result = new List<BackupSnapshot>();
        try
        {
            nuint cap = 32;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var arr = new NativeCore.ccm_snapshot_v1[(int)cap];
                for (int i = 0; i < arr.Length; i++) arr[i] = NativeCore.ccm_snapshot_v1.Create();

                int rc = NativeCore.ccm_backup_list_snapshots(
                    ref cfg, arr, cap, out nuint count, err, (nuint)err.Length);
                if (rc == NativeCore.CCM_ERR_BUFFER_TOO_SMALL && count > cap)
                {
                    cap = count;
                    continue;
                }
                if (rc != NativeCore.CCM_OK)
                {
                    return (rc, Decode(err), result);
                }

                nuint n = count < cap ? count : cap;
                for (nuint i = 0; i < n; i++)
                {
                    result.Add(new BackupSnapshot
                    {
                        Name = NativeCore.BytesToUtf8(arr[(int)i].name),
                        Size = arr[(int)i].size,
                        Mtime = arr[(int)i].mtime,
                    });
                }
                return (NativeCore.CCM_OK, string.Empty, result);
            }
            return (NativeCore.CCM_ERR_INTERNAL, "快照列表读取失败", result);
        }
        catch (Exception ex)
        {
            Program.Log("CoreBackupService.ListSnapshots", ex);
            return (NativeCore.CCM_ERR_INTERNAL, ex.Message, result);
        }
    }

    public static (int rc, string error) RestorePreview(string snapshotName, bool merge)
    {
        var cfg = BuildCfg();
        var err = new byte[ErrCap];
        try
        {
            int rc = NativeCore.ccm_backup_preview_open(
                ref cfg, snapshotName, out IntPtr preview, out int items, err, (nuint)err.Length);
            if (rc != NativeCore.CCM_OK || preview == IntPtr.Zero)
            {
                return (rc, Decode(err));
            }

            try
            {
                rc = NativeCore.ccm_backup_restore_preview(preview, merge ? (byte)1 : (byte)0, err, (nuint)err.Length);
                return (rc, rc == NativeCore.CCM_OK ? $"已恢复 {items} 条" : Decode(err));
            }
            finally
            {
                NativeCore.ccm_backup_preview_free(preview);
            }
        }
        catch (Exception ex)
        {
            Program.Log("CoreBackupService.RestorePreview", ex);
            return (NativeCore.CCM_ERR_INTERNAL, ex.Message);
        }
    }

    private static string Decode(byte[] buffer)
    {
        int len = Array.IndexOf(buffer, (byte)0);
        if (len < 0) len = buffer.Length;
        return len == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(buffer, 0, len);
    }
}
