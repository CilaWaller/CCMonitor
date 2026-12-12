using System.IO;
using System.Runtime.Loader;
using System.Threading;

namespace CCMonitor.V4.Prototype.Services.Providers;

// Only packages installed alongside the program can supply executable code.
// Imported JSON, backups and account files never supply an assembly path.
public interface IQuotaAdapter
{
    int ApiVersion {get;}
    string Id {get;}
    bool IsConfigured(IReadOnlyDictionary<string,string> fields);
    Task<PluginQueryOutcome> QueryAsync(IReadOnlyDictionary<string,string> fields,CancellationToken cancellation);
}

internal static class ProviderAdapters
{
    private static readonly Dictionary<string,IQuotaAdapter> Instances=new(StringComparer.Ordinal);
    internal static bool Installed(string id)=>PluginCatalog.Valid(id) &&
        File.Exists(PluginCatalog.FileFor("providers",id,"provider.json")) &&
        File.Exists(PluginCatalog.FileFor("providers",id,"adapter.dll"));
    internal static IQuotaAdapter? Get(string id)
    {
        if(App.UiSmokeProfile!=null || !PluginCatalog.Enabled("http",id) || !Installed(id))return null;
        lock(Instances){
            if(Instances.TryGetValue(id,out var adapter))return adapter;
            try{
                var path=PluginCatalog.FileFor("providers",id,"adapter.dll");
                var context=new AssemblyLoadContext("quota:"+id);
                var candidate=context.LoadFromAssemblyPath(path).CreateInstance("ProviderAdapter") as IQuotaAdapter;
                if(candidate?.ApiVersion!=1 || candidate.Id!=id)return null;
                return Instances[id]=candidate;
            }catch(Exception){return null;}
        }
    }
    internal static bool Ready(string id,IReadOnlyDictionary<string,string> fields)
    {
        try{return Get(id)?.IsConfigured(fields)==true;}
        catch(Exception){return false;}
    }
    internal static async Task<PluginQueryOutcome> Run(string id,IReadOnlyDictionary<string,string> fields,CancellationToken token)
    {
        var adapter=Get(id);
        if(adapter==null)return new(){Error="供应商适配器不可用"};
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try{
            limit.Token.ThrowIfCancellationRequested();
            var result=await adapter.QueryAsync(fields,limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            if(result==null || result.Windows==null || result.Windows.Any(x=>x==null || !double.IsFinite(x.UsedPercent)))
                return new(){Error="插件返回的额度无效"};
            return result;
        }catch(OperationCanceledException){return new(){Error="请求已取消或超时"};}
        catch(Exception){return new(){Error="供应商插件执行失败"};}
    }
}
