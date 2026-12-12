using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Providers;

// Synthetic local session only. No real account or local CLI access.
public sealed class ProviderAdapter : IQuotaAdapter
{
    public int ApiVersion => 1;
    public string Id => "sessiondemo";
    public bool IsConfigured(IReadOnlyDictionary<string,string> fields)=>true;
    private static readonly HttpClient Http=new(new HttpClientHandler{
        UseProxy=false,UseCookies=false,AllowAutoRedirect=false
    }){BaseAddress=new Uri("http://127.0.0.1:18742/"),Timeout=TimeSpan.FromSeconds(5)};
    public async Task<PluginQueryOutcome> QueryAsync(IReadOnlyDictionary<string,string> fields,CancellationToken ct)
    {
        using var session=await Http.PostAsJsonAsync("session",new {plan="example"},ct);
        if(!session.IsSuccessStatusCode)return new(){Error="示例会话未建立"};
        var json=await session.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ticket=json.GetProperty("ticket").GetString();
        if(string.IsNullOrEmpty(ticket))return new(){Error="示例会话为空"};
        using var message=new HttpRequestMessage(HttpMethod.Get,"usage");
        message.Headers.Add("X-Demo-Session",ticket);
        using var response=await Http.SendAsync(message,ct);
        if(!response.IsSuccessStatusCode)return new(){Error="示例会话已过期"};
        var data=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        double total=data.GetProperty("limit").GetDouble();
        double used=data.GetProperty("used").GetDouble();
        if(total<=0 || used<0)return new(){Error="示例配额无效"};
        return new(){Status=0,Windows=new[]{new WindowSnapshot{Level="monthly",UsedPercent=100*used/total,
            ResetMs=data.GetProperty("resetMs").GetInt64()}}};
    }
}
