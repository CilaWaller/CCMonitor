using System.IO;
using Microsoft.UI.Xaml;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Services;

internal static class PluginDirectoryMonitor
{
    private static string? _lastProviders;
    public static void Attach(FrameworkElement page, Action refresh)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        string? last = null;
        bool busy = false;
        async void Scan()
        {
            if (busy || !page.IsLoaded) return;
            busy = true;
            try
            {
                var (all, providers) = await Task.Run(Stamp);
                if (!page.IsLoaded || last == all) return;
                PluginCatalog.Reload();
                if (_lastProviders != providers)
                {
                    AppServices.HostProviders.RefreshDefinitions();
                    _lastProviders = providers;
                }
                refresh();
                last = all;
            }
            catch (Exception ex) { Program.Log("Plugin directory refresh", ex); }
            finally { busy = false; }
        }
        timer.Tick += (_, _) => Scan();
        page.Loaded += (_, _) => { last = null; Scan(); timer.Start(); };
        page.Unloaded += (_, _) => timer.Stop();
    }

    private static (string, string) Stamp()
    {
        static string Files(string path, int depth)
        {
            if (!Directory.Exists(path)) return "";
            var options = new EnumerationOptions { RecurseSubdirectories = depth > 0,
                MaxRecursionDepth = depth, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return string.Join("|", new DirectoryInfo(path).EnumerateFiles("*", options)
                .Where(f => f.Extension.ToLowerInvariant() is ".json" or ".dll" or ".off" or ".png")
                .OrderBy(f => f.FullName).Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        }
        var profile = Path.Combine(UiSettings.ConfigDir, "plugins");
        var providers = Files(Path.Combine(PluginCatalog.Root,"providers"),1) + Files(HostProviderService.PluginsDir,0);
        return (providers + Files(Path.Combine(PluginCatalog.Root,"bars"),1)
            + Files(Path.Combine(PluginCatalog.Root,"savers"),1) + Files(profile,1), providers);
    }
}
