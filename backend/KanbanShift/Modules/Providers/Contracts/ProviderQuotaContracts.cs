namespace KanbanShift.Modules.Providers.Contracts;

/// <summary>Cached subscription quota summary for one provider (D5, D21).</summary>
public sealed record ProviderQuotaSummaryDto(ProviderKind Provider, string DisplayName, ProviderQuotaDto? Quota);

/// <summary>Reads last-reported subscription quotas from SQLite without triggering live CLI probes (D5, D21).</summary>
public interface IProviderQuotaReader
{
    Task<IReadOnlyList<ProviderQuotaSummaryDto>> ListQuotasAsync(CancellationToken ct = default);
}
