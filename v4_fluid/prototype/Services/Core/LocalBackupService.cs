using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class LocalSnapshot
{
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public long Size { get; init; }

    /// <summary>快照格式版本（manifest 里的 format）。旧包没有这个字段，按 1 处理。</summary>
    public int Format { get; init; } = 1;

    /// <summary>创建该快照的程序版本。</summary>
    public string AppVersion { get; init; } = string.Empty;
}

/// <summary>
/// 备份 manifest（写进 zip 根部的 manifest.json）。
///
/// 为什么需要它：早期版本只写了一句 {"created":...,"files":N,...}，
/// 没有格式版本、没有程序版本、没有文件清单，跨版本恢复时无法判断
/// "这个包能不能直接用""里面到底有什么"，只能靠猜。
/// </summary>
public sealed class BackupManifest
{
    /// <summary>快照格式版本。恢复端按它决定如何解析。</summary>
    public int Format { get; set; } = 2;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>生成该快照的程序版本（如 4.2.3）。</summary>
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>来源机器的配置目录，仅作诊断信息，恢复时不使用。</summary>
    public string SourceDir { get; set; } = string.Empty;

    /// <summary>包内文件清单：相对路径 → 字节数。</summary>
    public Dictionary<string, long> Files { get; set; } = new();

    /// <summary>是否包含会话目录（sessions/）。</summary>
    public bool IncludesSessions { get; set; }

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// 离线快照服务：把配置目录里**所有**用户状态打包成一个 zip，
/// 并写入带版本信息的 manifest，便于跨版本恢复。
///
/// 与 core 的 ccm_backup_* （WebDAV）无关：那个走网络，这里是本地文件。
/// </summary>
public static class LocalBackupService
{
    /// <summary>当前快照格式版本。加字段时递增，恢复端据此兼容旧包。</summary>
    public const int CurrentFormat = 2;

    /// <summary>必须备份的状态文件（存在才备）。</summary>
    private static readonly string[] StateFiles =
    {
        "vault.json",          // 密码本（明文存储）
        "config.json",         // 供应商配置
        "ui-settings.json",    // 界面/悬浮条/屏保设置
        "routers.json",        // 软路由连接配置
        "routers-credentials.json", // 软路由密码（明文）
        "backup.json",         // 备份自身设置（目标目录等）
        "proxy-runtime.json",  // 代理运行时状态
        "glass.json",          // 玻璃效果参数（旧版遗留）
    };

    /// <summary>
    /// 永远不备份的内容：日志、崩溃转储、本服务自己生成的快照。
    /// 这些体积大又没有恢复价值，还会让 zip 膨胀到几百 MB。
    /// </summary>
    private static readonly string[] NeverBackup =
    {
        "ccmonitor.log", "proxy.log", "startup.log", "startup.old.log",
        "scr-debug.log",
    };

