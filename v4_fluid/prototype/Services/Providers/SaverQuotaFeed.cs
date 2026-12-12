using System.Text;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// Display-only bridge to the independent native saver (saver_host.c).
/// UTF-8 TSV, one complete quota window per record, integral units for locale
/// independence. No credentials, raw responses, error text or arbitrary extras.
/// </summary>
internal static class SaverQuotaFeed
{
    internal static void Publish(IEnumerable<HostProviderAccount> accounts,
        IReadOnlyDictionary<string, PluginQueryOutcome> cache)
    {
        string path = Path.Combine(HostProviderService.ProvidersDir, "saver-quotas.tsv");
        var output = new StringBuilder("CCMQ1\n");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int minutes = RefreshSchedule.Normalize(UiSettings.Current.AutoRefreshMinutes);
        foreach (var a in accounts.Where(a => a.Enabled).OrderBy(a => a.Order).ThenBy(a => a.Name))
        {
            if (!cache.TryGetValue(a.Id, out var outcome) || outcome.Status != 0) continue;
            long sampledAt = new DateTimeOffset(outcome.At).ToUnixTimeMilliseconds();
            if (now - sampledAt >= (minutes + 2) * 60000L) continue;
            string id = "host:" + a.Id;
            if (id.Any(char.IsControl) || Encoding.UTF8.GetByteCount(id) >= 256) continue;
            string name = Field(a.Name, 127);
            if (name.Length == 0) name = Field(a.PluginId, 127);
            foreach (var row in outcome.Windows.Take(8))
            {
                var level = Field(row.Level, 23);
                if (level.Length == 0) continue;
                if (level.Equals("5h", StringComparison.OrdinalIgnoreCase)) level = "rolling";
                // Native themes display 100 - used. Keep showUsed plugins consistent with the bar.
                int used = -1;
                string amount = "-";
                if (double.IsFinite(row.DisplayPercent))
                    used = (int)Math.Round((100 - row.DisplayPercent) * 100);
                else if (level.Equals("balance", StringComparison.OrdinalIgnoreCase))
                {
                    level = "balance";
                    amount = Field(row.Extra, 95);
                    if (!amount.Any(char.IsDigit) || amount.Any(c => !char.IsDigit(c)
                        && !" +-,.¥￥$€£".Contains(c))) continue;
                }
                else continue;
                output.Append(FormattableString.Invariant(
                    $"{id}\t{name}\t{sampledAt}\t{level}\t{used}\t{row.ResetMs}\t{amount}\n"));
            }
            if (output.Length > 60000) break;
        }
        if (output.Length == 6 && !File.Exists(path)) return;
        AtomicConfigFile.WriteAllText(path, output.ToString());
    }

    private static string Field(string value, int bytes)
    {
        var sb = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            bytes -= rune.Utf8SequenceLength;
            if (bytes < 0) break;
            sb.Append(rune);
        }
        return sb.ToString();
    }
}
