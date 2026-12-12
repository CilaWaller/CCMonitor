using System;
using System.Collections.Generic;
using System.Linq;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Devices;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>
/// One router session shared by the page and the settings card. The service is
/// process-wide so switching pages never opens a second SSH connection, but
/// sampling only runs between <see cref="Activate"/> and <see cref="Deactivate"/>.
/// The saved profile list is cached in memory: the router page reloads on every
/// visit, and hitting the disk (plus the de-dupe write-back) there is pointless.
/// </summary>
public static class RouterRuntime
{
    private static readonly object Sync = new();
    private static List<RouterProfile>? _profiles;

    static RouterRuntime() => DeviceStore.Changed += ReloadProfiles;

    public static RouterService Service { get; } = new() { IntervalSeconds = 5, InventorySeconds = 20 };

    public static RouterProfile? Current { get; private set; }

    public static List<RouterProfile> Profiles()
    {
        lock (Sync)
        {
            if (_profiles is null)
            {
                try { _profiles = RouterProfileStore.Load(); }
                catch { _profiles = new List<RouterProfile>(); }
                // 2026-12-09: touching the profile list is the migration point
                // for passwords still living in Windows Credential Manager.
                try { RouterCredentials.MigrateAll(_profiles); } catch { }

                // The device editor only writes devices.json. Project its OpenWrt
                // entries into this picker, keeping unmatched legacy profiles.
                var saved = _profiles;
                var routers = DeviceStore.All.Where(d => d.Kind == DeviceKind.OpenWrt).ToList();
                _profiles = routers.Select(device =>
                {
                    var previous = saved.FirstOrDefault(p => SameEndpoint(p, device));
                    return new RouterProfile
                    {
                        Id = "device:" + device.Id,
                        SourceDevice = device,
                        Host = device.Host,
                        Port = device.Port,
                        User = device.User,
                        Alias = device.Name,
                        Fingerprint = !string.IsNullOrWhiteSpace(device.Fingerprint)
                            ? device.Fingerprint : previous?.Fingerprint ?? string.Empty,
                    };
                }).ToList();
                _profiles.AddRange(saved.Where(p => !routers.Any(d => SameEndpoint(p, d))));
            }
            return _profiles.ToList();
        }
    }

    /// <summary>Drops the in-memory list; the next <see cref="Profiles"/> call re-reads routers.json.</summary>
    public static void ReloadProfiles()
    {
        lock (Sync)
        {
            _profiles = null;
            if (Current is null) return;
            Current = null;
            Service.UseProfile(null);
        }
    }

    private static bool SameEndpoint(RouterProfile profile, DeviceEntry device)
        => string.Equals(profile.Host, device.Host, StringComparison.OrdinalIgnoreCase)
            && profile.Port == device.Port && profile.User == device.User;

    public static bool SelectDevice(DeviceEntry device)
    {
        lock (Sync)
        {
            var profile = Profiles().FirstOrDefault(p => ReferenceEquals(p.SourceDevice, device));
            if (profile is null) return false;
            Select(profile);
            return true;
        }
    }

    public static RouterProfile? DefaultProfile() => Profiles().FirstOrDefault();

    /// <summary>Points the service at a profile; drops any previous session.</summary>
    public static void Select(RouterProfile? profile)
    {
        lock (Sync)
        {
            Current = profile;
            Service.UseProfile(profile);

            if (profile is not null)
            {
                _profiles ??= new List<RouterProfile>();
                var index = _profiles.FindIndex(p => p.Id == profile.Id);
                if (index >= 0) _profiles[index] = profile;
                else _profiles.Add(profile);
            }
        }
    }

    /// <summary>Loads the first saved router. Returns null when nothing is configured.</summary>
    public static RouterProfile? SelectDefault()
    {
        var profile = DefaultProfile();
        if (profile is not null) Select(profile);
        return profile;
    }

    /// <summary>Router page became visible.</summary>
    public static void Activate()
    {
        var profile = Current ?? SelectDefault();
        if (profile is null) return;
        Service.IntervalSeconds = profile.SourceDevice?.RefreshSeconds ?? 5;
        Service.Activate(profile);
    }

    /// <summary>Router page left the visual tree, or the window was minimized.</summary>
    public static void Deactivate() => Service.Deactivate();

    public static bool IsActivated => Service.IsMonitoring;
}
