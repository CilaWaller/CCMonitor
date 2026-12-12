using System.Runtime.Loader;
namespace CCMonitor.V4.Prototype.Services;

public interface IAccountProbe
{
    string DefaultAuthPath {get;}
    CodexAutoProbe.ProbeResult Probe(string? path,bool useEnv);
}

public static class CodexAutoProbe
{
    public sealed record Hit(
        string Name,
        string Url,
        string Key,
        string Hint,
        int Source,
        string SourcePath,
        string Plan,
        string Expiry,
        string Account);

    public sealed record ProbeResult(bool Found, Hit? Hit, IReadOnlyList<string> CheckedSources);

    private static readonly Lazy<IAccountProbe?> Instance=new(()=>{
        try{
            var file=PluginCatalog.FileFor("providers","codex","probe.dll");
            return new AssemblyLoadContext("codex-probe").LoadFromAssemblyPath(file)
                .CreateInstance("AccountProbe") as IAccountProbe;
        }catch(Exception){return null;}
    });
    private static IAccountProbe? Current=>App.UiSmokeProfile==null && PluginCatalog.Enabled("native","codex") ? Instance.Value:null;
    public static string DefaultAuthPath=>Current?.DefaultAuthPath??"插件不可用";
    public static ProbeResult Probe(string? authPath=null,bool useEnv=true)=>
        Current?.Probe(authPath,useEnv)??new(false,null,new[]{"请先安装并启用 Codex 插件"});
}
