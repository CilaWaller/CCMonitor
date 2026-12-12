using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>
/// Router passwords are stored in a plaintext sidecar so a config file copied
/// to another PC still carries them. The old Windows Credential Manager copy is
/// read once for migration and then kept only as a cleanup target.
/// File: %APPDATA%\CCMonitor\routers-credentials.json
/// </summary>
public static class RouterCredentials
{
    private const uint CredTypeGeneric = 1;
    private const int ErrorNotFound = 1168;
    private const string StoreSchema = "ccmonitor-router-credentials";
    private static readonly object Sync = new();
    private static Dictionary<string, string>? _cache;

    private static string StorePath => Path.Combine(Core.UiSettings.ConfigDir, "routers-credentials.json");

    public static string TargetFor(RouterProfile profile) => TargetFor(profile.Host, profile.Port);

    public static string TargetFor(string host, int port) => $"CCMonitor/Router/{host}:{port}";

    public static bool Save(RouterProfile profile, string password)
    {
        if (string.IsNullOrEmpty(profile.Host) || string.IsNullOrEmpty(password)) return false;
        return Save(TargetFor(profile), profile.User, password);
    }

    public static bool Save(string target, string userName, string password)
    {
        if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(password)) return false;
        lock (Sync)
        {
            try
            {
                var store = new Dictionary<string, string>(LoadStore(), StringComparer.OrdinalIgnoreCase);
                store[target] = password;
                return WriteStore(store);
            }
            catch
            {
                return false;
            }
        }
    }

    public static string? Load(RouterProfile profile) => Load(TargetFor(profile));

    public static string? Load(string target)
    {
        if (string.IsNullOrEmpty(target)) return null;
        lock (Sync)
        {
            var store = LoadStore();
            if (store.TryGetValue(target, out var value) && !string.IsNullOrEmpty(value))
                return value;

            // One-time migration from the pre-4.6.20 Credential Manager entry.
            var legacy = App.UiSmokeProfile is null ? ReadLegacy(target) : null;
            if (!string.IsNullOrEmpty(legacy))
            {
                var migrated = new Dictionary<string, string>(store, StringComparer.OrdinalIgnoreCase) { [target] = legacy };
                WriteStore(migrated);
                return legacy;
            }
            return null;
        }
    }

    public static bool Exists(RouterProfile profile) => Load(profile) is { Length: > 0 };

    public static void Delete(RouterProfile profile) => _ = TryDelete(profile);

    public static bool TryDelete(RouterProfile profile)
    {
        string target = TargetFor(profile);
        bool persisted;
        lock (Sync)
        {
            try
            {
                var store = new Dictionary<string, string>(LoadStore(), StringComparer.OrdinalIgnoreCase);
                persisted = !store.Remove(target) || WriteStore(store);
            }
            catch
            {
                persisted = false;
            }
            if (!persisted) return false;
            return App.UiSmokeProfile is not null
                || CredDelete(target, CredTypeGeneric, 0) || Marshal.GetLastWin32Error() == ErrorNotFound;
        }
    }

    /// <summary>Reads every profile once, which migrates all legacy credentials.</summary>
    public static void MigrateAll(IEnumerable<RouterProfile> profiles)
    {
        foreach (var profile in profiles)
            _ = Load(profile);
    }

    private static Dictionary<string, string> LoadStore()
    {
        if (_cache is not null) return _cache;
        try
        {
            if (!File.Exists(StorePath))
                return _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var text = File.ReadAllText(StorePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<StoreFile>(text);
            if (doc is null || !string.Equals(doc.Schema, StoreSchema, StringComparison.Ordinal))
                return _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            return _cache = new Dictionary<string, string>(
                doc.Credentials ?? new Dictionary<string, string>(),
                StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool WriteStore(Dictionary<string, string> store)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            var doc = new StoreFile
            {
                Schema = StoreSchema,
                Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Credentials = store,
            };
            var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
            var tmp = StorePath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, StorePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            _cache = store;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadLegacy(string target)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var ptr) || ptr == IntPtr.Zero) return null;
        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(ptr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            var text = Encoding.Unicode.GetString(bytes);
            Array.Clear(bytes, 0, bytes.Length);
            return text;
        }
        catch
        {
            return null;
        }
        finally
        {
            CredFree(ptr);
        }
    }

    private sealed class StoreFile
    {
        public string Schema { get; set; } = StoreSchema;
        public string Updated { get; set; } = string.Empty;
        public Dictionary<string, string> Credentials { get; set; } = new();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public long LastWritten;           // FILETIME (8 bytes)
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
