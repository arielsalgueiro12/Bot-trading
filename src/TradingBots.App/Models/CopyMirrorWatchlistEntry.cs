namespace TradingBots.App.Models;

/// <summary>Candidato del embudo copy-mirror (watchlist).</summary>
public sealed class CopyMirrorWatchlistEntry
{
    public string LeadPortfolioId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    /// <summary>Menor = más prioritario al promover/rotar.</summary>
    public int Priority { get; set; }
    /// <summary>Estado paper del shadow: vistos, libro abierto y PnL reconstruido.</summary>
    public string ShadowStateJson { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
