namespace TradingBots.App.Services.CopyMirror;

public sealed class CopyLeadSummary
{
    public string LeadPortfolioId { get; init; } = string.Empty;
    public string Nickname { get; init; } = string.Empty;
    public decimal Roi { get; init; }
    public decimal Pnl { get; init; }
    public decimal Aum { get; init; }
    public decimal Mdd { get; init; }
    public decimal WinRate { get; init; }
    public int CurrentCopyCount { get; init; }
    public int MaxCopyCount { get; init; }
    /// <summary>True si las ordenes recientes del lead cotizan en Spot mainnet.</summary>
    public bool SpotCompatible { get; init; }
    public int SpotSymbolCount { get; init; }
    public int FuturesOnlySymbolCount { get; init; }
    public string SpotSymbolsSample { get; init; } = string.Empty;
}

public sealed class CopyLeadBoardResult
{
    public IReadOnlyList<CopyLeadSummary> Leads { get; init; } = [];
    public int Scanned { get; init; }
    public int SpotCompatibleCount { get; init; }
    public string Note { get; init; } = string.Empty;
    public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed class CopyLeadOrder
{
    public string Symbol { get; init; } = string.Empty;
    public string Side { get; init; } = string.Empty;
    public string PositionSide { get; init; } = string.Empty;
    public decimal ExecutedQty { get; init; }
    public decimal AvgPrice { get; init; }
    public long OrderTimeMs { get; init; }
    public long OrderUpdateTimeMs { get; init; }

    /// <summary>Clave estable (sin qty/precio: si cambian, no se re-ejecuta la misma orden).</summary>
    public string Fingerprint =>
        $"{Symbol}|{Side}|{PositionSide}|{OrderTimeMs}|{OrderUpdateTimeMs}";
}

/// <summary>Wallet/venue de ejecucion del mirror.</summary>
public enum CopyMirrorVenueMode
{
    /// <summary>Solo wallet Spot. Ignora shorts.</summary>
    SpotOnly = 0,
    /// <summary>Solo wallet Futures USD-M (longs y shorts 1:1 con el lead).</summary>
    FuturesOnly = 1,
    /// <summary>
    /// Match lead: copia LONG/SHORT igual que el trader.
    /// Prefiere Futures; LONG cae a Spot solo si Futures no cotiza el par.
    /// </summary>
    Auto = 2
}

public sealed class CopyMirrorSettings
{
    public bool Enabled { get; set; }
    public bool DryRun { get; set; } = true;
    /// <summary>Si true ignora SHORT. En modo Auto/Futures se recomienda false.</summary>
    public bool LongOnly { get; set; }
    /// <summary>Venue: SpotOnly / FuturesOnly / Auto (match lead).</summary>
    public CopyMirrorVenueMode VenueMode { get; set; } = CopyMirrorVenueMode.Auto;
    /// <summary>Compat: true si VenueMode permite Futures (Auto o FuturesOnly).</summary>
    public bool AllowFutures
    {
        get => VenueMode is CopyMirrorVenueMode.Auto or CopyMirrorVenueMode.FuturesOnly;
        set
        {
            if (value && VenueMode == CopyMirrorVenueMode.SpotOnly)
            {
                VenueMode = CopyMirrorVenueMode.Auto;
            }
            else if (!value)
            {
                VenueMode = CopyMirrorVenueMode.SpotOnly;
            }
        }
    }
    /// <summary>Apalancamiento USD-M acotado 1–5 (default 1 = notional ≈ margen).</summary>
    public int FuturesLeverage { get; set; } = 1;
    public string LeadPortfolioId { get; set; } = string.Empty;
    public string LeadNickname { get; set; } = string.Empty;
    public decimal QuotePerTradeUsdt { get; set; } = 15m;
    /// <summary>
    /// Legacy por mirror. El freno real es el pool global (PoolSlots).
    /// 1 entrada por simbolo/lado: no se refuerza mientras siga abierta.
    /// </summary>
    public int MaxOpenPositions { get; set; } = 3;
    /// <summary>Minimo recomendado 3s: el order-history publico de Binance rate-limita fuerte.</summary>
    public int PollIntervalMs { get; set; } = 3500;
}

/// <summary>Un slot del pool con quote propio.</summary>
public sealed class CopyMirrorPoolSlotConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public decimal QuoteUsdt { get; set; } = 30m;
}