    private static bool IsNeverBackup(string name) =>
        NeverBackup.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase))
        || name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
        || name.Contains(".bak", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("snapshot-", StringComparison.OrdinalIgnoreCase);

    private static string BackupRoot =>
        string.IsNullOrWhiteSpace(UiSettings.Current.BackupSavePath)
            ? UiSettings.DefaultBackupDir
            : UiSettings.Current.BackupSavePath;

    /// <summary>当前程序版本，写进 manifest 便于跨版本识别。</summary>
    private static string AppVersion
    {
        get
        {
            try
            {
                var v = typeof(LocalBackupService).Assembly.GetName().Version;
                return v is null ? "unknown" : $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch { return "unknown"; }
        }
    }

    /// <summary>
    /// 生成一个完整快照（单个 zip）。
    /// includeSessions=true 时把 sessions/ 子目录也打进去（体积可能较大）。
    /// </summary>
    public static (bool ok, string message, LocalSnapshot? snapshot) Create(bool includeSessions = false)
    {
        var staging = string.Empty;
        try
        {
            var root = BackupRoot;
            Directory.CreateDirectory(root);

            var stamp = DateTime.Now;
            var baseName = "snapshot-" + stamp.ToString("yyyyMMdd-HHmmss");
            var zipPath = Path.Combine(root, baseName + ".zip");

            // 先在临时目录里组装，再整体压成一个 zip，避免把原始目录弄脏
            // 在备份目录下建临时子目录来组装内容。
            //
            // 之前用 Path.GetTempPath()，但 %TEMP% 在受限环境下可能不可写
            // （本机 Temp 就长期有 ACL 故障），CreateDirectory 直接抛
            // UnauthorizedAccessException，备份静默失败。
            // 备份目录本身必然可写（马上就要往里写 zip），用它最稳。
            staging = Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            var manifest = new BackupManifest
            {
                Format = CurrentFormat,
                CreatedAt = stamp,
                AppVersion = AppVersion,
                SourceDir = UiSettings.ConfigDir,
                IncludesSessions = includeSessions,
            };

            int copied = 0;
            foreach (var file in StateFiles)
            {
                var src = Path.Combine(UiSettings.ConfigDir, file);
                if (!File.Exists(src)) continue;
                var dst = Path.Combine(staging, file);
                File.Copy(src, dst, overwrite: true);
                manifest.Files[file] = new FileInfo(dst).Length;
                copied++;
            }

            // 2026-12-10: 宿主插件供应商的账号凭据与插件定义在
            // %APPDATA%\CCMonitor\providers 下，历史上不在 StateFiles 里，
            // 导致本地快照恢复后 CommandCode 等插件供应商全部消失。
            // 这里按目录递归收进快照，恢复端已经支持从 zip 的任意相对路径还原。
            var providersDir = Path.Combine(UiSettings.ConfigDir, "providers");
            if (Directory.Exists(providersDir))
            {
                foreach (var src in Directory.EnumerateFiles(providersDir, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(src);
                    if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rel = Path.GetRelativePath(UiSettings.ConfigDir, src);
                    var dst = Path.Combine(staging, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.Copy(src, dst, overwrite: true);
                    manifest.Files[rel.Replace('\\', '/')] = new FileInfo(dst).Length;
                    copied++;
                }
            }

            if (includeSessions)
            {
                var sessions = Path.Combine(UiSettings.ConfigDir, "sessions");
                if (Directory.Exists(sessions))
                {
                    foreach (var f in Directory.EnumerateFiles(sessions, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(UiSettings.ConfigDir, f);
                        var dst = Path.Combine(staging, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        File.Copy(f, dst, overwrite: true);
                        manifest.Files[rel.Replace('\\', '/')] = new FileInfo(dst).Length;
                        copied++;
                    }
                }
            }

            File.WriteAllText(Path.Combine(staging, "manifest.json"),
                JsonSerializer.Serialize(manifest, BackupManifest.Json),
                new System.Text.UTF8Encoding(false));

            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

            var info = new FileInfo(zipPath);
            return (true, $"已生成 {baseName}.zip（{copied} 个文件）",
                new LocalSnapshot
                {
                    Name = Path.GetFileName(zipPath),
                    Path = zipPath,
                    CreatedAt = stamp,
                    Size = info.Length,
                    Format = CurrentFormat,
                    AppVersion = AppVersion,
                });
        }
        catch (Exception ex)
        {
            Program.Log("LocalBackupService.Create", ex);
            return (false, ex.Message, null);
        }
        finally
        {
            try { if (staging.Length > 0 && Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch { /* 临时目录清理失败不影响结果 */ }
        }
    }

    /// <summary>读取某个 zip 的 manifest；旧包没有 manifest 时返回 null。</summary>
    public static BackupManifest? ReadManifest(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry("manifest.json");
            if (entry is null) return null;
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            return JsonSerializer.Deserialize<BackupManifest>(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            Program.Log("LocalBackupService.ReadManifest", ex);
            return null;
        }
    }

    public static IReadOnlyList<LocalSnapshot> List()
    {
        var list = new List<LocalSnapshot>();
        try
        {
            var root = BackupRoot;
            if (!Directory.Exists(root)) return list;

            foreach (var file in Directory.EnumerateFiles(root, "*.zip", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(file);
                var manifest = ReadManifest(file);
                list.Add(new LocalSnapshot
                {
                    Name = info.Name,
                    Path = info.FullName,
                    CreatedAt = manifest?.CreatedAt.ToLocalTime() ?? info.LastWriteTime,
                    Size = info.Length,
                    Format = manifest?.Format ?? 1,
                    AppVersion = manifest?.AppVersion ?? string.Empty,
                });
            }
        }
        catch (Exception ex)
        {
            Program.Log("LocalBackupService.List", ex);
        }
        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>
    /// 从快照恢复。
    ///   merge=true  → 只补当前缺失的文件，已有文件保持不动
    ///   merge=false → 覆盖（覆盖前会自动做一次当前状态的快照）
    ///
    /// 跨版本兼容：
    ///   · 未知的新格式（Format &gt; CurrentFormat）拒绝恢复，避免写坏配置
    ///   · 旧格式（无 manifest / Format=1）按"包里有什么就恢复什么"处理
    /// </summary>
    public static (bool ok, string message) Restore(LocalSnapshot snapshot, bool merge)
    {
        try
        {
            if (!File.Exists(snapshot.Path)) return (false, "快照文件不存在");

            var manifest = ReadManifest(snapshot.Path);
            if (manifest is not null && manifest.Format > CurrentFormat)
            {
                return (false,
                    $"该快照来自更新的版本（格式 {manifest.Format} > 当前 {CurrentFormat}），" +
                    "请升级 CCMonitor 后再恢复");
            }

            // 覆盖前先保一份当前状态，回滚成本几乎为零
            if (!merge)
            {
                var safety = Create();
                if (safety.ok && safety.snapshot is not null)
                {
                    Program.Log($"LocalBackupService.Restore: pre-restore snapshot {safety.snapshot.Name}");
                }
            }

            using var zip = ZipFile.OpenRead(snapshot.Path);
            Directory.CreateDirectory(UiSettings.ConfigDir);

            int restored = 0, skipped = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;

                // manifest 只是元数据，不落盘
                if (string.Equals(entry.FullName, "manifest.json", StringComparison.OrdinalIgnoreCase)) continue;

                var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (rel.Contains("..", StringComparison.Ordinal)) continue;   // 拒绝路径穿越
                if (Path.IsPathRooted(rel)) continue;                        // 拒绝绝对路径/盘符条目

                var dst = Path.Combine(UiSettings.ConfigDir, rel);
                if (merge && File.Exists(dst)) { skipped++; continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                entry.ExtractToFile(dst, overwrite: true);
                restored++;
            }

            UiSettings.Reload();
            return (true, merge
                ? $"已补齐 {restored} 个缺失文件（合并模式，跳过 {skipped} 个已存在文件）"
                : $"已恢复 {restored} 个文件（覆盖模式，恢复前已自动备份当前状态）");
        }
        catch (Exception ex)
        {
            Program.Log("LocalBackupService.Restore", ex);
            return (false, ex.Message);
        }
    }
}
