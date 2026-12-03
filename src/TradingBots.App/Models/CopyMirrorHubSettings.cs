namespace TradingBots.App.Models;

/// <summary>Config global del pool de trades copy-mirror (una sola fila Id=1).</summary>
public sealed class CopyMirrorHubSettings
{
    public int Id { get; set; } = 1;
    /// <summary>Slots concurrentes globales compartidos entre todos los leads.</summary>
    public int PoolSlots { get; set; } = 3;
    /// <summary>USDT por cada trade del pool.</summary>
    public decimal QuotePerTradeUsdt { get; set; } = 30m;
    /// <summary>Horas maximas abiertas antes de evaluar auto-cierre con profit.</summary>
    public int MaxHoldHours { get; set; } = 8;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