/// <summary>Config del pool global de trades (compartido entre leads).</summary>
public sealed class CopyMirrorHubConfig
{
    /// <summary>Lista ordenada de slots (fuente de verdad). Acquire = primer libre.</summary>
    public List<CopyMirrorPoolSlotConfig> Slots { get; set; } = [];
    /// <summary>Compat/derivado: Slots.Count.</summary>
    public int PoolSlots { get; set; } = 3;
    /// <summary>Compat/derivado: quote por defecto al añadir (primer slot o 30).</summary>
    public decimal QuotePerTradeUsdt { get; set; } = 30m;
    /// <summary>Auto-cierre solo con profit neto tras fees si supera estas horas.</summary>
    public int MaxHoldHours { get; set; } = 8;
}

public sealed class CopyMirrorPoolSlotStatus
{
    public Guid Id { get; init; }
    public decimal QuoteUsdt { get; init; }
    public bool Busy { get; init; }
}

public sealed class CopyMirrorPoolLotStatus
{
    public string LeadPortfolioId { get; init; } = string.Empty;
    public string LeadNickname { get; init; } = string.Empty;
    public string Symbol { get; init; } = string.Empty;
    public string PositionSide { get; init; } = string.Empty;
    public string Venue { get; init; } = string.Empty;
    public decimal Qty { get; init; }
    public decimal AvgEntry { get; init; }
    public decimal OpenFeesUsdt { get; init; }
    public DateTime OpenedAtUtc { get; init; }
    public Guid SlotId { get; init; }
    public decimal QuoteUsdt { get; init; }
}

public sealed class CopyMirrorEvent
{
    public DateTime Utc { get; init; } = DateTime.UtcNow;
    public string Kind { get; init; } = "info";
    public string Message { get; init; } = string.Empty;
    public string? LeadPortfolioId { get; init; }
    public string? LeadNickname { get; init; }
    public string? Symbol { get; init; }
    /// <summary>BUY / SELL / SKIP / INFO</summary>
    public string? Action { get; init; }
    /// <summary>dryrun / live / lead / none</summary>
    public string? Mode { get; init; }
    public decimal? Qty { get; init; }
    public decimal? Price { get; init; }
    public decimal? QuoteUsdt { get; init; }
    public long? LeadOrderTimeMs { get; init; }
    public int? DetectDelayMs { get; init; }
    public int? ExecDelayMs { get; init; }
    /// <summary>PnL neto USDT (tras fees). Solo en cierres cuando se pudo calcular.</summary>
    public decimal? RealizedPnlUsdt { get; init; }
    /// <summary>Fees totales USDT del round-trip (open+close) o fee de la pata abierta.</summary>
    public decimal? FeesUsdt { get; init; }
    /// <summary>true si algún fee se estimó (no vino exacto de Binance).</summary>
    public bool FeeIsEstimated { get; init; }
    /// <summary>profit / loss / breakeven</summary>
    public string? PnlResult { get; init; }

    public bool IsMovement =>
        Kind is "dryrun" or "executed" or "detected" or "skipped" or "error" or "shadow";
}

/// <summary>Agregado de cierres con PnL (desde DB / cache).</summary>
public sealed class CopyMirrorTradeStats
{
    public string? LeadPortfolioId { get; init; }
    public int ClosedCount { get; init; }
    public decimal RealizedPnlUsdt { get; init; }
    public decimal FeesUsdt { get; init; }
    public int OpenCount { get; init; }
}

