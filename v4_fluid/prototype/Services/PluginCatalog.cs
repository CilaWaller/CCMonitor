using System.IO;
using System.Text.Json;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services;

internal sealed record SurfacePlugin(string Id,string Name,string Engine="",string Description="",
    string Accent="",bool Enabled=true,int Version=1,int Width=112,int Gap=6)
{
    public int Color => Accent.Length==7 ? Convert.ToInt32(Accent[1..],16) : 0;
}

internal static class PluginCatalog
{
    internal static string Root => Path.Combine(AppContext.BaseDirectory,"Plugins");
    private static string Profile => Path.Combine(UiSettings.ConfigDir,"plugins");
    private static readonly JsonSerializerOptions Options=new(){PropertyNameCaseInsensitive=true};
    internal static readonly List<string> Errors=new();
    internal static volatile List<SurfacePlugin> Bars=Load("bars");
    internal static volatile List<SurfacePlugin> Savers=Load("savers");
    internal static volatile List<SurfacePlugin> Providers=Load("providers");
    internal static void Reload()
    {
        Errors.Clear();
        Bars = Load("bars");
        Savers = Load("savers");
        Providers = Load("providers");
    }

    internal static SurfacePlugin Face(string? id) => Savers.FirstOrDefault(x=>x.Enabled && x.Id==id) ?? Savers.First(x=>x.Enabled);
    internal static bool Valid(string? id) => !string.IsNullOrEmpty(id) && id.Length<=30 &&
        id.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
    internal static string FileFor(string group,string id,string file){
        if(!Valid(id))throw new InvalidDataException("Invalid plugin id");
        return Path.Combine(Root,group,id,file);
    }
    private static string Marker(string group,string id){
        if(string.IsNullOrEmpty(id)||!id.All(c=>char.IsLetterOrDigit(c)||c is '-' or '_'))throw new InvalidDataException();
        return Path.Combine(Profile,"disabled",group+"-"+id.ToLowerInvariant()+".off");
    }
    internal static bool Enabled(string group,string id)=> !File.Exists(Marker(group,id));
    internal static void SetEnabled(string group,string id,bool enabled){
        var file=Marker(group,id);
        if(!enabled) AtomicConfigFile.WriteAllText(file,"disabled");
        else if(File.Exists(file))File.Delete(file);
    }
    internal static void Write(string group,SurfacePlugin p){
        SetEnabled(group=="providers"?"native":group,p.Id,p.Enabled);
    }
    private static SurfacePlugin Read(string file){
        var info=new FileInfo(file);
        if(info.Length>16384 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
        var p=JsonSerializer.Deserialize<SurfacePlugin>(File.ReadAllText(file),Options);
        if(p==null||p.Version!=1||!Valid(p.Id)||string.IsNullOrWhiteSpace(p.Name)||p.Name.Length>48||
           p.Width is <64 or >320 || p.Gap is <0 or >32 || p.Description==null || p.Accent==null ||
           (p.Accent!="" && (p.Accent.Length!=7||p.Accent[0]!='#'||!p.Accent.Skip(1).All(Uri.IsHexDigit))))
            throw new InvalidDataException();
        return p;
    }
    private static List<SurfacePlugin> Load(string group){
        var items=new List<SurfacePlugin>();
        var dir=Path.Combine(Root,group);
        var old=Path.Combine(Profile,group);
        var key=group=="providers"?"native":group;
        var dll=group switch {"bars"=>"bar.dll","savers"=>"saver.dll",_=>"provider.dll"};
        try{
            if(Directory.Exists(dir))foreach(var path in Directory.EnumerateDirectories(dir).OrderBy(x=>x).Take(256)){
                var id=Path.GetFileName(path);
                if(!File.Exists(Path.Combine(path,"plugin.json")))continue;
                try{
                    var p=Read(Path.Combine(path,"plugin.json"));
                    if(p.Id!=id||!File.Exists(FileFor(group,id,dll))||File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException();
                    var legacy=Path.Combine(old,id+".json");
                    if(File.Exists(legacy) && !File.Exists(Marker(key,id)+".migrated")){
                        try{
                            if(!Read(legacy).Enabled)SetEnabled(key,id,false);
                            AtomicConfigFile.WriteAllText(Marker(key,id)+".migrated","4.12");
                        }catch(Exception){Errors.Add(id);}
                    }
                    items.Add(p with {Engine=id,Enabled=Enabled(key,id)});
                }catch(Exception){Errors.Add(group+"/"+id);}
            }
            // Legacy profile variants can change metadata, never the executable path.
            if(Directory.Exists(old))foreach(var path in Directory.EnumerateFiles(old,"*.json").Take(128)){
                try{
                    var p=Read(path);
                    if(Path.GetFileName(path)!=p.Id+".json")throw new InvalidDataException();
                    var engine=items.FirstOrDefault(x=>x.Id==p.Engine&&x.Engine==p.Engine);
                    if(engine==null)continue;
                    var migrated=Marker(key,p.Id)+".migrated";
                    if(!p.Enabled&&!File.Exists(migrated)){
                        SetEnabled(key,p.Id,false);
                        AtomicConfigFile.WriteAllText(migrated,"4.12");
                    }
                    if(group!="providers" && items.All(x=>x.Id!=p.Id))
                        items.Add(p with {Enabled=Enabled(key,p.Id),Width=engine.Width,Gap=engine.Gap});
                }catch(Exception){Errors.Add(Path.GetFileName(path));}
            }
        }catch(Exception){Errors.Add(group);}
        if(group!="providers"&&!items.Any(x=>x.Enabled)){
            if(items.Count>0)items[0]=items[0] with {Enabled=true};
            else items.Add(new("missing","未安装插件","missing"));
            Errors.Add(group);
        }
        return items;
    }
}
