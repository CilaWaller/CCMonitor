using System.Runtime.Loader;
using System.IO;
using static CCMonitor.V4.Prototype.Services.TaskbarBarWindow;

namespace CCMonitor.V4.Prototype.Services;

public interface IBarPlugin
{
    int ApiVersion {get;}
    int[] Render(IntPtr dc,List<TileData> tiles,TileMetrics metrics,string flagCode,BarStyleSpec style,bool light);
}
internal static class BarPluginLoader
{
    private static readonly Dictionary<string,IBarPlugin?> Loaded=new();
    public static void Reject(string id,Exception e)
    {
        lock(Loaded)Loaded[id]=null;
        Program.Log("Bar plugin "+id,e);
    }
    public static IBarPlugin? Resolve(string id)
    {
        lock(Loaded)
        {
            if(Loaded.TryGetValue(id,out var old))return old;
            var path=PluginCatalog.FileFor("bars",id,"bar.dll");
            var context=new AssemblyLoadContext("bar:"+id);
            var assembly=context.LoadFromAssemblyPath(path);
            var plugin=assembly.CreateInstance("BarPlugin") as IBarPlugin;
            if(plugin?.ApiVersion!=1)throw new InvalidDataException("Expected BarPlugin v1");
            return Loaded[id]=plugin;
        }
    }
}
