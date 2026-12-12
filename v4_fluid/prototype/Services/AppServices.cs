namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// The single place that owns service instances.
///
/// Before this, call sites mixed four lifetimes: static classes, `.Shared`,
/// `.Instance`, and `new()` per page (and one `new CoreSysmonService()` per
/// sample in the taskbar bar). One accessor makes the lifetime obvious, keeps
/// state in one object, and gives tests a seam to swap in fakes.
/// </summary>
public static class AppServices
{
    private static readonly Lazy<Core.CoreQueryService> QueryLazy = new(() => new Core.CoreQueryService());
    private static readonly Lazy<Core.CoreSysmonService> SysmonLazy = new(() => new Core.CoreSysmonService());

    public static Core.CoreQueryService Query => QueryLazy.Value;
    public static Core.CoreSysmonService Sysmon => SysmonLazy.Value;

    // These two already expose a process-wide instance; the registry just makes
    // them reachable through the same door instead of two different spellings.
    public static Core.CoreVaultService Vault => Core.CoreVaultService.Shared;
    public static Providers.HostProviderService HostProviders => Providers.HostProviderService.Instance;
}
