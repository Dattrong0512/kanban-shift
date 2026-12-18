using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

internal sealed partial class ProviderService : IProviderQuotaReader
{
    public async Task<IReadOnlyList<ProviderQuotaSummaryDto>> ListQuotasAsync(CancellationToken ct = default)
    {
        var rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        var list = new List<ProviderQuotaSummaryDto>(ProviderCatalog.All.Length);
        foreach (var kind in ProviderCatalog.All)
        {
            ProviderQuotaDto? quota = null;
            if (rows.TryGetValue(ProviderCatalog.Db(kind), out var row) && !string.IsNullOrWhiteSpace(row.Quota_Json))
            {
                try
                {
                    quota = JsonSerializer.Deserialize<ProviderQuotaDto>(row.Quota_Json, Json);
                }
                catch (JsonException)
                {
                    quota = null;
                }
            }

            list.Add(new ProviderQuotaSummaryDto(kind, ProviderCatalog.DisplayName(kind), quota));
        }

        return list;
    }
}
