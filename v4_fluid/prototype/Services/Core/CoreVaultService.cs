using System.Text;
using System.Text.Json;

namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>Vault item kinds (v2_baseline/include/vault.h:39-40).</summary>
public enum VaultKind
{
    Api = 0,
    Clash = 1,
    Account = 2,
    Prompt = 3,
}

/// <summary>Field slots (vault.h:44-53).</summary>
public enum VaultField
{
    Url = 0,
    Key = 1,
    Sub = 2,
    User = 3,
    Pass = 4,
    Note = 5,
    Prompt = 6,
}

public sealed class VaultEntry
{
    public int Index { get; init; }
    public VaultKind Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    /// <summary>Masked / preview text per slot, empty when the slot is unset.</summary>
    public string[] Fields { get; init; } = new string[7];

    public string KindName => Kind switch
    {
        VaultKind.Api => "API Key",
        VaultKind.Clash => "Clash 订阅",
        VaultKind.Account => "账号",
        VaultKind.Prompt => "提示词",
        _ => "未知",
    };

    /// <summary>Best "identity" column for the list: user / url / sub / prompt preview.</summary>
    public string SecondaryText
    {
        get
        {
            foreach (var slot in new[] { VaultField.User, VaultField.Url, VaultField.Sub })
            {
                var v = Fields[(int)slot];
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
            foreach (var slot in new[] { VaultField.Key, VaultField.Pass })
            {
                var v = Fields[(int)slot];
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
            var note = Fields[(int)VaultField.Note];
            return string.IsNullOrWhiteSpace(note) ? "未填写" : note;
        }
    }

    public bool HasSecret => !string.IsNullOrWhiteSpace(Fields[(int)VaultField.Key])
                             || !string.IsNullOrWhiteSpace(Fields[(int)VaultField.Pass])
                             || !string.IsNullOrWhiteSpace(Fields[(int)VaultField.Sub]);
}

/// <summary>Thin wrapper over ccm_vault_* (ccm_api.h #36-#44).</summary>
public sealed class CoreVaultService : IDisposable
{
    /// <summary>Process-wide vault handle; pages share it instead of re-opening.</summary>
    public static CoreVaultService Shared { get; } = new();

    // StartupTasks opens the vault on a background thread while the UI can hit
    // the vault page at the same time; without this guard both would see a null
    // handle and open the core vault twice.
    private static readonly object Gate = CoreRuntime.Sync;
    private bool _disposed;
    internal const int MaxEntries = 64; // CCM_VAULT_MAX in vault.h

    // Native storage truncates oversized inputs, even on success. Validate
    // byte counts before any mutation, including whole-book restores.
    internal static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Contains('\0') && Encoding.UTF8.GetByteCount(name) <= 127;

    internal static bool Supports(VaultKind kind, VaultField field) => kind switch
    {
        VaultKind.Api => field is VaultField.Url or VaultField.Key,
        VaultKind.Clash => field == VaultField.Sub,
        VaultKind.Account => field is VaultField.User or VaultField.Pass or VaultField.Note,
        VaultKind.Prompt => field == VaultField.Prompt,
        _ => false,
    };

    internal static bool IsValidValue(VaultField field, string? value)
    {
        if (value is null || value.Contains('\0')) return false;
        // Legacy ciphertext is identified by this prefix. A new literal value
        // with that prefix would make the entire book unreadable on restart.
        if (field is not (VaultField.Url or VaultField.Note) &&
            value.StartsWith("enc:", StringComparison.Ordinal)) return false;
        return Encoding.UTF8.GetByteCount(value) <= (field == VaultField.Prompt ? 32768 : 4096);
    }

    private IntPtr _vault;

    public bool IsOpen { get { lock (Gate) return _vault != IntPtr.Zero; } }

    public (bool ok, string error) Open()
    {
        lock (Gate)
        {
            if (_disposed) return (false, "密码本已关闭");
            if (_vault != IntPtr.Zero) return (true, string.Empty);

            var core = CoreRuntime.Core;
            if (core == IntPtr.Zero) return (false, CoreRuntime.InitError ?? "core 未初始化");

            try
            {
                int rc = NativeCore.ccm_vault_open(core, out _vault);
                if (rc != NativeCore.CCM_OK || _vault == IntPtr.Zero)
                {
                    _vault = IntPtr.Zero;
                    return (false, $"ccm_vault_open: {NativeCore.ResultName(rc)}");
                }
                rc = NativeCore.ccm_vault_count(_vault, out nuint count);
                if (rc != NativeCore.CCM_OK || (count == 0 && !IsEmptyBookOnDisk()))
                {
                    CloseHandle();
                    return (false, "原密码本无法读取，已保留文件。请检查文件内容和访问权限后重新载入。");
                }
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                CloseHandle();
                Program.Log("CoreVaultService.Open", ex);
                return (false, "密码本无法读取，已保留文件。");
            }
        }
    }

    // ABI v1 returns OK and count=0 even when vault_load_ex reported ERROR.
    // A non-empty or malformed file must never become an empty export.
    private static bool IsEmptyBookOnDisk()
    {
        var root = Environment.GetEnvironmentVariable("CCM_APPDATA");
        var dir = string.IsNullOrEmpty(root) ? UiSettings.ConfigDir : Path.Combine(root, "CCMonitor");
        try
        {
            using var file = File.OpenRead(Path.Combine(dir, "vault.json"));
            using var doc = JsonDocument.Parse(file);
            var book = doc.RootElement;
            return book.ValueKind == JsonValueKind.Object &&
                   (!book.TryGetProperty("schema", out var schema) || schema.GetInt32() == 1) &&
                   book.TryGetProperty("items", out var items) &&
                   items.ValueKind == JsonValueKind.Array && items.GetArrayLength() == 0;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    public (bool ok, string error) Reload()
    {
        lock (Gate)
        {
            CloseHandle();
            return Open();
        }
    }

    public IReadOnlyList<VaultEntry> LoadAll(out string? error)
    {
        lock (Gate) return LoadAllLocked(out error);
    }

    private IReadOnlyList<VaultEntry> LoadAllLocked(out string? error)
    {
        error = null;
        var list = new List<VaultEntry>();
        if (_vault == IntPtr.Zero && !Open().ok)
        {
            error = "密码本未打开";
            return list;
        }

        try
        {
            int rc = NativeCore.ccm_vault_count(_vault, out nuint count);
            if (rc != NativeCore.CCM_OK)
            {
                error = $"ccm_vault_count: {NativeCore.ResultName(rc)}";
                return list;
            }

            for (nuint i = 0; i < count; i++)
            {
                var view = NativeCore.ccm_vault_item_view_v1.Create();
                rc = NativeCore.ccm_vault_get_item(_vault, i, ref view);
                if (rc != NativeCore.CCM_OK)
                {
                    error = $"读取密码本第 {i + 1} 条失败（{NativeCore.ResultName(rc)}）";
                    return Array.Empty<VaultEntry>();
                }

                var fields = new string[7];
                for (int s = 0; s < 7; s++)
                {
                    fields[s] = view.MaskedText(s);
                }

                list.Add(new VaultEntry
                {
                    Index = (int)i,
                    Kind = (VaultKind)view.kind,
                    Name = NativeCore.BytesToUtf8(view.name),
                    Fields = fields,
                });
            }
        }
        catch (Exception ex)
        {
            Program.Log("CoreVaultService.LoadAll", ex);
            error = ex.Message;
            return Array.Empty<VaultEntry>();
        }

        return list;
    }

    public int Add(VaultKind kind, string name, out int index)
    {
        lock (Gate) return AddLocked(kind, name, out index);
    }

    private int AddLocked(VaultKind kind, string name, out int index)
    {
        index = -1;
        if (!IsValidName(name)) return NativeCore.CCM_ERR_INVALID_ARG;
        if (_vault == IntPtr.Zero) Open();
        if (_vault == IntPtr.Zero) return NativeCore.CCM_ERR_STATE;
        try
        {
            int rc = NativeCore.ccm_vault_add(_vault, (int)kind, name, out nuint outIndex);
            if (rc == NativeCore.CCM_OK) index = (int)outIndex;
            return rc;
        }
        catch (Exception ex)
        {
            Program.Log("CoreVaultService.Add", ex);
            return NativeCore.CCM_ERR_INTERNAL;
        }
    }

    public int Remove(int index) => Call(v => NativeCore.ccm_vault_remove(v, (nuint)index), "Remove");

    public int SetField(int index, VaultField field, string value) =>
        !IsValidValue(field, value) ? NativeCore.CCM_ERR_INVALID_ARG :
        Call(v => NativeCore.ccm_vault_set_field(v, (nuint)index, (int)field, value), "SetField");

    /// <summary>Renames an item through the CCM_VAULT_SLOT_NAME pseudo slot (-1).</summary>
    public int SetFieldName(int index, string name) =>
        !IsValidName(name) ? NativeCore.CCM_ERR_INVALID_ARG :
        Call(v => NativeCore.ccm_vault_set_field(v, (nuint)index, -1, name), "SetFieldName");

    public int Save() => Call(NativeCore.ccm_vault_save, "Save");

    public (int rc, string value) GetField(int index, VaultField field, bool reveal)
    {
        lock (Gate) return GetFieldLocked(index, field, reveal);
    }

    private (int rc, string value) GetFieldLocked(int index, VaultField field, bool reveal)
    {
        if (_vault == IntPtr.Zero) Open();
        if (_vault == IntPtr.Zero) return (NativeCore.CCM_ERR_STATE, string.Empty);
        try
        {
            // Probe call must pass a real buffer: ccm_vault_get_field rejects buf==NULL
            // with CCM_ERR_INVALID_ARG before the capacity check, which is why the copy
            // button used to report "nothing to copy".
            var probe = new byte[1];
            int rc = NativeCore.ccm_vault_get_field(
                _vault, (nuint)index, (int)field, reveal ? (byte)1 : (byte)0,
                probe, 1, out nuint needed);
            // ABI v1 also returns ERR_CRYPTO for an unset optional field.
            // Only treat it as empty when the independent masked read is empty.
            if (reveal && rc == NativeCore.CCM_ERR_CRYPTO)
            {
                int masked = NativeCore.ccm_vault_get_field(
                    _vault, (nuint)index, (int)field, 0, probe, 1, out nuint maskedLength);
                if (masked == NativeCore.CCM_OK && maskedLength == 1)
                    return (NativeCore.CCM_OK, string.Empty);
            }
            if (rc != NativeCore.CCM_OK && rc != NativeCore.CCM_ERR_BUFFER_TOO_SMALL)
                return (rc, string.Empty);
            if (needed <= 1) return (NativeCore.CCM_OK, string.Empty);

            var buf = new byte[(int)needed];
            rc = NativeCore.ccm_vault_get_field(
                _vault, (nuint)index, (int)field, reveal ? (byte)1 : (byte)0,
                buf, (nuint)buf.Length, out _);
            if (rc != NativeCore.CCM_OK) return (rc, string.Empty);
            return (rc, NativeCore.BytesToUtf8(buf));
        }
        catch (Exception ex)
        {
            Program.Log("CoreVaultService.GetField", ex);
            return (NativeCore.CCM_ERR_INTERNAL, string.Empty);
        }
    }

    // Changes stay in the C handle until its atomic save succeeds. On failure
    // discard that handle so no later save can commit a partial edit.
    internal int Commit(Func<int> mutate)
    {
        lock (Gate)
        {
            if (!Open().ok) return NativeCore.CCM_ERR_STATE;
            bool committed = false;
            try
            {
                int rc = mutate();
                if (rc == NativeCore.CCM_OK) rc = Save();
                committed = rc == NativeCore.CCM_OK;
                return rc;
            }
            finally
            {
                if (!committed) CloseHandle();
            }
        }
    }

    public int SaveEntry(VaultKind kind, string name, IReadOnlyDictionary<VaultField, string> fields,
        int? existingIndex = null) => Commit(() =>
    {
        int index = existingIndex ?? -1;
        int rc = existingIndex.HasValue ? SetFieldName(index, name) : Add(kind, name, out index);
        if (rc != NativeCore.CCM_OK) return rc;
        foreach (var pair in fields)
        {
            if (!Supports(kind, pair.Key)) return NativeCore.CCM_ERR_INVALID_ARG;
            rc = SetField(index, pair.Key, pair.Value);
            if (rc != NativeCore.CCM_OK) return rc;
        }
        return NativeCore.CCM_OK;
    });

    public int DeleteEntry(int index) => Commit(() => Remove(index));

    private int Call(Func<IntPtr, int> action, string tag)
    {
        lock (Gate) return CallLocked(action, tag);
    }

    private int CallLocked(Func<IntPtr, int> action, string tag)
    {
        if (_vault == IntPtr.Zero) Open();
        if (_vault == IntPtr.Zero) return NativeCore.CCM_ERR_STATE;
        try
        {
            return action(_vault);
        }
        catch (Exception ex)
        {
            Program.Log($"CoreVaultService.{tag}", ex);
            return NativeCore.CCM_ERR_INTERNAL;
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _disposed = true;
            CloseHandle();
        }
    }

    private void CloseHandle()
    {
        if (_vault == IntPtr.Zero) return;
        try
        {
            NativeCore.ccm_vault_close(_vault);
        }
        catch (Exception ex)
        {
            Program.Log("CoreVaultService.CloseHandle", ex);
        }
        finally
        {
            _vault = IntPtr.Zero;
        }
    }
}
