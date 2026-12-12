using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CCMonitor.V4.Prototype.Services.Providers;

public sealed partial class ProviderAdapter : IQuotaAdapter
{
    public int ApiVersion => 1;
    public string Id => "commandcode";
    private static readonly ProviderPluginDefinition Definition=Load();
    private static ProviderPluginDefinition Load()
    {
        using var stream=typeof(ProviderAdapter).Assembly.GetManifestResourceStream("Request.json");
        return JsonSerializer.Deserialize<ProviderPluginDefinition>(stream!)!;
    }
    public bool IsConfigured(IReadOnlyDictionary<string,string> fields) =>
        !string.IsNullOrWhiteSpace(fields.GetValueOrDefault("apiKey")) ||
        !string.IsNullOrWhiteSpace(TryReadCommandCodeKey());
    public async Task<PluginQueryOutcome> QueryAsync(IReadOnlyDictionary<string,string> fields,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value=fields.GetValueOrDefault("apiKey");
        if(string.IsNullOrWhiteSpace(value))value=TryReadCommandCodeKey();
        if(string.IsNullOrWhiteSpace(value))return new(){Error="请配置 API Key 或登录 CLI"};
        var args=new Dictionary<string,string>{{"apiKey",value.Trim()}};
        var result=await ProviderPluginEngine.QueryHttpAsync(Definition,args,ct).ConfigureAwait(false);
        if(result.Status!=0)return result;
        var windows=result.Windows.ToList();
        ct.ThrowIfCancellationRequested();
        await ApplyCommandCodeMonthlyResetAsync(windows,args,ct).ConfigureAwait(false);
        return new(){Status=0,Windows=windows};
    }
}
