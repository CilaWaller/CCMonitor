using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// Google Antigravity card. One add creates two accounts (manifest "cards"):
/// the Gemini pool and the Claude/GPT pool; the account's `group` field picks
/// which one this instance reports.
/// </summary>
public sealed class ProviderAdapter : IQuotaAdapter
{
    public int ApiVersion => 1;
    public string Id => "antigravity";
    public bool IsConfigured(IReadOnlyDictionary<string, string> fields) => true;

    public Task<PluginQueryOutcome> QueryAsync(
        IReadOnlyDictionary<string, string> fields, CancellationToken ct) =>
        AntigravityQuota.QueryAsync(fields, ct);
}
