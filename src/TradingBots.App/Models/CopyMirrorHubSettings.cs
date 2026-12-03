namespace TradingBots.App.Models;

/// <summary>Config global del pool de trades copy-mirror (una sola fila Id=1).</summary>
public sealed class CopyMirrorHubSettings
{
    public int Id { get; set; } = 1;
    /// <summary>Compat/derivado: cantidad de slots (= SlotsJson length).</summary>
    public int PoolSlots { get; set; } = 3;
    /// <summary>Compat/derivado: quote por defecto al añadir slots.</summary>
    public decimal QuotePerTradeUsdt { get; set; } = 30m;
    /// <summary>JSON de slots individuales: [{"id":"...","quoteUsdt":30},...].</summary>
    public string SlotsJson { get; set; } = string.Empty;
    /// <summary>Horas maximas abiertas antes de evaluar auto-cierre con profit.</summary>
    public int MaxHoldHours { get; set; } = 8;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