/// <summary>Entrada de watchlist expuesta a UI/API.</summary>
public sealed class CopyMirrorWatchlistItem
{
    public string LeadPortfolioId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public int Priority { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>Ranking del embudo: activos con PnL real; watchlist con PnL shadow (paper del lead).</summary>
public sealed class CopyMirrorLeadRanking
{
    public string LeadPortfolioId { get; init; } = string.Empty;
    public string Nickname { get; init; } = string.Empty;
    public bool InWatchlist { get; init; }
    public bool IsActive { get; init; }
    public bool HasOpenPositions { get; init; }
    public int Priority { get; init; }
    public int ClosedCount { get; init; }
    public decimal RealizedPnlUsdt { get; init; }
    public decimal FeesUsdt { get; init; }
    /// <summary>Score = PnL neto; desempate por más cierres en el sort.</summary>
    public decimal Score { get; init; }
    /// <summary>copy = PnL real ejecutado; shadow = paper al seguir al lead sin operar.</summary>
    public string ScoreSource { get; init; } = "copy";
}

public sealed class CopyMirrorRotateResult
{
    public IReadOnlyList<string> DemotedLeadIds { get; init; } = [];
    public IReadOnlyList<string> PromotedLeadIds { get; init; } = [];
    public string Message { get; init; } = string.Empty;
}

/// <summary>Estado de un mirror individual (un lead).</summary>
public sealed class CopyMirrorSessionStatus
{
    public CopyMirrorSettings Settings { get; init; } = new();
    public bool WarmingUp { get; init; }
    public DateTime? LastPollUtc { get; init; }
    public DateTime? LastSuccessUtc { get; init; }
    public string LastError { get; init; } = string.Empty;
    public int SeenOrders { get; init; }
    public int MirroredBuys { get; init; }
    public int MirroredSells { get; init; }
    public int Skipped { get; init; }
    public int LastPollMs { get; init; }
    public int FailStreak { get; init; }
    public int RecommendedDelayMs { get; init; }
    public IReadOnlyDictionary<string, decimal> OpenSpotQty { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    /// <summary>PnL neto de cierres persistidos de este lead (no solo ventana UI).</summary>
    public decimal RealizedPnlUsdt { get; init; }
    public decimal RealizedFeesUsdt { get; init; }
    public int ClosedWithPnlCount { get; init; }
}

/// <summary>Hub multi-mirror: varios leads a la vez.</summary>
public sealed class CopyMirrorStatus
{
    public const int MaxConcurrentMirrors = 6;

    public int ActiveCount { get; init; }
    public int MaxConcurrent { get; init; } = MaxConcurrentMirrors;
    public IReadOnlyList<CopyMirrorSessionStatus> Sessions { get; init; } = [];
    public IReadOnlyList<CopyMirrorEvent> RecentEvents { get; init; } = [];
    public IReadOnlyList<CopyMirrorEvent> RecentMovements { get; init; } = [];

    /// <summary>Compat: primera sesion activa o vacia (UI antigua / API).</summary>
    public CopyMirrorSettings Settings { get; init; } = new();
    public bool WarmingUp { get; init; }
    public DateTime? LastPollUtc { get; init; }
    public DateTime? LastSuccessUtc { get; init; }
    public string LastError { get; init; } = string.Empty;
    public int SeenOrders { get; init; }
    public int MirroredBuys { get; init; }
    public int MirroredSells { get; init; }
    public int Skipped { get; init; }
    public int LastPollMs { get; init; }
    public int FailStreak { get; init; }
    public int RecommendedDelayMs { get; init; }
    public IReadOnlyDictionary<string, decimal> OpenSpotQty { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    public CopyMirrorHubConfig Hub { get; init; } = new();
    public int PoolSlotsTotal { get; init; }
    public int PoolSlotsBusy { get; init; }
    public int PoolSlotsFree { get; init; }
    public IReadOnlyList<CopyMirrorPoolSlotStatus> PoolSlots { get; init; } = [];
    public IReadOnlyList<CopyMirrorPoolLotStatus> PoolLots { get; init; } = [];
    /// <summary>PnL hub de todos los cierres persistidos (no solo movimientos recientes).</summary>
    public decimal RealizedPnlUsdt { get; init; }
    public decimal RealizedFeesUsdt { get; init; }
    public int ClosedWithPnlCount { get; init; }
}
