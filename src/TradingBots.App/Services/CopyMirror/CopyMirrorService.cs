using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TradingBots.App.Data;
using TradingBots.App.Models;

namespace TradingBots.App.Services.CopyMirror;

public interface ICopyMirrorService
{
    CopyMirrorStatus GetStatus();
    /// <summary>Inicia o actualiza un mirror para el lead (multi-mirror, no sustituye otros).</summary>
    void UpdateSettings(CopyMirrorSettings settings);
    void UpdateHubConfig(CopyMirrorHubConfig config);
    CopyMirrorHubConfig GetHubConfig();
    void Stop();
    void Stop(string leadPortfolioId);
    int GetRecommendedDelayMs();
    Task RestorePersistedSessionsAsync(CancellationToken ct = default);
    /// <summary>Traza persistida. Con leadId lee DB (todas las ops); sin lead usa cache caliente.</summary>
    IReadOnlyList<CopyMirrorEvent> GetEvents(string? leadPortfolioId = null, int take = 300);
    /// <summary>PnL/fees/cierres agregados desde DB (sobrevive ventanas UI y redeploys).</summary>
    CopyMirrorTradeStats GetTradeStats(string? leadPortfolioId = null);
    IReadOnlyList<CopyMirrorWatchlistItem> GetWatchlist();
    void AddToWatchlist(string leadPortfolioId, string? nickname = null, string? notes = null, int? priority = null);
    void RemoveFromWatchlist(string leadPortfolioId);
    void SetWatchlistPriority(string leadPortfolioId, int priority);
    IReadOnlyList<CopyMirrorLeadRanking> GetLeadRankings();
    void PromoteFromWatchlist(string leadPortfolioId, CopyMirrorSettings template);
    void DemoteLead(string leadPortfolioId);
    /// <summary>Cierra a mercado las posiciones reales del lead, o aplana su libro shadow.</summary>
    Task ForceCloseLeadAsync(string leadPortfolioId, IServiceProvider scopedServices, CancellationToken ct = default);
    CopyMirrorRotateResult RotateWorst(int count = 1, CopyMirrorSettings? promoteTemplate = null);
    Task<IReadOnlyList<CopyLeadSummary>> GetLeaderboardAsync(
        string dataType = "PNL",
        string nickname = "",
        CancellationToken ct = default);
    Task<CopyLeadBoardResult> GetSpotCompatibleLeaderboardAsync(CancellationToken ct = default);
    Task PollOnceAsync(IServiceProvider scopedServices, CancellationToken ct = default);
    /// <summary>Sigue leads de watchlist en paper (sin ejecutar) para scorear PnL del lead.</summary>
    Task PollWatchlistShadowsAsync(CancellationToken ct = default);
    /// <summary>Cierra por timeout solo si hay profit neto tras fees.</summary>
    Task TryAutoCloseExpiredAsync(IServiceProvider scopedServices, CancellationToken ct = default);
    /// <summary>True si hay mirrors activos o candidatos shadow que pollar.</summary>
    bool HasWorkToPoll();
}

public sealed class CopyMirrorService(
    IBinanceCopyTradingLeadClient leadClient,
    IServiceScopeFactory scopeFactory,
    ILogger<CopyMirrorService> logger) : ICopyMirrorService
{
    private readonly object _gate = new();
    private readonly object _eventGate = new();
    private readonly Dictionary<string, MirrorSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<CopyMirrorEvent> _hubEvents = new();
    private readonly List<CopyMirrorEvent> _eventCache = [];
    private const int EventCacheMax = 20000;
    private const int DbEventsMaxTake = 10000;
    private readonly ConcurrentDictionary<string, LeadTradeAccum> _pnlByLead = new(StringComparer.Ordinal);
    private LeadTradeAccum _pnlHub = new();
    private readonly ConcurrentDictionary<string, LeadTradeAccum> _shadowPnlByLead = new(StringComparer.Ordinal);
    private readonly object _pnlGate = new();
    private readonly ConcurrentDictionary<string, (DateTime LoadedUtc, List<CopyMirrorEvent> Events)> _leadDbCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ShadowSession> _shadows = new(StringComparer.Ordinal);
    private int _shadowRoundRobin;
    private const int ShadowPollBatchSize = 2;
    private const int ShadowHistoryVersion = 2;

    private sealed class LeadTradeAccum
    {
        public int ClosedWithPnl;
        public decimal RealizedPnlUsdt;
        public decimal FeesUsdt;
    }

    /// <summary>Seguimiento paper de un lead en watchlist (sin slots ni órdenes reales).</summary>
    private sealed class ShadowSession
    {
        public string LeadPortfolioId { get; init; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public ConcurrentDictionary<string, byte> Seen { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ShadowLot> OpenLong { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ShadowLot> OpenShort { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool WarmingUp { get; set; } = true;
        public bool HistoryReady { get; set; }
        public int HistoryVersion { get; set; }
        public int HistoryNextPage { get; set; } = 1;
        public bool HistoryFetchComplete { get; set; }
        public List<CopyLeadOrder> HistoryBuffer { get; } = [];
        public int ClosedCount { get; set; }
        public decimal RealizedPnlUsdt { get; set; }
        public decimal FeesUsdt { get; set; }
        public DateTime? LastPollUtc { get; set; }
        public string LastError { get; set; } = string.Empty;
        public int FailStreak;
    }

    private sealed class ShadowLot
    {
        public decimal Qty { get; set; }
        public decimal AvgEntry { get; set; }
        public decimal OpenFeesUsdt { get; set; }
        public decimal QuoteUsdt { get; set; }
        public DateTime OpenedAtUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed class ShadowStateDto
    {
        public bool HistoryReady { get; set; }
        public int HistoryVersion { get; set; }
        public List<string> Seen { get; set; } = [];
        public Dictionary<string, ShadowLotDto> OpenLong { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ShadowLotDto> OpenShort { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int ClosedCount { get; set; }
        public decimal RealizedPnlUsdt { get; set; }
        public decimal FeesUsdt { get; set; }
    }

    private sealed class ShadowLotDto
    {
        public decimal Qty { get; set; }
        public decimal AvgEntry { get; set; }
        public decimal OpenFeesUsdt { get; set; }
        public decimal QuoteUsdt { get; set; }
        public DateTime OpenedAtUtc { get; set; }
    }
    private CopyLeadBoardResult? _spotBoardCache;
    private DateTime _spotBoardCacheUtc = DateTime.MinValue;
    private static readonly TimeSpan SpotBoardCacheTtl = TimeSpan.FromMinutes(12);
    private int _restored;
    private CopyMirrorHubConfig _hubConfig = NormalizeHub(new CopyMirrorHubConfig());
    private readonly HashSet<Guid> _busySlots = [];
    private const decimal AutoCloseMinNetUsdt = 0.01m;
    private const decimal FuturesTakerFeeRate = 0.0004m;
    private const decimal SpotTakerFeeRate = 0.001m;
    private static readonly TimeSpan AutoCloseOmitLogEvery = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, DateTime> _autoCloseOmitLogUtc = new(StringComparer.Ordinal);

    private sealed class MirrorSession
    {
        public CopyMirrorSettings Settings { get; set; } = new();
        public ConcurrentDictionary<string, byte> Seen { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, decimal> OpenQty { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, decimal> OpenFutLong { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, decimal> OpenFutShort { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, LotBasis> SpotBasis { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, LotBasis> FutLongBasis { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, LotBasis> FutShortBasis { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Simbolos Futures bloqueados (p.ej. TradFi sin acuerdo) — no reintentar OPEN ni contar SKIP de cierre.</summary>
        public ConcurrentDictionary<string, string> BlockedFuturesSymbols { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool WarmingUp { get; set; }
        public DateTime? LastPollUtc { get; set; }
        public DateTime? LastSuccessUtc { get; set; }
        public string LastError { get; set; } = string.Empty;
        public int LastPollMs { get; set; }
        public int MirroredBuys;
        public int MirroredSells;
        public int Skipped;
        public int FailStreak;
    }

    public CopyMirrorStatus GetStatus()
    {
        lock (_gate)
        {
            var sessions = _sessions.Values
                .Where(s => s.Settings.Enabled)
                .Select(ToSessionStatus)
                .OrderBy(s => s.Settings.LeadNickname)
                .ThenBy(s => s.Settings.LeadPortfolioId)
                .ToList();

            var primary = sessions.FirstOrDefault();
            var allOpen = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in _sessions.Values.Where(x => x.Settings.Enabled))
            {
                foreach (var kv in ToSessionStatus(s).OpenSpotQty)
                {
                    allOpen[kv.Key] = allOpen.TryGetValue(kv.Key, out var cur) ? cur + kv.Value : kv.Value;
                }
            }

            var lots = SnapshotPoolLotsUnlocked();
            var slotStates = SnapshotPoolSlotStatesUnlocked();
            var busy = slotStates.Count(s => s.Busy);
            var total = slotStates.Count;
            return new CopyMirrorStatus
            {
                ActiveCount = sessions.Count,
                MaxConcurrent = CopyMirrorStatus.MaxConcurrentMirrors,
                Sessions = sessions,
                RecentEvents = SnapshotEvents(null, 120),
                RecentMovements = SnapshotEvents(null, 80)
                    .Where(e => e.IsMovement && e.Action is "BUY" or "SELL")
                    .ToList(),
                Settings = primary?.Settings ?? new CopyMirrorSettings
                {
                    QuotePerTradeUsdt = _hubConfig.QuotePerTradeUsdt,
                    MaxOpenPositions = _hubConfig.PoolSlots
                },
                WarmingUp = primary?.WarmingUp ?? false,
                LastPollUtc = MaxNullable(sessions.Select(s => s.LastPollUtc)),
                LastSuccessUtc = MaxNullable(sessions.Select(s => s.LastSuccessUtc)),
                LastError = sessions.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.LastError))?.LastError ?? string.Empty,
                SeenOrders = sessions.Sum(s => s.SeenOrders),
                MirroredBuys = sessions.Sum(s => s.MirroredBuys),
                MirroredSells = sessions.Sum(s => s.MirroredSells),
                Skipped = sessions.Sum(s => s.Skipped),
                LastPollMs = sessions.LastOrDefault()?.LastPollMs ?? 0,
                FailStreak = sessions.Select(s => s.FailStreak).DefaultIfEmpty(0).Max(),
                RecommendedDelayMs = ComputeRecommendedDelayMsUnlocked(),
                OpenSpotQty = allOpen,
                Hub = CloneHubUnlocked(),
                PoolSlotsTotal = total,
                PoolSlotsBusy = busy,
                PoolSlotsFree = Math.Max(0, total - busy),
                PoolSlots = slotStates,
                PoolLots = lots,
                RealizedPnlUsdt = _pnlHub.RealizedPnlUsdt,
                RealizedFeesUsdt = _pnlHub.FeesUsdt,
                ClosedWithPnlCount = _pnlHub.ClosedWithPnl
            };
        }
    }

    public CopyMirrorHubConfig GetHubConfig()
    {
        lock (_gate)
        {
            return CloneHubUnlocked();
        }
    }

    public void UpdateHubConfig(CopyMirrorHubConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string summary;
        lock (_gate)
        {
            var normalized = NormalizeHub(config);
            foreach (var busyId in _busySlots)
            {
                if (normalized.Slots.All(s => s.Id != busyId))
                {
                    throw new InvalidOperationException(
                        "No se puede eliminar un slot ocupado. Cierra el trade o libera el slot antes.");
                }
            }

            // Slots busy mantienen su quote hasta el cierre.
            foreach (var slot in normalized.Slots)
            {
                if (!_busySlots.Contains(slot.Id))
                {
                    continue;
                }

                var prev = _hubConfig.Slots.FirstOrDefault(s => s.Id == slot.Id);
                if (prev is not null)
                {
                    slot.QuoteUsdt = prev.QuoteUsdt;
                }
            }

            _hubConfig = normalized;
            foreach (var session in _sessions.Values)
            {
                session.Settings.QuotePerTradeUsdt = _hubConfig.QuotePerTradeUsdt;
                session.Settings.MaxOpenPositions = _hubConfig.PoolSlots;
            }

            summary =
                $"Pool actualizado: {string.Join("+", _hubConfig.Slots.Select(s => $"{s.QuoteUsdt:0}"))} USDT " +
                $"({_hubConfig.Slots.Count} slots), maxHold={_hubConfig.MaxHoldHours}h.";
        }

        _ = PersistHubConfigAsync();
        PushHubEventStandalone("info", summary);
    }

    public int GetRecommendedDelayMs()
    {
        lock (_gate)
        {
            return ComputeRecommendedDelayMsUnlocked();
        }
    }

    public IReadOnlyList<CopyMirrorEvent> GetEvents(string? leadPortfolioId = null, int take = 300)
    {
        take = Math.Clamp(take, 1, DbEventsMaxTake);
        if (!string.IsNullOrWhiteSpace(leadPortfolioId))
        {
            return GetLeadEventsFromDbCached(leadPortfolioId.Trim(), take);
        }

        return SnapshotEvents(null, Math.Min(take, EventCacheMax));
    }

    public CopyMirrorTradeStats GetTradeStats(string? leadPortfolioId = null)
    {
        if (!string.IsNullOrWhiteSpace(leadPortfolioId))
        {
            var id = leadPortfolioId.Trim();
            if (_pnlByLead.TryGetValue(id, out var acc))
            {
                return new CopyMirrorTradeStats
                {
                    LeadPortfolioId = id,
                    ClosedCount = acc.ClosedWithPnl,
                    RealizedPnlUsdt = acc.RealizedPnlUsdt,
                    FeesUsdt = acc.FeesUsdt
                };
            }

            // Lead sin cache (detenido): leer agregado de DB.
            return LoadTradeStatsFromDb(id);
        }

        return new CopyMirrorTradeStats
        {
            ClosedCount = _pnlHub.ClosedWithPnl,
            RealizedPnlUsdt = _pnlHub.RealizedPnlUsdt,
            FeesUsdt = _pnlHub.FeesUsdt
        };
    }

    public IReadOnlyList<CopyMirrorWatchlistItem> GetWatchlist()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return db.CopyMirrorWatchlist
                .AsNoTracking()
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.CreatedAtUtc)
                .Select(x => new CopyMirrorWatchlistItem
                {
                    LeadPortfolioId = x.LeadPortfolioId,
                    Nickname = x.Nickname,
                    Notes = x.Notes,
                    Priority = x.Priority,
                    CreatedAtUtc = x.CreatedAtUtc,
                    UpdatedAtUtc = x.UpdatedAtUtc
                })
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror GetWatchlist failed");
            return [];
        }
    }

    public void AddToWatchlist(string leadPortfolioId, string? nickname = null, string? notes = null, int? priority = null)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = db.CopyMirrorWatchlist.FirstOrDefault(x => x.LeadPortfolioId == id);
        var now = DateTime.UtcNow;
        if (row is null)
        {
            var maxPri = db.CopyMirrorWatchlist.Select(x => (int?)x.Priority).Max() ?? 0;
            row = new CopyMirrorWatchlistEntry
            {
                LeadPortfolioId = id,
                Nickname = Trunc(nickname ?? string.Empty, 120),
                Notes = Trunc(notes ?? string.Empty, 500),
                Priority = priority ?? (maxPri + 10),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.CopyMirrorWatchlist.Add(row);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(nickname))
            {
                row.Nickname = Trunc(nickname, 120);
            }

            if (notes is not null)
            {
                row.Notes = Trunc(notes, 500);
            }

            if (priority is not null)
            {
                row.Priority = priority.Value;
            }

            row.UpdatedAtUtc = now;
        }

        db.SaveChanges();
        EnsureShadowTracker(id, row.Nickname);
        PushHubEventStandalone("info",
            $"Watchlist + {ShortLead(id)} ({row.Nickname}). Shadow ON: midiendo ops del lead en paper.");
    }

    public void RemoveFromWatchlist(string leadPortfolioId)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = db.CopyMirrorWatchlist.FirstOrDefault(x => x.LeadPortfolioId == id);
        if (row is null)
        {
            return;
        }

        db.CopyMirrorWatchlist.Remove(row);
        db.SaveChanges();
        DropShadowTracker(id);
        PushHubEventStandalone("info", $"Watchlist - {ShortLead(id)}. Shadow OFF.");
    }

    public void SetWatchlistPriority(string leadPortfolioId, int priority)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = db.CopyMirrorWatchlist.FirstOrDefault(x => x.LeadPortfolioId == id)
                  ?? throw new InvalidOperationException("Lead no esta en watchlist.");
        row.Priority = priority;
        row.UpdatedAtUtc = DateTime.UtcNow;
        db.SaveChanges();
    }

    public IReadOnlyList<CopyMirrorLeadRanking> GetLeadRankings()
    {
        var watch = GetWatchlist();
        Dictionary<string, MirrorSession> sessions;
        lock (_gate)
        {
            sessions = _sessions
                .Where(kv => kv.Value.Settings.Enabled)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in watch)
        {
            ids.Add(w.LeadPortfolioId);
        }

        foreach (var id in sessions.Keys)
        {
            ids.Add(id);
        }

        foreach (var id in _pnlByLead.Keys)
        {
            ids.Add(id);
        }

        var watchById = watch.ToDictionary(x => x.LeadPortfolioId, StringComparer.Ordinal);
        Dictionary<string, ShadowSession> shadows;
        lock (_gate)
        {
            shadows = _shadows.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            foreach (var id in _shadows.Keys)
            {
                ids.Add(id);
            }

            foreach (var id in _shadowPnlByLead.Keys)
            {
                ids.Add(id);
            }
        }

        var list = new List<CopyMirrorLeadRanking>();
        foreach (var id in ids)
        {
            watchById.TryGetValue(id, out var w);
            sessions.TryGetValue(id, out var session);
            shadows.TryGetValue(id, out var shadow);
            var isActive = session is not null;
            // Activos: PnL real de copy. Watchlist: PnL shadow (ops del lead en paper).
            var stats = isActive ? GetTradeStats(id) : GetShadowTradeStats(id);
            var nick = !string.IsNullOrWhiteSpace(w?.Nickname)
                ? w!.Nickname
                : !string.IsNullOrWhiteSpace(session?.Settings.LeadNickname)
                    ? session!.Settings.LeadNickname
                    : shadow?.Nickname ?? string.Empty;
            var hasOpen = isActive
                ? CountOpenPositions(session!) > 0
                : shadow is not null && CountShadowOpen(shadow) > 0;
            list.Add(new CopyMirrorLeadRanking
            {
                LeadPortfolioId = id,
                Nickname = nick,
                InWatchlist = w is not null,
                IsActive = isActive,
                HasOpenPositions = hasOpen,
                Priority = w?.Priority ?? 9999,
                ClosedCount = stats.ClosedCount,
                RealizedPnlUsdt = stats.RealizedPnlUsdt,
                FeesUsdt = stats.FeesUsdt,
                Score = stats.RealizedPnlUsdt,
                ScoreSource = isActive ? "copy" : "shadow"
            });
        }

        return list
            .OrderByDescending(x => x.IsActive)
            .ThenByDescending(x => x.Score)
            .ThenByDescending(x => x.ClosedCount)
            .ThenBy(x => x.Priority)
            .ToList();
    }

    public void PromoteFromWatchlist(string leadPortfolioId, CopyMirrorSettings template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var id = NormalizeLeadId(leadPortfolioId);
        var watch = GetWatchlist().FirstOrDefault(x => x.LeadPortfolioId == id)
                    ?? throw new InvalidOperationException("Lead no esta en watchlist. Añadelo antes de promover.");

        lock (_gate)
        {
            if (_sessions.TryGetValue(id, out var existing) && existing.Settings.Enabled)
            {
                throw new InvalidOperationException("Ese lead ya esta activo.");
            }
        }

        DropShadowTracker(id);
        UpdateSettings(new CopyMirrorSettings
        {
            Enabled = true,
            DryRun = template.DryRun,
            LongOnly = template.LongOnly,
            VenueMode = template.VenueMode,
            FuturesLeverage = template.FuturesLeverage,
            LeadPortfolioId = id,
            LeadNickname = string.IsNullOrWhiteSpace(template.LeadNickname) ? watch.Nickname : template.LeadNickname,
            QuotePerTradeUsdt = template.QuotePerTradeUsdt,
            MaxOpenPositions = template.MaxOpenPositions,
            PollIntervalMs = template.PollIntervalMs
        });
    }

    public void DemoteLead(string leadPortfolioId)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var session) || !session.Settings.Enabled)
            {
                throw new InvalidOperationException("Ese lead no esta activo.");
            }

            if (CountOpenPositions(session) > 0)
            {
                throw new InvalidOperationException(
                    "No se puede demotear: el lead tiene posiciones abiertas. Cierra o espera flat.");
            }
        }

        Stop(id);
        var watch = GetWatchlist().FirstOrDefault(x => x.LeadPortfolioId == id);
        if (watch is not null)
        {
            EnsureShadowTracker(id, watch.Nickname);
        }
    }

    public async Task ForceCloseLeadAsync(
        string leadPortfolioId,
        IServiceProvider scopedServices,
        CancellationToken ct = default)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        MirrorSession? session = null;
        ShadowSession? shadow = null;
        List<(string Symbol, string Side, string Venue, decimal Qty, LotBasis Basis)> liveLots = [];
        lock (_gate)
        {
            if (_sessions.TryGetValue(id, out var live) && live.Settings.Enabled)
            {
                session = live;
                foreach (var kv in live.OpenFutLong)
                {
                    if (kv.Value > 0m && live.FutLongBasis.TryGetValue(kv.Key, out var b))
                    {
                        liveLots.Add((kv.Key, "LONG", "Futures", kv.Value, b));
                    }
                }

                foreach (var kv in live.OpenFutShort)
                {
                    if (kv.Value > 0m && live.FutShortBasis.TryGetValue(kv.Key, out var b))
                    {
                        liveLots.Add((kv.Key, "SHORT", "Futures", kv.Value, b));
                    }
                }

                foreach (var kv in live.OpenQty)
                {
                    if (kv.Value > 0m && live.SpotBasis.TryGetValue(kv.Key, out var b))
                    {
                        liveLots.Add((kv.Key, "LONG", "Spot", kv.Value, b));
                    }
                }
            }
            else
            {
                _shadows.TryGetValue(id, out shadow);
            }
        }

        if (session is not null)
        {
            if (liveLots.Count == 0)
            {
                PushHubEvent(session, "info", $"[{DisplayName(session)}] FORCE-CLOSE: no habia posiciones reales abiertas.");
                return;
            }

            var spotExec = scopedServices.GetRequiredService<IBinanceTradeExecutionService>();
            var futExec = scopedServices.GetRequiredService<IBinanceFuturesExecutionService>();
            foreach (var lot in liveLots)
            {
                ct.ThrowIfCancellationRequested();
                await ForceCloseLiveLotAsync(session, lot.Symbol, lot.Side, lot.Venue, lot.Qty, lot.Basis, spotExec, futExec, ct);
            }

            return;
        }

        if (shadow is null)
        {
            throw new InvalidOperationException("Ese lead no esta activo ni en shadow.");
        }

        await ForceCloseShadowAsync(shadow, scopedServices, ct);
    }

    private async Task ForceCloseLiveLotAsync(
        MirrorSession session,
        string symbol,
        string positionSide,
        string venue,
        decimal qty,
        LotBasis basis,
        IBinanceTradeExecutionService spotExec,
        IBinanceFuturesExecutionService futExec,
        CancellationToken ct)
    {
        var isShort = positionSide == "SHORT";
        if (venue == "Spot")
        {
            var fill = await spotExec.MarketSellAsync(symbol, qty, botId: null, ct);
            if (fill is null || fill.ExecutedQuantity <= 0m)
            {
                throw new InvalidOperationException(
                    $"FORCE-CLOSE Spot {symbol} falló: {spotExec.GetLastExecutionError()}");
            }

            var (pnl, fees, result, feeEst) =
                ResolveClosePnl(isShort: false, fill.ExecutedQuantity, fill.AveragePrice, basis, fill);
            BookClear(session.OpenQty, session.SpotBasis, symbol);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredSells);
            PushHubEvent(session, "executed",
                FormatCloseMessage(session, "FORCE-CLOSE Spot", symbol, fill, pnl, fees, result, feeEst),
                symbol, "SELL", "live", fill.ExecutedQuantity, fill.AveragePrice, null,
                realizedPnlUsdt: pnl, feesUsdt: fees > 0m ? fees : null,
                feeIsEstimated: feeEst, pnlResult: result);
            return;
        }

        var futFill = await futExec.MarketPositionAsync(
            symbol,
            positionSide,
            open: false,
            quoteUsdtOrCloseQty: qty,
            quoteIsNotional: false,
            leverage: session.Settings.FuturesLeverage,
            ct);
        if (futFill is null || futFill.ExecutedQuantity <= 0m)
        {
            throw new InvalidOperationException(
                $"FORCE-CLOSE Futures {positionSide} {symbol} falló: {futExec.GetLastExecutionError()}");
        }

        var book = isShort ? session.OpenFutShort : session.OpenFutLong;
        var basisBook = isShort ? session.FutShortBasis : session.FutLongBasis;
        var (futPnl, futFees, futResult, futFeeEst) =
            ResolveClosePnl(isShort, futFill.ExecutedQuantity, futFill.AveragePrice, basis, futFill);
        BookClear(book, basisBook, symbol);
        PersistOpenPositions(session);
        Interlocked.Increment(ref session.MirroredSells);
        PushHubEvent(session, "executed",
            FormatCloseMessage(session, $"FORCE-CLOSE Futures {positionSide}", symbol, futFill, futPnl, futFees, futResult, futFeeEst),
            symbol, "SELL", "live", futFill.ExecutedQuantity, futFill.AveragePrice, null,
            realizedPnlUsdt: futPnl, feesUsdt: futFees > 0m ? futFees : null,
            feeIsEstimated: futFeeEst, pnlResult: futResult);
    }

    private async Task ForceCloseShadowAsync(
        ShadowSession shadow,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        var futExec = scopedServices.GetRequiredService<IBinanceFuturesExecutionService>();
        var lots = new List<(string Symbol, string Side, ShadowLot Lot)>();
        lock (_gate)
        {
            foreach (var kv in shadow.OpenLong)
            {
                if (kv.Value.Qty > 0m)
                {
                    lots.Add((kv.Key, "LONG", kv.Value));
                }
            }

            foreach (var kv in shadow.OpenShort)
            {
                if (kv.Value.Qty > 0m)
                {
                    lots.Add((kv.Key, "SHORT", kv.Value));
                }
            }
        }

        if (lots.Count == 0)
        {
            PushShadowEvent(shadow, "info", $"[{ShadowDisplay(shadow)}] FORCE-CLOSE shadow: no habia posiciones paper.");
            return;
        }

        foreach (var lot in lots)
        {
            ct.ThrowIfCancellationRequested();
            var mark = await futExec.GetMarkPriceAsync(lot.Symbol, ct);
            var exit = mark > 0m ? mark : lot.Lot.AvgEntry;
            var closeNotional = lot.Lot.Qty * exit;
            var closeFee = decimal.Round(closeNotional * FuturesTakerFeeRate, 8, MidpointRounding.AwayFromZero);
            var fees = decimal.Round(lot.Lot.OpenFeesUsdt + closeFee, 8, MidpointRounding.AwayFromZero);
            var isShort = lot.Side == "SHORT";
            var gross = isShort ? (lot.Lot.AvgEntry - exit) * lot.Lot.Qty : (exit - lot.Lot.AvgEntry) * lot.Lot.Qty;
            var pnl = decimal.Round(gross - fees, 4, MidpointRounding.AwayFromZero);
            var result = pnl > 0.005m ? "profit" : pnl < -0.005m ? "loss" : "breakeven";
            var book = isShort ? shadow.OpenShort : shadow.OpenLong;
            book.TryRemove(lot.Symbol, out _);
            shadow.ClosedCount++;
            shadow.RealizedPnlUsdt += pnl;
            shadow.FeesUsdt += fees;
            PushShadowEvent(
                shadow,
                "shadow",
                $"[{ShadowDisplay(shadow)}] FORCE-CLOSE shadow {lot.Side} {lot.Symbol} " +
                $"qty={Fmt(lot.Lot.Qty)} @ {Fmt(exit)} → {result} {pnl:+0.##;-0.##;0} USDT",
                lot.Symbol, "SELL", lot.Lot.Qty, exit, lot.Lot.QuoteUsdt,
                realizedPnlUsdt: pnl, feesUsdt: fees, feeIsEstimated: true, pnlResult: result);
        }

        PublishShadowLedger(shadow);
        await PersistShadowStateAsync(shadow, ct);
    }

    public CopyMirrorRotateResult RotateWorst(int count = 1, CopyMirrorSettings? promoteTemplate = null)
    {
        count = Math.Clamp(count, 1, 3);
        var demoted = new List<string>();
        var promoted = new List<string>();

        var rankings = GetLeadRankings();
        var flatWorst = rankings
            .Where(x => x.IsActive && !x.HasOpenPositions && (x.ClosedCount >= 1 || x.RealizedPnlUsdt < 0m))
            .OrderBy(x => x.Score)
            .ThenBy(x => x.ClosedCount)
            .Take(count)
            .ToList();

        if (flatWorst.Count == 0)
        {
            return new CopyMirrorRotateResult
            {
                Message = "Nada que rotar: no hay activos flat con muestra/PnL malo."
            };
        }

        var template = promoteTemplate ?? new CopyMirrorSettings
        {
            DryRun = false,
            LongOnly = false,
            VenueMode = CopyMirrorVenueMode.Auto,
            FuturesLeverage = 1,
            PollIntervalMs = 3500
        };

        // Preferir candidatos con mejor shadow PnL (ops del lead en paper).
        var candidates = rankings
            .Where(r => r.InWatchlist && !r.IsActive)
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.ClosedCount)
            .ThenBy(r => r.Priority)
            .ToList();

        var candIdx = 0;
        foreach (var worst in flatWorst)
        {
            try
            {
                DemoteLead(worst.LeadPortfolioId);
                demoted.Add(worst.LeadPortfolioId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Rotate demote failed {Lead}", worst.LeadPortfolioId);
                continue;
            }

            while (candIdx < candidates.Count)
            {
                var next = candidates[candIdx++];
                try
                {
                    PromoteFromWatchlist(next.LeadPortfolioId, new CopyMirrorSettings
                    {
                        DryRun = template.DryRun,
                        LongOnly = template.LongOnly,
                        VenueMode = template.VenueMode,
                        FuturesLeverage = template.FuturesLeverage,
                        LeadPortfolioId = next.LeadPortfolioId,
                        LeadNickname = next.Nickname,
                        PollIntervalMs = template.PollIntervalMs
                    });
                    promoted.Add(next.LeadPortfolioId);
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Rotate promote failed {Lead}", next.LeadPortfolioId);
                }
            }
        }

        var msg =
            demoted.Count == 0
                ? "Rotacion sin cambios."
                : $"Rotados {demoted.Count}: demote [{string.Join(",", demoted.Select(ShortLead))}] " +
                  $"promote [{string.Join(",", promoted.Select(ShortLead))}].";
        PushHubEventStandalone("info", msg);
        return new CopyMirrorRotateResult
        {
            DemotedLeadIds = demoted,
            PromotedLeadIds = promoted,
            Message = msg
        };
    }

    private async Task SeedWatchlistFromActiveAsync(
        AppDbContext db,
        List<CopyMirrorPersistedSession> activeRows,
        CancellationToken ct)
    {
        try
        {
            if (await db.CopyMirrorWatchlist.AnyAsync(ct))
            {
                return;
            }

            if (activeRows.Count == 0)
            {
                return;
            }

            var pri = 10;
            var now = DateTime.UtcNow;
            foreach (var row in activeRows)
            {
                db.CopyMirrorWatchlist.Add(new CopyMirrorWatchlistEntry
                {
                    LeadPortfolioId = row.LeadPortfolioId,
                    Nickname = Trunc(row.LeadNickname, 120),
                    Notes = "seed activo",
                    Priority = pri,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                pri += 10;
            }

            await db.SaveChangesAsync(ct);
            logger.LogInformation("CopyMirror watchlist seeded with {Count} active lead(s).", activeRows.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror seed watchlist failed");
        }
    }

    private static string NormalizeLeadId(string leadPortfolioId)
    {
        var id = new string((leadPortfolioId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("LeadPortfolioId numerico requerido.");
        }

        return id;
    }

    private static string ShortLead(string id) =>
        id.Length <= 10 ? id : id[..6] + "…" + id[^4..];

    private IReadOnlyList<CopyMirrorEvent> SnapshotEvents(string? leadPortfolioId, int take)
    {
        take = Math.Clamp(take, 1, EventCacheMax);
        lock (_eventGate)
        {
            IEnumerable<CopyMirrorEvent> q = _eventCache;
            if (!string.IsNullOrWhiteSpace(leadPortfolioId))
            {
                var id = leadPortfolioId.Trim();
                q = q.Where(e => string.Equals(e.LeadPortfolioId, id, StringComparison.Ordinal));
            }

            return q.Take(take).ToList();
        }
    }

    private IReadOnlyList<CopyMirrorEvent> GetLeadEventsFromDbCached(string leadPortfolioId, int take)
    {
        if (_leadDbCache.TryGetValue(leadPortfolioId, out var hit) &&
            (DateTime.UtcNow - hit.LoadedUtc).TotalSeconds < 3 &&
            hit.Events.Count > 0)
        {
            return hit.Events.Take(take).ToList();
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x => x.LeadPortfolioId == leadPortfolioId)
                .OrderByDescending(x => x.Utc)
                .ThenByDescending(x => x.Id)
                .Take(Math.Clamp(take, 1, DbEventsMaxTake))
                .ToList();
            var mapped = rows.Select(MapPersistedEvent).ToList();
            _leadDbCache[leadPortfolioId] = (DateTime.UtcNow, mapped);
            return mapped;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror GetEvents DB fail lead={Lead}; fallback cache", leadPortfolioId);
            return SnapshotEvents(leadPortfolioId, Math.Min(take, EventCacheMax));
        }
    }

    private CopyMirrorTradeStats LoadTradeStatsFromDb(string leadPortfolioId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var closes = db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x =>
                    x.LeadPortfolioId == leadPortfolioId &&
                    x.Action == "SELL" &&
                    x.Kind == "executed" &&
                    x.RealizedPnlUsdt != null)
                .Select(x => new { x.RealizedPnlUsdt, x.FeesUsdt })
                .ToList();
            return new CopyMirrorTradeStats
            {
                LeadPortfolioId = leadPortfolioId,
                ClosedCount = closes.Count,
                RealizedPnlUsdt = closes.Sum(x => x.RealizedPnlUsdt ?? 0m),
                FeesUsdt = closes.Sum(x => x.FeesUsdt ?? 0m)
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror GetTradeStats DB fail lead={Lead}", leadPortfolioId);
            return new CopyMirrorTradeStats { LeadPortfolioId = leadPortfolioId };
        }
    }

    private static CopyMirrorEvent MapPersistedEvent(CopyMirrorPersistedEvent r) =>
        new()
        {
            Utc = r.Utc,
            Kind = r.Kind,
            Message = r.Message,
            LeadPortfolioId = r.LeadPortfolioId,
            LeadNickname = r.LeadNickname,
            Symbol = r.Symbol,
            Action = r.Action,
            Mode = r.Mode,
            Qty = r.Qty,
            Price = r.Price,
            QuoteUsdt = r.QuoteUsdt,
            LeadOrderTimeMs = r.LeadOrderTimeMs,
            DetectDelayMs = r.DetectDelayMs,
            ExecDelayMs = r.ExecDelayMs,
            RealizedPnlUsdt = r.RealizedPnlUsdt,
            FeesUsdt = r.FeesUsdt,
            FeeIsEstimated = r.FeeIsEstimated,
            PnlResult = r.PnlResult
        };

    public void UpdateSettings(CopyMirrorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = Normalize(settings);
        if (string.IsNullOrWhiteSpace(normalized.LeadPortfolioId) || !normalized.LeadPortfolioId.All(char.IsDigit))
        {
            throw new ArgumentException("LeadPortfolioId numerico requerido.");
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(normalized.LeadPortfolioId, out var session))
            {
                var active = _sessions.Values.Count(s => s.Settings.Enabled);
                if (normalized.Enabled && active >= CopyMirrorStatus.MaxConcurrentMirrors)
                {
                    throw new InvalidOperationException(
                        $"Maximo {CopyMirrorStatus.MaxConcurrentMirrors} mirrors activos. Deten uno antes de añadir otro.");
                }

                session = new MirrorSession();
                _sessions[normalized.LeadPortfolioId] = session;
            }

            var wasEnabled = session.Settings.Enabled;
            var leadSame = string.Equals(session.Settings.LeadPortfolioId, normalized.LeadPortfolioId, StringComparison.Ordinal);
            // El pool hub manda el tamaño de trade y el tope de slots.
            normalized.QuotePerTradeUsdt = _hubConfig.QuotePerTradeUsdt;
            normalized.MaxOpenPositions = _hubConfig.PoolSlots;
            session.Settings = normalized;

            if (normalized.Enabled && (!wasEnabled || !leadSame || session.Seen.IsEmpty))
            {
                session.Seen.Clear();
                // No borrar OpenFut*: hace falta para cerrar tras reinicio; se re-sincroniza en warm-up.
                session.WarmingUp = true;
                session.FailStreak = 0;
                session.LastError = string.Empty;
            }

            if (!normalized.Enabled)
            {
                session.WarmingUp = false;
            }

            PushHubEvent(session, "info",
                normalized.Enabled
                    ? $"Mirror {(normalized.DryRun ? "DRY-RUN" : "LIVE")} ON → {DisplayName(session)} " +
                      $"({normalized.LeadPortfolioId}), {Fmt(normalized.QuotePerTradeUsdt)} USDT/trade, " +
                      $"maxOpen={normalized.MaxOpenPositions}, Venue={normalized.VenueMode}" +
                      (normalized.AllowFutures ? $" x{normalized.FuturesLeverage}" : "") +
                      $", LongOnly={normalized.LongOnly}."
                    : $"Mirror OFF → {DisplayName(session)}.");
        }

        _ = PersistSessionAsync(normalized);
    }

    public void Stop()
    {
        List<CopyMirrorSettings> toPersist;
        lock (_gate)
        {
            toPersist = [];
            foreach (var session in _sessions.Values)
            {
                if (!session.Settings.Enabled)
                {
                    continue;
                }

                session.Settings.Enabled = false;
                session.WarmingUp = false;
                toPersist.Add(CloneSettings(session.Settings));
                PushHubEvent(session, "info", $"Mirror detenido → {DisplayName(session)}.");
            }
        }

        foreach (var s in toPersist)
        {
            _ = PersistSessionAsync(s);
        }
    }

    public void Stop(string leadPortfolioId)
    {
        if (string.IsNullOrWhiteSpace(leadPortfolioId))
        {
            Stop();
            return;
        }

        CopyMirrorSettings? snapshot = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(leadPortfolioId.Trim(), out var session))
            {
                return;
            }

            session.Settings.Enabled = false;
            session.WarmingUp = false;
            snapshot = CloneSettings(session.Settings);
            PushHubEvent(session, "info", $"Mirror detenido → {DisplayName(session)}.");
        }

        if (snapshot is not null)
        {
            _ = PersistSessionAsync(snapshot);
        }
    }

    public async Task RestorePersistedSessionsAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _restored, 1) == 1)
        {
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await LoadHubConfigAsync(db, ct);
            var rows = await db.CopyMirrorSessions
                .AsNoTracking()
                .Where(x => x.Enabled)
                .OrderBy(x => x.UpdatedAtUtc)
                .Take(CopyMirrorStatus.MaxConcurrentMirrors)
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                UpdateSettings(new CopyMirrorSettings
                {
                    Enabled = true,
                    DryRun = row.DryRun,
                    LongOnly = row.LongOnly,
                    VenueMode = ResolvePersistedVenue(row),
                    FuturesLeverage = row.FuturesLeverage,
                    LeadPortfolioId = row.LeadPortfolioId,
                    LeadNickname = row.LeadNickname,
                    QuotePerTradeUsdt = row.QuotePerTradeUsdt,
                    MaxOpenPositions = row.MaxOpenPositions,
                    PollIntervalMs = row.PollIntervalMs
                });

                lock (_gate)
                {
                    if (_sessions.TryGetValue(row.LeadPortfolioId, out var session))
                    {
                        ApplyOpenPositionsJson(session, row.OpenPositionsJson);
                        session.MirroredBuys = Math.Max(0, row.MirroredBuys);
                        session.MirroredSells = Math.Max(0, row.MirroredSells);
                    }
                }
            }

            lock (_gate)
            {
                RebuildBusySlotsUnlocked();
            }

            await LoadPersistedEventsAsync(ct);
            await SeedWatchlistFromActiveAsync(db, rows, ct);
            SyncShadowTrackersFromWatchlist();
            LoadShadowStatesFromDb();

            if (rows.Count > 0)
            {
                logger.LogInformation("CopyMirror restored {Count} persisted session(s) after restart.", rows.Count);
                PushHubEventStandalone(
                    "info",
                    $"Restaurados {rows.Count} mirror(s) persistidos tras reinicio/deploy. " +
                    $"Pool {_busySlots.Count}/{_hubConfig.PoolSlots} slots ocupados.");
            }
            else
            {
                logger.LogInformation("CopyMirror restore: no active sessions; event trail loaded if present.");
            }

            int shadowCount;
            lock (_gate)
            {
                shadowCount = _shadows.Count;
            }

            if (shadowCount > 0)
            {
                PushHubEventStandalone("info",
                    $"Shadow watchlist: {shadowCount} lead(s) en paper (solo historial Futures, sin ejecutar).");
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _restored, 0);
            logger.LogWarning(ex, "CopyMirror restore from DB failed");
        }
    }

    private async Task PersistSessionAsync(CopyMirrorSettings settings)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = settings.LeadPortfolioId.Trim();
            var row = await db.CopyMirrorSessions.FirstOrDefaultAsync(x => x.LeadPortfolioId == id);
            if (row is null)
            {
                row = new CopyMirrorPersistedSession { LeadPortfolioId = id };
                db.CopyMirrorSessions.Add(row);
            }

            row.LeadNickname = settings.LeadNickname ?? string.Empty;
            row.Enabled = settings.Enabled;
            row.DryRun = settings.DryRun;
            row.LongOnly = settings.LongOnly;
            row.AllowFutures = settings.AllowFutures;
            row.VenueMode = (int)settings.VenueMode;
            row.FuturesLeverage = settings.FuturesLeverage;
            row.QuotePerTradeUsdt = settings.QuotePerTradeUsdt;
            row.MaxOpenPositions = settings.MaxOpenPositions;
            row.PollIntervalMs = settings.PollIntervalMs;
            lock (_gate)
            {
                if (_sessions.TryGetValue(id, out var session))
                {
                    row.OpenPositionsJson = SerializeOpenPositions(session);
                    row.MirroredBuys = session.MirroredBuys;
                    row.MirroredSells = session.MirroredSells;
                }
            }

            row.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror persist failed for {Lead}", settings.LeadPortfolioId);
        }
    }

    private void PersistOpenPositions(MirrorSession session) =>
        _ = PersistSessionAsync(CloneSettings(session.Settings));

    private static string SerializeOpenPositions(MirrorSession session)
    {
        var dto = new OpenPositionsDto
        {
            Spot = ToLotMap(session.OpenQty, session.SpotBasis),
            FutL = ToLotMap(session.OpenFutLong, session.FutLongBasis),
            FutS = ToLotMap(session.OpenFutShort, session.FutShortBasis)
        };
        return JsonSerializer.Serialize(dto);
    }

    private static Dictionary<string, OpenLotDto> ToLotMap(
        ConcurrentDictionary<string, decimal> qty,
        ConcurrentDictionary<string, LotBasis> basis)
    {
        var map = new Dictionary<string, OpenLotDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in qty)
        {
            if (kv.Value <= 0m)
            {
                continue;
            }

            basis.TryGetValue(kv.Key, out var b);
            map[kv.Key] = new OpenLotDto
            {
                Q = kv.Value,
                E = b?.AvgEntry ?? 0m,
                F = b?.OpenFeesUsdt ?? 0m,
                S = b?.SlotId is { } sid && sid != Guid.Empty ? sid.ToString("N") : null,
                X = b?.ExtraSlotIds.Count > 0
                    ? b.ExtraSlotIds.Where(id => id != Guid.Empty).Select(id => id.ToString("N")).ToList()
                    : null,
                T = b?.OpenedAtUtc is { } at ? new DateTimeOffset(at).ToUnixTimeMilliseconds() : null
            };
        }

        return map;
    }

    private static void ApplyOpenPositionsJson(MirrorSession session, string? json)
    {
        session.OpenQty.Clear();
        session.OpenFutLong.Clear();
        session.OpenFutShort.Clear();
        session.SpotBasis.Clear();
        session.FutLongBasis.Clear();
        session.FutShortBasis.Clear();
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            ApplyLotBook(doc.RootElement, "Spot", session.OpenQty, session.SpotBasis);
            ApplyLotBook(doc.RootElement, "spot", session.OpenQty, session.SpotBasis);
            ApplyLotBook(doc.RootElement, "FutL", session.OpenFutLong, session.FutLongBasis);
            ApplyLotBook(doc.RootElement, "futL", session.OpenFutLong, session.FutLongBasis);
            ApplyLotBook(doc.RootElement, "FutS", session.OpenFutShort, session.FutShortBasis);
            ApplyLotBook(doc.RootElement, "futS", session.OpenFutShort, session.FutShortBasis);
        }
        catch
        {
            // ignore corrupt payload
        }
    }

    private static void ApplyLotBook(
        JsonElement root,
        string prop,
        ConcurrentDictionary<string, decimal> qty,
        ConcurrentDictionary<string, LotBasis> basis)
    {
        if (!root.TryGetProperty(prop, out var node) || node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var item in node.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.Number &&
                item.Value.TryGetDecimal(out var plainQty) &&
                plainQty > 0m)
            {
                qty[item.Name] = plainQty;
                basis[item.Name] = new LotBasis
                {
                    AvgEntry = 0m,
                    OpenFeesUsdt = 0m,
                    SlotId = Guid.NewGuid(),
                    OpenedAtUtc = DateTime.UtcNow
                };
                continue;
            }

            if (item.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var q = ReadLotDecimal(item.Value, "Q", "q");
            if (q <= 0m)
            {
                continue;
            }

            qty[item.Name] = q;
            var e = ReadLotDecimal(item.Value, "E", "e");
            var f = ReadLotDecimal(item.Value, "F", "f");
            var slot = ReadLotGuid(item.Value, "S", "s");
            var openedMs = ReadLotLong(item.Value, "T", "t");
            var openedAt = openedMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(openedMs).UtcDateTime
                : DateTime.UtcNow;
            if (slot == Guid.Empty)
            {
                slot = Guid.NewGuid();
            }

            basis[item.Name] = new LotBasis
            {
                AvgEntry = e,
                OpenFeesUsdt = f,
                SlotId = slot,
                ExtraSlotIds = ReadLotGuidList(item.Value, "X", "x"),
                OpenedAtUtc = openedAt
            };
        }
    }

    private static List<Guid> ReadLotGuidList(JsonElement obj, string a, string b)
    {
        var ids = new List<Guid>();
        foreach (var key in new[] { a, b })
        {
            if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(item.GetString(), out var g) &&
                    g != Guid.Empty &&
                    !ids.Contains(g))
                {
                    ids.Add(g);
                }
            }

            break;
        }

        return ids;
    }

    private static Guid ReadLotGuid(JsonElement obj, string a, string b)
    {
        foreach (var key in new[] { a, b })
        {
            if (obj.TryGetProperty(key, out var v) &&
                v.ValueKind == JsonValueKind.String &&
                Guid.TryParse(v.GetString(), out var g))
            {
                return g;
            }
        }

        return Guid.Empty;
    }

    private static long ReadLotLong(JsonElement obj, string a, string b)
    {
        foreach (var key in new[] { a, b })
        {
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            {
                return n;
            }
        }

        return 0;
    }

    private static decimal ReadLotDecimal(JsonElement obj, string a, string b)
    {
        if (obj.TryGetProperty(a, out var va) && va.ValueKind == JsonValueKind.Number && va.TryGetDecimal(out var da))
        {
            return da;
        }

        if (obj.TryGetProperty(b, out var vb) && vb.ValueKind == JsonValueKind.Number && vb.TryGetDecimal(out var db))
        {
            return db;
        }

        return 0m;
    }

    private static void BookOpen(
        ConcurrentDictionary<string, decimal> book,
        ConcurrentDictionary<string, LotBasis> basis,
        string symbol,
        decimal fillQty,
        decimal fillPrice,
        decimal openFeeUsdt,
        Guid slotId,
        DateTime openedAtUtc)
    {
        if (fillQty <= 0m)
        {
            return;
        }

        // Cada OPEN/refuerzo ocupa su propio slot; el libro suma qty y media de entrada.
        if (book.TryGetValue(symbol, out var prevQty) && prevQty > 0m &&
            basis.TryGetValue(symbol, out var prev))
        {
            var newQty = prevQty + fillQty;
            var avg = newQty > 0m
                ? ((prev.AvgEntry * prevQty) + (fillPrice * fillQty)) / newQty
                : fillPrice;
            if (slotId != Guid.Empty &&
                slotId != prev.SlotId &&
                !prev.ExtraSlotIds.Contains(slotId))
            {
                prev.ExtraSlotIds.Add(slotId);
            }

            book[symbol] = newQty;
            basis[symbol] = new LotBasis
            {
                AvgEntry = avg,
                OpenFeesUsdt = prev.OpenFeesUsdt + Math.Max(0m, openFeeUsdt),
                SlotId = prev.SlotId != Guid.Empty ? prev.SlotId : slotId,
                ExtraSlotIds = prev.ExtraSlotIds,
                OpenedAtUtc = prev.OpenedAtUtc == default ? openedAtUtc : prev.OpenedAtUtc
            };
            return;
        }

        book[symbol] = fillQty;
        basis[symbol] = new LotBasis
        {
            AvgEntry = fillPrice,
            OpenFeesUsdt = Math.Max(0m, openFeeUsdt),
            SlotId = slotId,
            OpenedAtUtc = openedAtUtc
        };
    }

    private Guid? BookClear(
        ConcurrentDictionary<string, decimal> book,
        ConcurrentDictionary<string, LotBasis> basis,
        string symbol)
    {
        book.TryRemove(symbol, out _);
        if (!basis.TryRemove(symbol, out var b))
        {
            return null;
        }

        Guid? first = null;
        foreach (var id in EnumerateLotSlots(b))
        {
            ReleaseSlot(id);
            first ??= id;
        }

        return first;
    }

    private static IEnumerable<Guid> EnumerateLotSlots(LotBasis basis)
    {
        if (basis.SlotId != Guid.Empty)
        {
            yield return basis.SlotId;
        }

        foreach (var id in basis.ExtraSlotIds)
        {
            if (id != Guid.Empty && id != basis.SlotId)
            {
                yield return id;
            }
        }
    }

    private static (decimal? pnl, decimal fees, string? result, bool feeEstimated) ResolveClosePnl(
        bool isShort,
        decimal qty,
        decimal exitPrice,
        LotBasis? basis,
        TradeFillResult fill)
    {
        var openFees = basis?.OpenFeesUsdt ?? 0m;
        var closeFees = Math.Max(0m, fill.CommissionUsdt);
        var fees = decimal.Round(openFees + closeFees, 8, MidpointRounding.AwayFromZero);
        var feeEstimated = fill.FeeIsEstimated || (basis is null && openFees <= 0m);

        decimal? pnl;
        if (fill.RealizedPnlUsdt is not null)
        {
            // realizedPnl de Binance Futures no incluye comisión; restamos open+close fees.
            pnl = decimal.Round(fill.RealizedPnlUsdt.Value - fees, 4, MidpointRounding.AwayFromZero);
        }
        else if (basis is { AvgEntry: > 0m } && exitPrice > 0m && qty > 0m)
        {
            var gross = isShort
                ? (basis.AvgEntry - exitPrice) * qty
                : (exitPrice - basis.AvgEntry) * qty;
            pnl = decimal.Round(gross - fees, 4, MidpointRounding.AwayFromZero);
        }
        else
        {
            return (null, fees > 0m ? fees : closeFees, null, feeEstimated);
        }

        var result = pnl > 0.005m ? "profit" : pnl < -0.005m ? "loss" : "breakeven";
        return (pnl, fees, result, feeEstimated);
    }

    private sealed class LotBasis
    {
        public decimal AvgEntry { get; init; }
        public decimal OpenFeesUsdt { get; init; }
        public Guid SlotId { get; set; }
        public List<Guid> ExtraSlotIds { get; set; } = [];
        public DateTime OpenedAtUtc { get; init; } = DateTime.UtcNow;
    }

    private sealed class OpenLotDto
    {
        public decimal Q { get; set; }
        public decimal E { get; set; }
        public decimal F { get; set; }
        public string? S { get; set; }
        public List<string>? X { get; set; }
        public long? T { get; set; }
    }

    private sealed class OpenPositionsDto
    {
        public Dictionary<string, OpenLotDto>? Spot { get; set; }
        public Dictionary<string, OpenLotDto>? FutL { get; set; }
        public Dictionary<string, OpenLotDto>? FutS { get; set; }
    }

    public Task<IReadOnlyList<CopyLeadSummary>> GetLeaderboardAsync(
        string dataType = "PNL",
        string nickname = "",
        CancellationToken ct = default) =>
        leadClient.GetLeaderboardAsync(
            dataType: string.IsNullOrWhiteSpace(dataType) ? "PNL" : dataType.Trim().ToUpperInvariant(),
            nickname: nickname ?? "",
            ct: ct);

    public async Task<CopyLeadBoardResult> GetSpotCompatibleLeaderboardAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_spotBoardCache is not null && DateTime.UtcNow - _spotBoardCacheUtc < SpotBoardCacheTtl)
            {
                return _spotBoardCache;
            }
        }

        var scanned = new List<CopyLeadSummary>();
        for (var page = 1; page <= 3; page++)
        {
            var pageLeads = await leadClient.GetLeaderboardAsync(pageNumber: page, pageSize: 20, ct: ct);
            if (pageLeads.Count == 0)
            {
                break;
            }

            scanned.AddRange(pageLeads);
            if (scanned.Count >= 50)
            {
                break;
            }
        }

        var compatible = new List<CopyLeadSummary>();
        foreach (var lead in scanned)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await Task.Delay(350, ct);
                var (orders, _) = await leadClient.GetOrderHistoryAsync(lead.LeadPortfolioId, pageSize: 20, ct);
                if (orders.Count == 0)
                {
                    continue;
                }

                var symbols = orders
                    .Select(o => o.Symbol)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var spot = 0;
                var futOnly = 0;
                var spotNames = new List<string>();
                foreach (var sym in symbols)
                {
                    if (await leadClient.IsSpotSymbolAsync(sym, ct))
                    {
                        spot++;
                        if (spotNames.Count < 5)
                        {
                            spotNames.Add(sym);
                        }
                    }
                    else
                    {
                        futOnly++;
                    }
                }

                if (spot <= 0 || futOnly > 0)
                {
                    continue;
                }

                compatible.Add(new CopyLeadSummary
                {
                    LeadPortfolioId = lead.LeadPortfolioId,
                    Nickname = lead.Nickname,
                    Roi = lead.Roi,
                    Pnl = lead.Pnl,
                    Aum = lead.Aum,
                    Mdd = lead.Mdd,
                    WinRate = lead.WinRate,
                    CurrentCopyCount = lead.CurrentCopyCount,
                    MaxCopyCount = lead.MaxCopyCount,
                    SpotCompatible = true,
                    SpotSymbolCount = spot,
                    FuturesOnlySymbolCount = futOnly,
                    SpotSymbolsSample = string.Join(", ", spotNames)
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Spot filter skip for lead {Lead}", lead.LeadPortfolioId);
            }
        }

        var result = new CopyLeadBoardResult
        {
            Leads = compatible,
            Scanned = scanned.Count,
            SpotCompatibleCount = compatible.Count,
            Note = compatible.Count == 0
                ? "Ningun lead del ranking Copy publico paso el filtro Spot estricto (muchos operan solo Futures)."
                : $"Mostrando {compatible.Count} leads Spot-compatible de {scanned.Count} revisados (ordenes recientes 100% Spot).",
            GeneratedAtUtc = DateTime.UtcNow
        };

        lock (_gate)
        {
            _spotBoardCache = result;
            _spotBoardCacheUtc = DateTime.UtcNow;
        }

        return result;
    }

    public async Task PollOnceAsync(IServiceProvider scopedServices, CancellationToken ct = default)
    {
        List<MirrorSession> active;
        lock (_gate)
        {
            active = _sessions.Values.Where(s => s.Settings.Enabled && !string.IsNullOrWhiteSpace(s.Settings.LeadPortfolioId)).ToList();
        }

        if (active.Count == 0)
        {
            return;
        }

        foreach (var session in active)
        {
            ct.ThrowIfCancellationRequested();
            await PollSessionAsync(session, scopedServices, ct);
            // Pacing entre leads para no tumbar order-history.
            if (active.Count > 1)
            {
                await Task.Delay(400, ct);
            }
        }
    }

    private async Task PollSessionAsync(MirrorSession session, IServiceProvider scopedServices, CancellationToken ct)
    {
        CopyMirrorSettings settings;
        lock (_gate)
        {
            settings = CloneSettings(session.Settings);
        }

        try
        {
            var (orders, pollMs) = await leadClient.GetOrderHistoryAsync(settings.LeadPortfolioId, ct: ct);
            lock (_gate)
            {
                session.LastPollUtc = DateTime.UtcNow;
                session.LastSuccessUtc = DateTime.UtcNow;
                session.LastPollMs = pollMs;
                session.LastError = string.Empty;
                session.FailStreak = 0;
            }

            var chronological = orders.OrderBy(o => o.OrderTimeMs).ToList();
            bool warmingUp;
            lock (_gate)
            {
                warmingUp = session.WarmingUp;
            }

            if (warmingUp)
            {
                foreach (var order in chronological)
                {
                    session.Seen.TryAdd(order.Fingerprint, 0);
                }

                lock (_gate)
                {
                    session.WarmingUp = false;
                }

                var futExec = scopedServices.GetRequiredService<IBinanceFuturesExecutionService>();
                var synced = await SyncFuturesBooksFromExchangeAsync(session, futExec, ct);
                PushHubEvent(session, "info",
                    $"Warm-up OK [{DisplayName(session)}]: {session.Seen.Count} ordenes historicas marcadas" +
                    (synced > 0 ? $", {synced} posicion(es) Futures sincronizadas desde exchange." : "."));
                return;
            }

            foreach (var order in chronological)
            {
                if (!session.Seen.TryAdd(order.Fingerprint, 0))
                {
                    continue;
                }

                await HandleNewOrderAsync(session, order, settings, scopedServices, ct);
            }
        }
        catch (Exception ex)
        {
            int streak;
            lock (_gate)
            {
                session.LastPollUtc = DateTime.UtcNow;
                session.LastError = ex.Message;
                session.FailStreak++;
                streak = session.FailStreak;
            }

            var busy = IsBinanceBusy(ex.Message);
            logger.LogWarning(ex, "Copy mirror poll failed lead={Lead} streak={Streak} busy={Busy}",
                settings.LeadPortfolioId, streak, busy);
            if (!busy && (streak <= 2 || streak % 10 == 0))
            {
                PushHubEvent(session, "error", $"Poll fail [{DisplayName(session)}]: {ex.Message}");
            }
            else if (busy && (streak == 1 || streak % 5 == 0))
            {
                PushHubEvent(session, "error",
                    $"Binance busy/rate-limit [{DisplayName(session)}] intento {streak}. Reintento mas lento.");
            }
        }
    }

    private async Task HandleNewOrderAsync(
        MirrorSession session,
        CopyLeadOrder order,
        CopyMirrorSettings settings,
        IServiceProvider scopedServices,
        CancellationToken ct)
    {
        var detectUtc = DateTime.UtcNow;
        var detectDelayMs = order.OrderTimeMs > 0
            ? (int)Math.Max(0, (detectUtc - DateTimeOffset.FromUnixTimeMilliseconds(order.OrderTimeMs).UtcDateTime).TotalMilliseconds)
            : (int?)null;

        // Acción semántica (abrir/cerrar), no el side crudo de Binance:
        // BUY+SHORT = cerrar short → VENTA; SELL+SHORT = abrir short → COMPRA.
        if (!TryMapLeadIntent(order, settings, out var intent, out var skipReason))
        {
            var rawAction = string.Equals(order.Side, "BUY", StringComparison.OrdinalIgnoreCase) ? "BUY"
                : string.Equals(order.Side, "SELL", StringComparison.OrdinalIgnoreCase) ? "SELL"
                : order.Side;
            PushHubEvent(session, "detected",
                $"[{DisplayName(session)}] LEAD {order.Side} {order.PositionSide} {order.Symbol} " +
                $"qty={Fmt(order.ExecutedQty)} @ {Fmt(order.AvgPrice)} (sin mapear)",
                order.Symbol, rawAction, "lead", order.ExecutedQty, order.AvgPrice, null,
                order.OrderTimeMs, detectDelayMs);
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] {order.Symbol} omitido ({skipReason}).",
                order.Symbol, rawAction, "lead", order.ExecutedQty, order.AvgPrice, null,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var leadAction = intent.IsOpen ? "BUY" : "SELL";
        var leadVerb = intent.IsOpen ? "OPEN" : "CLOSE";
        PushHubEvent(session, "detected",
            $"[{DisplayName(session)}] LEAD {leadVerb} {intent.PositionSide} {order.Symbol} " +
            $"qty={Fmt(order.ExecutedQty)} @ {Fmt(order.AvgPrice)}",
            order.Symbol, leadAction, "lead", order.ExecutedQty, order.AvgPrice, null,
            order.OrderTimeMs, detectDelayMs);

        // Ordenes muy viejas (no estaban en warm-up / fingerprint cambió): no abrir ni cerrar.
        const int maxMirrorLagMs = 15 * 60 * 1000;
        if (detectDelayMs is > maxMirrorLagMs)
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] IGNORADA orden antigua {order.Symbol} " +
                $"(lag {(detectDelayMs.Value / 1000):0}s > 15min).",
                order.Symbol, leadAction, "lead", order.ExecutedQty, order.AvgPrice, null,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var spotExec = scopedServices.GetRequiredService<IBinanceTradeExecutionService>();
        var futExec = scopedServices.GetRequiredService<IBinanceFuturesExecutionService>();
        var venue = await ResolveVenueAsync(session, order.Symbol, intent, settings, spotExec, futExec, ct);
        if (venue is null)
        {
            // Tipico en Demo: par TradFi/nuevo que no existe en demo-fapi (p.ej. SNDK).
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] {order.Symbol} omitido: no cotiza en esta wallet Futures " +
                $"(Venue={settings.VenueMode}).",
                order.Symbol, intent.IsOpen ? "BUY" : "SELL", settings.DryRun ? "dryrun" : "live",
                order.ExecutedQty, order.AvgPrice, null, order.OrderTimeMs, detectDelayMs);
            return;
        }

        var venueTag = venue == MirrorVenue.Spot ? "Spot" : "Futures";
        var actionLabel = intent.IsOpen ? "BUY" : "SELL";

        Guid? reservedSlot = null;
        decimal reservedQuote = 0m;
        if (intent.IsOpen)
        {
            if (!TryReserveOpenSlot(
                    session, order.Symbol, intent.PositionSide, venue.Value,
                    out var slotId, out reservedQuote, out var openSkip))
            {
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] OPEN {order.Symbol} omitido: {openSkip}",
                    order.Symbol, actionLabel, settings.DryRun ? "dryrun" : "live",
                    null, order.AvgPrice, DefaultHubQuote(), order.OrderTimeMs, detectDelayMs);
                return;
            }

            reservedSlot = slotId;
        }

        var quote = intent.IsOpen ? reservedQuote : DefaultHubQuote();
        if (settings.DryRun)
        {
            if (intent.IsOpen && reservedSlot is { } drySlot)
            {
                // Dry-run no ocupa presupuesto real: liberar slot.
                ReleaseSlot(drySlot);
                Interlocked.Increment(ref session.MirroredBuys);
            }
            else if (!intent.IsOpen)
            {
                Interlocked.Increment(ref session.MirroredSells);
            }

            PushHubEvent(session, "dryrun",
                $"[{DisplayName(session)}] {(intent.IsOpen ? "ABRIR" : "CERRAR")} {intent.PositionSide} ({venueTag} dry-run) " +
                $"{order.Symbol} ~{Fmt(quote)} USDT",
                order.Symbol, actionLabel, "dryrun", null, order.AvgPrice,
                intent.IsOpen ? quote : null,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var execStart = DateTime.UtcNow;
        try
        {
            if (venue == MirrorVenue.Spot)
            {
                await ExecuteSpotAsync(session, order, settings, intent, spotExec, detectDelayMs, execStart, reservedSlot, ct);
                return;
            }

            await ExecuteFuturesAsync(session, order, settings, intent, futExec, detectDelayMs, execStart, reservedSlot, ct);
        }
        catch
        {
            if (reservedSlot is { } failedSlot)
            {
                ReleaseSlot(failedSlot);
            }

            throw;
        }
    }

    private static int CountOpenPositions(MirrorSession session)
    {
        var n = 0;
        foreach (var kv in session.OpenQty)
        {
            if (kv.Value > 0m)
            {
                n++;
            }
        }

        foreach (var kv in session.OpenFutLong)
        {
            if (kv.Value > 0m)
            {
                n++;
            }
        }

        foreach (var kv in session.OpenFutShort)
        {
            if (kv.Value > 0m)
            {
                n++;
            }
        }

        return n;
    }

    private bool TryReserveOpenSlot(
        MirrorSession session,
        string symbol,
        string positionSide,
        MirrorVenue venue,
        out Guid slotId,
        out decimal quoteUsdt,
        out string skipReason)
    {
        slotId = Guid.Empty;
        quoteUsdt = 0m;
        skipReason = string.Empty;

        lock (_gate)
        {
            var free = _hubConfig.Slots.FirstOrDefault(s => !_busySlots.Contains(s.Id));
            if (free is null)
            {
                var total = Math.Max(1, _hubConfig.Slots.Count);
                skipReason =
                    $"pool sin slots libres ({_busySlots.Count}/{total}). Esperando un cierre.";
                return false;
            }

            slotId = free.Id;
            quoteUsdt = free.QuoteUsdt;
            _busySlots.Add(slotId);
            return true;
        }
    }

    private void ReleaseSlot(Guid slotId)
    {
        if (slotId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _busySlots.Remove(slotId);
        }
    }

    private decimal DefaultHubQuote()
    {
        lock (_gate)
        {
            return SlotQuoteUnlocked(Guid.Empty);
        }
    }

    private decimal ResolveOpenQuote(Guid? reservedSlot)
    {
        lock (_gate)
        {
            return reservedSlot is { } id && id != Guid.Empty
                ? SlotQuoteUnlocked(id)
                : SlotQuoteUnlocked(Guid.Empty);
        }
    }

    private decimal SlotQuoteUnlocked(Guid slotId)
    {
        if (slotId != Guid.Empty)
        {
            var match = _hubConfig.Slots.FirstOrDefault(s => s.Id == slotId);
            if (match is not null)
            {
                return match.QuoteUsdt;
            }
        }

        return _hubConfig.Slots.FirstOrDefault()?.QuoteUsdt
               ?? decimal.Round(Math.Clamp(_hubConfig.QuotePerTradeUsdt, 20m, 5000m), 0, MidpointRounding.AwayFromZero);
    }

    private static bool HasOpenLot(
        MirrorSession session,
        string symbol,
        string positionSide,
        MirrorVenue venue)
    {
        if (venue == MirrorVenue.Spot)
        {
            return session.OpenQty.TryGetValue(symbol, out var spotQty) && spotQty > 0m;
        }

        if (positionSide == "SHORT")
        {
            return session.OpenFutShort.TryGetValue(symbol, out var shortQty) && shortQty > 0m;
        }

        return session.OpenFutLong.TryGetValue(symbol, out var longQty) && longQty > 0m;
    }

    private enum MirrorVenue
    {
        Spot,
        Futures
    }

    /// <summary>PositionSide LONG/SHORT; IsOpen true=abrir, false=cerrar.</summary>
    private readonly record struct MirrorIntent(string PositionSide, bool IsOpen);

    private static bool TryMapLeadIntent(
        CopyLeadOrder order,
        CopyMirrorSettings settings,
        out MirrorIntent intent,
        out string skipReason)
    {
        intent = default;
        skipReason = string.Empty;
        var pos = (order.PositionSide ?? string.Empty).Trim().ToUpperInvariant();
        var side = (order.Side ?? string.Empty).Trim().ToUpperInvariant();
        if (side is not ("BUY" or "SELL"))
        {
            skipReason = $"lado no mapeable ({order.Side}/{order.PositionSide})";
            return false;
        }

        // Hedge Binance: BUY+LONG open, SELL+LONG close, SELL+SHORT open, BUY+SHORT close.
        // BOTH / vacio: one-way → BUY open long, SELL close long.
        if (pos is "SHORT")
        {
            if (settings.LongOnly || settings.VenueMode == CopyMirrorVenueMode.SpotOnly)
            {
                skipReason = "SHORT";
                return false;
            }

            // SELL SHORT = abrir short; BUY SHORT = cerrar short
            intent = new MirrorIntent("SHORT", IsOpen: side == "SELL");
            return true;
        }

        if (pos is "LONG" or "BOTH" or "")
        {
            intent = new MirrorIntent("LONG", IsOpen: side == "BUY");
            return true;
        }

        skipReason = $"lado no mapeable ({order.Side}/{order.PositionSide})";
        return false;
    }

    private static async Task<MirrorVenue?> ResolveVenueAsync(
        MirrorSession session,
        string symbol,
        MirrorIntent intent,
        CopyMirrorSettings settings,
        IBinanceTradeExecutionService spotExec,
        IBinanceFuturesExecutionService futExec,
        CancellationToken ct)
    {
        var mode = settings.VenueMode;

        // Cierre: usar el venue donde ya hay posicion mirror.
        if (!intent.IsOpen)
        {
            if (intent.PositionSide == "LONG")
            {
                if (session.OpenFutLong.TryGetValue(symbol, out var fl) && fl > 0m)
                {
                    return MirrorVenue.Futures;
                }

                if (session.OpenQty.TryGetValue(symbol, out var sq) && sq > 0m)
                {
                    return MirrorVenue.Spot;
                }
            }
            else if (intent.PositionSide == "SHORT" &&
                     session.OpenFutShort.TryGetValue(symbol, out var fs) && fs > 0m)
            {
                return MirrorVenue.Futures;
            }
        }

        if (mode == CopyMirrorVenueMode.SpotOnly)
        {
            if (intent.PositionSide == "SHORT")
            {
                return null;
            }

            return await spotExec.IsSpotSymbolTradableAsync(symbol, ct) ? MirrorVenue.Spot : null;
        }

        if (mode == CopyMirrorVenueMode.FuturesOnly)
        {
            return await futExec.IsFuturesSymbolTradableAsync(symbol, ct) ? MirrorVenue.Futures : null;
        }

        // Auto / match lead: Futures primero (LONG y SHORT); Spot solo fallback LONG.
        if (await futExec.IsFuturesSymbolTradableAsync(symbol, ct))
        {
            return MirrorVenue.Futures;
        }

        if (intent.PositionSide == "LONG" && await spotExec.IsSpotSymbolTradableAsync(symbol, ct))
        {
            return MirrorVenue.Spot;
        }

        return null;
    }

    private async Task ExecuteSpotAsync(
        MirrorSession session,
        CopyLeadOrder order,
        CopyMirrorSettings settings,
        MirrorIntent intent,
        IBinanceTradeExecutionService execution,
        int? detectDelayMs,
        DateTime execStart,
        Guid? reservedSlot,
        CancellationToken ct)
    {
        var quote = ResolveOpenQuote(reservedSlot);
        if (intent.IsOpen)
        {
            var fill = await execution.MarketBuyAsync(order.Symbol, quote, botId: null, ct);
            var execDelay = (int)(DateTime.UtcNow - execStart).TotalMilliseconds;
            if (fill is null)
            {
                if (reservedSlot is { } slot)
                {
                    ReleaseSlot(slot);
                }

                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] COMPRA Spot no ejecutada {order.Symbol}: {execution.GetLastExecutionError()}",
                    order.Symbol, "BUY", "live", null, null, quote,
                    order.OrderTimeMs, detectDelayMs, execDelay);
                return;
            }

            var slotId = reservedSlot ?? Guid.NewGuid();
            BookOpen(session.OpenQty, session.SpotBasis, order.Symbol, fill.ExecutedQuantity, fill.AveragePrice, fill.CommissionUsdt, slotId, DateTime.UtcNow);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredBuys);
            var openFeeNote = fill.CommissionUsdt > 0m
                ? $" fee={Fmt(fill.CommissionUsdt)}{(fill.FeeIsEstimated ? "~" : "")}"
                : string.Empty;
            PushHubEvent(session, "executed",
                $"[{DisplayName(session)}] COMPRA Spot {order.Symbol} qty={Fmt(fill.ExecutedQuantity)} @ {Fmt(fill.AveragePrice)}{openFeeNote}",
                order.Symbol, "BUY", "live", fill.ExecutedQuantity, fill.AveragePrice, quote,
                order.OrderTimeMs, detectDelayMs, execDelay,
                realizedPnlUsdt: null, feesUsdt: fill.CommissionUsdt > 0m ? fill.CommissionUsdt : null,
                feeIsEstimated: fill.FeeIsEstimated);
            return;
        }

        if (!session.OpenQty.TryGetValue(order.Symbol, out var qty) || qty <= 0m)
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] Venta Spot omitida {order.Symbol}: sin posicion de este mirror.",
                order.Symbol, "SELL", "live", null, null, null, order.OrderTimeMs, detectDelayMs);
            return;
        }

        session.SpotBasis.TryGetValue(order.Symbol, out var spotBasis);
        var sellFill = await execution.MarketSellAsync(order.Symbol, qty, botId: null, ct);
        var sellExecDelay = (int)(DateTime.UtcNow - execStart).TotalMilliseconds;
        if (sellFill is null)
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] VENTA Spot no ejecutada {order.Symbol}: {execution.GetLastExecutionError()}",
                order.Symbol, "SELL", "live", qty, null, null, order.OrderTimeMs, detectDelayMs, sellExecDelay);
            return;
        }

        var (spotPnl, spotFees, spotResult, spotFeeEst) =
            ResolveClosePnl(isShort: false, sellFill.ExecutedQuantity, sellFill.AveragePrice, spotBasis, sellFill);
        BookClear(session.OpenQty, session.SpotBasis, order.Symbol);
        PersistOpenPositions(session);
        Interlocked.Increment(ref session.MirroredSells);
        PushHubEvent(session, "executed",
            FormatCloseMessage(session, "VENTA Spot", order.Symbol, sellFill, spotPnl, spotFees, spotResult, spotFeeEst),
            order.Symbol, "SELL", "live", sellFill.ExecutedQuantity, sellFill.AveragePrice, null,
            order.OrderTimeMs, detectDelayMs, sellExecDelay,
            realizedPnlUsdt: spotPnl, feesUsdt: spotFees > 0m ? spotFees : null,
            feeIsEstimated: spotFeeEst, pnlResult: spotResult);
    }

    private async Task ExecuteFuturesAsync(
        MirrorSession session,
        CopyLeadOrder order,
        CopyMirrorSettings settings,
        MirrorIntent intent,
        IBinanceFuturesExecutionService execution,
        int? detectDelayMs,
        DateTime execStart,
        Guid? reservedSlot,
        CancellationToken ct)
    {
        var book = intent.PositionSide == "SHORT" ? session.OpenFutShort : session.OpenFutLong;
        var basisBook = intent.PositionSide == "SHORT" ? session.FutShortBasis : session.FutLongBasis;
        var quote = ResolveOpenQuote(reservedSlot);
        decimal closeQty = 0m;
        LotBasis? closeBasis = null;
        if (!intent.IsOpen)
        {
            // Solo cierra lo que ESTE mirror abrio (no robar posiciones de otros mirrors).
            book.TryGetValue(order.Symbol, out closeQty);
            basisBook.TryGetValue(order.Symbol, out closeBasis);
            if (closeQty <= 0m)
            {
                var blocked = session.BlockedFuturesSymbols.TryGetValue(order.Symbol, out var why);
                PushHubEvent(session, "info",
                    blocked
                        ? $"[{DisplayName(session)}] Cierre {order.Symbol} omitido (bloqueado: {why})."
                        : $"[{DisplayName(session)}] Cierre {intent.PositionSide} {order.Symbol} omitido: " +
                          "este mirror no tiene posicion abierta.",
                    order.Symbol, "SELL", "live", null, null, null, order.OrderTimeMs, detectDelayMs);
                return;
            }

            // Cap a lo que quede en exchange (por si otro proceso redujo).
            var live = await execution.GetPositionQuantityAsync(order.Symbol, intent.PositionSide, ct);
            if (live <= 0m)
            {
                BookClear(book, basisBook, order.Symbol);
                PersistOpenPositions(session);
                Interlocked.Increment(ref session.MirroredSells);
                PushHubEvent(session, "executed",
                    $"[{DisplayName(session)}] CLOSE Futures {intent.PositionSide} {order.Symbol} " +
                    $"(ya flat en exchange).",
                    order.Symbol, "SELL", "live", closeQty, null, null, order.OrderTimeMs, detectDelayMs);
                return;
            }

            closeQty = Math.Min(closeQty, live);
        }
        else if (session.BlockedFuturesSymbols.TryGetValue(order.Symbol, out var blockReason))
        {
            if (reservedSlot is { } blockedSlot)
            {
                ReleaseSlot(blockedSlot);
            }

            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] OPEN {order.Symbol} omitido (bloqueado: {blockReason}).",
                order.Symbol, "BUY", "live", null, null, quote,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var fill = await execution.MarketPositionAsync(
            order.Symbol,
            intent.PositionSide,
            open: intent.IsOpen,
            quoteUsdtOrCloseQty: intent.IsOpen ? quote : closeQty,
            quoteIsNotional: intent.IsOpen,
            leverage: settings.FuturesLeverage,
            ct);
        var execDelay = (int)(DateTime.UtcNow - execStart).TotalMilliseconds;
        var action = intent.IsOpen ? "BUY" : "SELL";
        if (fill is null)
        {
            var err = execution.GetLastExecutionError();
            if (intent.IsOpen && IsTradFiAgreementError(err))
            {
                if (reservedSlot is { } tradFiSlot)
                {
                    ReleaseSlot(tradFiSlot);
                }

                session.BlockedFuturesSymbols[order.Symbol] = "TradFi agreement (-4411)";
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] {order.Symbol} bloqueado: firma TradFi-Perps en Demo Binance. " +
                    $"No se reintentará. ({err})",
                    order.Symbol, action, "live", null, null, quote,
                    order.OrderTimeMs, detectDelayMs, execDelay);
                return;
            }

            // Sin SKIP: si el cierre dejo flat, contar como cerrado; si no, info.
            if (!intent.IsOpen)
            {
                var liveAfter = await execution.GetPositionQuantityAsync(order.Symbol, intent.PositionSide, ct);
                if (liveAfter <= 0m)
                {
                    BookClear(book, basisBook, order.Symbol);
                    PersistOpenPositions(session);
                    Interlocked.Increment(ref session.MirroredSells);
                    PushHubEvent(session, "executed",
                        $"[{DisplayName(session)}] CLOSE Futures {intent.PositionSide} {order.Symbol} " +
                        $"(confirmado flat tras intento). {err}",
                        order.Symbol, "SELL", "live", closeQty, null, null,
                        order.OrderTimeMs, detectDelayMs, execDelay);
                    return;
                }
            }
            else if (reservedSlot is { } openFailSlot)
            {
                ReleaseSlot(openFailSlot);
            }

            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] Futures {(intent.IsOpen ? "OPEN" : "CLOSE")} {intent.PositionSide} " +
                $"{order.Symbol} no ejecutada: {err}",
                order.Symbol, action, "live",
                intent.IsOpen ? null : closeQty, null,
                intent.IsOpen ? quote : null,
                order.OrderTimeMs, detectDelayMs, execDelay);
            return;
        }

        // Evidencia: nunca registrar executed con qty=0.
        if (fill.ExecutedQuantity <= 0m)
        {
            if (intent.IsOpen && reservedSlot is { } zeroSlot)
            {
                ReleaseSlot(zeroSlot);
            }

            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] Futures {(intent.IsOpen ? "OPEN" : "CLOSE")} {intent.PositionSide} " +
                $"{order.Symbol} descartada: fill sin qty verificable.",
                order.Symbol, action, "live",
                intent.IsOpen ? null : closeQty, null,
                intent.IsOpen ? quote : null,
                order.OrderTimeMs, detectDelayMs, execDelay);
            return;
        }

        if (intent.IsOpen)
        {
            var adding = HasOpenLot(session, order.Symbol, intent.PositionSide, MirrorVenue.Futures);
            var slotId = reservedSlot ?? Guid.NewGuid();
            BookOpen(book, basisBook, order.Symbol, fill.ExecutedQuantity, fill.AveragePrice, fill.CommissionUsdt, slotId, DateTime.UtcNow);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredBuys);
            var openFeeNote = fill.CommissionUsdt > 0m
                ? $" fee={Fmt(fill.CommissionUsdt)}{(fill.FeeIsEstimated ? "~" : "")}"
                : string.Empty;
            var verb = adding ? "ADD" : "OPEN";
            PushHubEvent(session, "executed",
                $"[{DisplayName(session)}] {verb} Futures {intent.PositionSide} {order.Symbol} " +
                $"qty={Fmt(fill.ExecutedQuantity)} @ {Fmt(fill.AveragePrice)} x{settings.FuturesLeverage}{openFeeNote}",
                order.Symbol, "BUY", "live", fill.ExecutedQuantity, fill.AveragePrice, quote,
                order.OrderTimeMs, detectDelayMs, execDelay,
                realizedPnlUsdt: null, feesUsdt: fill.CommissionUsdt > 0m ? fill.CommissionUsdt : null,
                feeIsEstimated: fill.FeeIsEstimated);
            return;
        }

        var (futPnl, futFees, futResult, futFeeEst) =
            ResolveClosePnl(
                isShort: intent.PositionSide == "SHORT",
                fill.ExecutedQuantity,
                fill.AveragePrice,
                closeBasis,
                fill);
        BookClear(book, basisBook, order.Symbol);
        PersistOpenPositions(session);
        Interlocked.Increment(ref session.MirroredSells);
        PushHubEvent(session, "executed",
            FormatCloseMessage(session, $"CLOSE Futures {intent.PositionSide}", order.Symbol, fill, futPnl, futFees, futResult, futFeeEst),
            order.Symbol, "SELL", "live", fill.ExecutedQuantity, fill.AveragePrice, null,
            order.OrderTimeMs, detectDelayMs, execDelay,
            realizedPnlUsdt: futPnl, feesUsdt: futFees > 0m ? futFees : null,
            feeIsEstimated: futFeeEst, pnlResult: futResult);
    }

    private static string FormatCloseMessage(
        MirrorSession session,
        string label,
        string symbol,
        TradeFillResult fill,
        decimal? pnl,
        decimal fees,
        string? result,
        bool feeEstimated)
    {
        var msg =
            $"[{DisplayName(session)}] {label} {symbol} qty={Fmt(fill.ExecutedQuantity)} @ {Fmt(fill.AveragePrice)}";
        if (pnl is not null && result is not null)
        {
            var sign = pnl.Value >= 0m ? "+" : string.Empty;
            msg += $" → {result.ToUpperInvariant()} {sign}{Fmt(pnl.Value)} USDT";
        }

        if (fees > 0m)
        {
            msg += $" (fees={Fmt(fees)}{(feeEstimated ? "~" : "")})";
        }

        return msg;
    }

    private static bool IsTradFiAgreementError(string? err) =>
        !string.IsNullOrWhiteSpace(err) &&
        (err.Contains("-4411", StringComparison.Ordinal) ||
         err.Contains("TradFi", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Alinea el libro mirror con posiciones reales en Futures (tras deploy / warm-up)
    /// para poder cerrar cuando el lead cierre.
    /// </summary>
    private async Task<int> SyncFuturesBooksFromExchangeAsync(
        MirrorSession session,
        IBinanceFuturesExecutionService futExec,
        CancellationToken ct)
    {
        try
        {
            var positions = await futExec.GetOpenPositionsAsync(ct);
            if (positions.Count == 0)
            {
                return 0;
            }

            // Solo refresca simbolos que ESTE mirror ya tiene en libro (no heredar trades de otros).
            var refreshed = 0;
            foreach (var p in positions)
            {
                var book = p.PositionSide == "SHORT" ? session.OpenFutShort : session.OpenFutLong;
                if (!book.ContainsKey(p.Symbol))
                {
                    continue;
                }

                var basis = p.PositionSide == "SHORT" ? session.FutShortBasis : session.FutLongBasis;
                if (p.Quantity <= 0m)
                {
                    BookClear(book, basis, p.Symbol);
                }
                else
                {
                    book[p.Symbol] = Math.Min(book[p.Symbol], p.Quantity);
                }

                refreshed++;
            }

            // Simbolos en libro que ya no estan en exchange → limpiar.
            foreach (var book in new[] { session.OpenFutLong, session.OpenFutShort })
            {
                var basis = ReferenceEquals(book, session.OpenFutShort) ? session.FutShortBasis : session.FutLongBasis;
                foreach (var sym in book.Keys.ToList())
                {
                    var side = ReferenceEquals(book, session.OpenFutShort) ? "SHORT" : "LONG";
                    if (!positions.Any(p =>
                            string.Equals(p.Symbol, sym, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(p.PositionSide, side, StringComparison.OrdinalIgnoreCase) &&
                            p.Quantity > 0m))
                    {
                        BookClear(book, basis, sym);
                        refreshed++;
                    }
                }
            }

            if (refreshed > 0)
            {
                PersistOpenPositions(session);
            }

            return refreshed;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Sync Futures books falló lead={Lead}", session.Settings.LeadPortfolioId);
            return 0;
        }
    }

    private int ComputeRecommendedDelayMsUnlocked()
    {
        var active = _sessions.Values.Where(s => s.Settings.Enabled).ToList();
        var shadowCount = _shadows.Count;
        if (active.Count == 0 && shadowCount == 0)
        {
            return 3000;
        }

        var baseMs = active.Count > 0
            ? active.Max(s => Math.Clamp(s.Settings.PollIntervalMs <= 0 ? 3500 : s.Settings.PollIntervalMs, 2500, 30_000))
            : 5000;
        // Mas leads (activos + shadow batch) => mas delay base para no saturar Binance.
        var pollLoad = active.Count + Math.Min(ShadowPollBatchSize, shadowCount);
        baseMs += Math.Max(0, (pollLoad - 1) * 800);
        var maxFail = active.Count > 0 ? active.Max(s => s.FailStreak) : 0;
        if (_shadows.Count > 0)
        {
            maxFail = Math.Max(maxFail, _shadows.Values.Max(s => s.FailStreak));
        }

        if (maxFail <= 0)
        {
            return Math.Min(45_000, baseMs);
        }

        var extra = Math.Min(40_000, (int)(1500 * Math.Pow(1.65, Math.Min(maxFail, 10))));
        return Math.Min(45_000, baseMs + extra);
    }

    public bool HasWorkToPoll()
    {
        lock (_gate)
        {
            return _sessions.Values.Any(s => s.Settings.Enabled) || _shadows.Count > 0;
        }
    }

    private void SyncShadowTrackersFromWatchlist()
    {
        var watch = GetWatchlist();
        HashSet<string> activeIds;
        lock (_gate)
        {
            activeIds = _sessions
                .Where(kv => kv.Value.Settings.Enabled)
                .Select(kv => kv.Key)
                .ToHashSet(StringComparer.Ordinal);
        }

        foreach (var w in watch)
        {
            if (!activeIds.Contains(w.LeadPortfolioId))
            {
                EnsureShadowTracker(w.LeadPortfolioId, w.Nickname);
            }
        }

        lock (_gate)
        {
            var keep = watch
                .Where(w => !activeIds.Contains(w.LeadPortfolioId))
                .Select(w => w.LeadPortfolioId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var id in _shadows.Keys.Where(id => !keep.Contains(id)).ToList())
            {
                _shadows.Remove(id);
            }
        }
    }

    private void EnsureShadowTracker(string leadPortfolioId, string? nickname)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        lock (_gate)
        {
            if (_sessions.TryGetValue(id, out var live) && live.Settings.Enabled)
            {
                _shadows.Remove(id);
                return;
            }

            if (_shadows.TryGetValue(id, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(nickname))
                {
                    existing.Nickname = Trunc(nickname, 120);
                }

                return;
            }

            _shadows[id] = new ShadowSession
            {
                LeadPortfolioId = id,
                Nickname = Trunc(nickname ?? string.Empty, 120),
                WarmingUp = true
            };
        }

        TryLoadShadowStateForLead(id);
    }

    private void TryLoadShadowStateForLead(string leadPortfolioId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var json = db.CopyMirrorWatchlist
                .AsNoTracking()
                .Where(x => x.LeadPortfolioId == leadPortfolioId)
                .Select(x => x.ShadowStateJson)
                .FirstOrDefault();
            TryApplyShadowState(leadPortfolioId, json);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "CopyMirror load one shadow state failed lead={Lead}", leadPortfolioId);
        }
    }

    private void DropShadowTracker(string leadPortfolioId)
    {
        var id = NormalizeLeadId(leadPortfolioId);
        lock (_gate)
        {
            _shadows.Remove(id);
        }
    }

    private static int CountShadowOpen(ShadowSession shadow)
    {
        var n = 0;
        foreach (var kv in shadow.OpenLong)
        {
            if (kv.Value.Qty > 0m)
            {
                n++;
            }
        }

        foreach (var kv in shadow.OpenShort)
        {
            if (kv.Value.Qty > 0m)
            {
                n++;
            }
        }

        return n;
    }

    public async Task PollWatchlistShadowsAsync(CancellationToken ct = default)
    {
        List<ShadowSession> batch;
        lock (_gate)
        {
            if (_shadows.Count == 0)
            {
                return;
            }

            var ordered = _shadows.Values
                .OrderBy(s => s.LeadPortfolioId, StringComparer.Ordinal)
                .ToList();
            batch = [];
            if (ordered.Count == 0)
            {
                return;
            }

            var start = Math.Abs(_shadowRoundRobin) % ordered.Count;
            for (var i = 0; i < Math.Min(ShadowPollBatchSize, ordered.Count); i++)
            {
                batch.Add(ordered[(start + i) % ordered.Count]);
            }

            _shadowRoundRobin = (start + batch.Count) % Math.Max(1, ordered.Count);
        }

        foreach (var shadow in batch)
        {
            ct.ThrowIfCancellationRequested();
            await PollShadowSessionAsync(shadow, ct);
            if (batch.Count > 1)
            {
                await Task.Delay(500, ct);
            }
        }
    }

    private async Task PollShadowSessionAsync(ShadowSession shadow, CancellationToken ct)
    {
        try
        {
            var fullHistory = !shadow.HistoryReady || shadow.HistoryVersion < ShadowHistoryVersion;
            List<CopyLeadOrder> orders;
            if (fullHistory)
            {
                var complete = await FetchShadowHistoryChunkAsync(shadow, ct);
                lock (_gate)
                {
                    shadow.LastPollUtc = DateTime.UtcNow;
                    shadow.LastError = string.Empty;
                    shadow.FailStreak = 0;
                }

                if (!complete)
                {
                    return;
                }

                orders = shadow.HistoryBuffer.ToList();
            }
            else
            {
                orders = await FetchShadowOrdersAsync(shadow, fullHistory: false, ct);
                lock (_gate)
                {
                    shadow.LastPollUtc = DateTime.UtcNow;
                    shadow.LastError = string.Empty;
                    shadow.FailStreak = 0;
                }
            }

            var chronological = orders
                .GroupBy(o => o.Fingerprint, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(o => o.OrderTimeMs)
                .ThenBy(o => o.OrderUpdateTimeMs)
                .ToList();

            HashSet<string>? recorded = null;
            if (fullHistory)
            {
                recorded = LoadRecordedShadowOrderKeys(shadow.LeadPortfolioId);
                shadow.Seen.Clear();
                shadow.OpenLong.Clear();
                shadow.OpenShort.Clear();
                shadow.ClosedCount = 0;
                shadow.RealizedPnlUsdt = 0m;
                shadow.FeesUsdt = 0m;
            }

            var quote = DefaultHubQuote();
            var pending = new List<CopyMirrorEvent>();
            var applied = 0;
            foreach (var order in chronological)
            {
                if (!fullHistory && !shadow.Seen.TryAdd(order.Fingerprint, 0))
                {
                    continue;
                }

                if (fullHistory)
                {
                    shadow.Seen.TryAdd(order.Fingerprint, 0);
                }

                if (!await leadClient.IsFuturesSymbolAsync(order.Symbol, ct))
                {
                    continue;
                }

                var recordEvent = recorded is null || !recorded.Contains(ShadowOrderRecordKey(order));
                var ev = HandleShadowOrder(shadow, order, quote, recordEvent);
                if (ev is not null)
                {
                    pending.Add(ev);
                }

                applied++;
            }

            if (pending.Count > 0)
            {
                await PersistEventsBatchAsync(pending, ct);
            }

            shadow.WarmingUp = false;
            shadow.HistoryReady = true;
            shadow.HistoryVersion = ShadowHistoryVersion;
            shadow.HistoryFetchComplete = true;
            shadow.HistoryBuffer.Clear();
            shadow.HistoryNextPage = 1;
            PublishShadowLedger(shadow);
            await PersistShadowStateAsync(shadow, ct);

            if (fullHistory)
            {
                PushShadowEvent(
                    shadow,
                    "info",
                    $"Shadow historial Futures OK [{ShadowDisplay(shadow)}]: {chronological.Count} ordenes, " +
                    $"{applied} aplicadas, {shadow.ClosedCount} cierres, PnL {Fmt(shadow.RealizedPnlUsdt)} USDT.");
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                shadow.LastPollUtc = DateTime.UtcNow;
                shadow.LastError = ex.Message;
                shadow.FailStreak++;
            }

            var streak = shadow.FailStreak;
            if (!IsBinanceBusy(ex.Message) && (streak <= 2 || streak % 10 == 0))
            {
                PushShadowEvent(shadow, "error", $"Shadow poll fail [{ShadowDisplay(shadow)}]: {ex.Message}");
            }

            logger.LogWarning(ex, "CopyMirror shadow poll failed lead={Lead} streak={Streak}",
                shadow.LeadPortfolioId, streak);
        }
    }

    private async Task<bool> FetchShadowHistoryChunkAsync(ShadowSession shadow, CancellationToken ct)
    {
        const int pageSize = 50;
        const int maxPages = 80;
        const int pagesPerPoll = 3;

        if (shadow.HistoryFetchComplete)
        {
            return true;
        }

        if (shadow.HistoryNextPage <= 1)
        {
            shadow.HistoryBuffer.Clear();
            shadow.HistoryNextPage = 1;
        }

        var fingerprints = shadow.HistoryBuffer
            .Select(o => o.Fingerprint)
            .ToHashSet(StringComparer.Ordinal);

        for (var i = 0; i < pagesPerPoll && shadow.HistoryNextPage <= maxPages; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pageOrders = await FetchShadowOrderPageWithRetryAsync(
                shadow.LeadPortfolioId,
                shadow.HistoryNextPage,
                pageSize,
                ct);
            if (pageOrders.Count == 0)
            {
                shadow.HistoryFetchComplete = true;
                break;
            }

            foreach (var order in pageOrders)
            {
                if (fingerprints.Add(order.Fingerprint))
                {
                    shadow.HistoryBuffer.Add(order);
                }
            }

            shadow.HistoryNextPage++;
            if (pageOrders.Count < pageSize)
            {
                shadow.HistoryFetchComplete = true;
                break;
            }

            await Task.Delay(1200, ct);
        }

        if (shadow.HistoryNextPage > maxPages)
        {
            shadow.HistoryFetchComplete = true;
        }

        return shadow.HistoryFetchComplete;
    }

    private async Task<List<CopyLeadOrder>> FetchShadowOrdersAsync(
        ShadowSession shadow,
        bool fullHistory,
        CancellationToken ct)
    {
        const int pageSize = 50;
        const int maxPages = 80;
        var all = new List<CopyLeadOrder>();
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 1; page <= maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var pageOrders = await FetchShadowOrderPageWithRetryAsync(shadow.LeadPortfolioId, page, pageSize, ct);
            if (pageOrders.Count == 0)
            {
                break;
            }

            var hitSeen = false;
            foreach (var order in pageOrders)
            {
                if (fingerprints.Add(order.Fingerprint))
                {
                    all.Add(order);
                }

                if (!fullHistory && shadow.Seen.ContainsKey(order.Fingerprint))
                {
                    hitSeen = true;
                }
            }

            if (!fullHistory && (hitSeen || pageOrders.Count < pageSize))
            {
                break;
            }

            if (fullHistory && pageOrders.Count < pageSize)
            {
                break;
            }

            await Task.Delay(700, ct);
        }

        return all;
    }

    private async Task<IReadOnlyList<CopyLeadOrder>> FetchShadowOrderPageWithRetryAsync(
        string leadPortfolioId,
        int pageNumber,
        int pageSize,
        CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                var (orders, _) = await leadClient.GetOrderHistoryAsync(
                    leadPortfolioId,
                    pageSize,
                    ct,
                    pageNumber);
                return orders;
            }
            catch (Exception ex) when (attempt < 6)
            {
                last = ex;
                var busy = IsBinanceBusy(ex.Message) ||
                           ex.Message.Contains("Too many requests", StringComparison.OrdinalIgnoreCase);
                await Task.Delay(busy ? 5000 * attempt : 800 * attempt, ct);
            }
        }

        throw last ?? new InvalidOperationException("order-history shadow sin respuesta");
    }

    private HashSet<string> LoadRecordedShadowOrderKeys(string leadPortfolioId)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x =>
                    x.LeadPortfolioId == leadPortfolioId &&
                    x.Mode == "shadow" &&
                    x.LeadOrderTimeMs != null &&
                    x.Symbol != null)
                .Select(x => new { x.Symbol, x.LeadOrderTimeMs, x.Action })
                .ToList();
            foreach (var row in rows)
            {
                keys.Add($"{row.Symbol}|{row.LeadOrderTimeMs}|{row.Action}");
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "CopyMirror shadow recorded keys failed lead={Lead}", leadPortfolioId);
        }

        return keys;
    }

    private static string ShadowOrderRecordKey(CopyLeadOrder order)
    {
        var settings = new CopyMirrorSettings { LongOnly = false, VenueMode = CopyMirrorVenueMode.FuturesOnly };
        var action = TryMapLeadIntent(order, settings, out var intent, out _)
            ? (intent.IsOpen ? "BUY" : "SELL")
            : (order.Side ?? string.Empty).ToUpperInvariant();
        return $"{order.Symbol}|{order.OrderTimeMs}|{action}";
    }

    private CopyMirrorEvent? HandleShadowOrder(
        ShadowSession shadow,
        CopyLeadOrder order,
        decimal quoteUsdt,
        bool recordEvent)
    {
        var detectUtc = DateTime.UtcNow;
        var detectDelayMs = order.OrderTimeMs > 0
            ? (int)Math.Max(0, (detectUtc - DateTimeOffset.FromUnixTimeMilliseconds(order.OrderTimeMs).UtcDateTime).TotalMilliseconds)
            : (int?)null;
        var openedAt = order.OrderTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(order.OrderTimeMs).UtcDateTime
            : detectUtc;

        var settings = new CopyMirrorSettings
        {
            LongOnly = false,
            VenueMode = CopyMirrorVenueMode.FuturesOnly
        };
        if (!TryMapLeadIntent(order, settings, out var intent, out var skipReason))
        {
            return EmitShadowOrderEvent(
                shadow,
                recordEvent,
                "info",
                $"[{ShadowDisplay(shadow)}] shadow omitido {order.Symbol} ({skipReason}).",
                order.Symbol, null, order.ExecutedQty, order.AvgPrice, null,
                order.OrderTimeMs, detectDelayMs);
        }

        var action = intent.IsOpen ? "BUY" : "SELL";
        var book = intent.PositionSide == "SHORT" ? shadow.OpenShort : shadow.OpenLong;

        if (intent.IsOpen)
        {
            if (order.AvgPrice <= 0m || quoteUsdt <= 0m)
            {
                return null;
            }

            if (book.TryGetValue(order.Symbol, out var existing) && existing.Qty > 0m)
            {
                return EmitShadowOrderEvent(
                    shadow,
                    recordEvent,
                    "info",
                    $"[{ShadowDisplay(shadow)}] shadow OPEN add {intent.PositionSide} {order.Symbol} " +
                    $"qty={Fmt(order.ExecutedQty)} @ {Fmt(order.AvgPrice)} (posicion paper ya abierta).",
                    order.Symbol, action, order.ExecutedQty, order.AvgPrice, quoteUsdt,
                    order.OrderTimeMs, detectDelayMs);
            }

            var qty = decimal.Round(quoteUsdt / order.AvgPrice, 8, MidpointRounding.AwayFromZero);
            if (qty <= 0m)
            {
                return null;
            }

            var openFee = decimal.Round(quoteUsdt * FuturesTakerFeeRate, 8, MidpointRounding.AwayFromZero);
            book[order.Symbol] = new ShadowLot
            {
                Qty = qty,
                AvgEntry = order.AvgPrice,
                OpenFeesUsdt = openFee,
                QuoteUsdt = quoteUsdt,
                OpenedAtUtc = openedAt
            };

            return EmitShadowOrderEvent(
                shadow,
                recordEvent,
                "shadow",
                $"[{ShadowDisplay(shadow)}] SHADOW OPEN {intent.PositionSide} {order.Symbol} " +
                $"qty={Fmt(qty)} @ {Fmt(order.AvgPrice)} ~{Fmt(quoteUsdt)} USDT",
                order.Symbol, action, qty, order.AvgPrice, quoteUsdt,
                order.OrderTimeMs, detectDelayMs, feesUsdt: openFee, feeIsEstimated: true);
        }

        if (!book.TryRemove(order.Symbol, out var lot) || lot.Qty <= 0m)
        {
            return EmitShadowOrderEvent(
                shadow,
                recordEvent,
                "info",
                $"[{ShadowDisplay(shadow)}] shadow CLOSE sin open {order.Symbol}.",
                order.Symbol, action, order.ExecutedQty, order.AvgPrice, null,
                order.OrderTimeMs, detectDelayMs);
        }

        var exitPrice = order.AvgPrice > 0m ? order.AvgPrice : lot.AvgEntry;
        var closeNotional = lot.Qty * exitPrice;
        var closeFee = decimal.Round(closeNotional * FuturesTakerFeeRate, 8, MidpointRounding.AwayFromZero);
        var fees = decimal.Round(lot.OpenFeesUsdt + closeFee, 8, MidpointRounding.AwayFromZero);
        var gross = intent.PositionSide == "SHORT"
            ? (lot.AvgEntry - exitPrice) * lot.Qty
            : (exitPrice - lot.AvgEntry) * lot.Qty;
        var pnl = decimal.Round(gross - fees, 4, MidpointRounding.AwayFromZero);
        var result = pnl > 0.005m ? "profit" : pnl < -0.005m ? "loss" : "breakeven";

        shadow.ClosedCount++;
        shadow.RealizedPnlUsdt += pnl;
        shadow.FeesUsdt += fees;

        return EmitShadowOrderEvent(
            shadow,
            recordEvent,
            "shadow",
            $"[{ShadowDisplay(shadow)}] SHADOW CLOSE {intent.PositionSide} {order.Symbol} " +
            $"qty={Fmt(lot.Qty)} @ {Fmt(exitPrice)} → {result} {pnl:+0.##;-0.##;0} USDT",
            order.Symbol, action, lot.Qty, exitPrice, lot.QuoteUsdt,
            order.OrderTimeMs, detectDelayMs,
            realizedPnlUsdt: pnl, feesUsdt: fees, feeIsEstimated: true, pnlResult: result);
    }

    private CopyMirrorEvent? EmitShadowOrderEvent(
        ShadowSession shadow,
        bool recordEvent,
        string kind,
        string message,
        string? symbol = null,
        string? action = null,
        decimal? qty = null,
        decimal? price = null,
        decimal? quoteUsdt = null,
        long? leadOrderTimeMs = null,
        int? detectDelayMs = null,
        decimal? realizedPnlUsdt = null,
        decimal? feesUsdt = null,
        bool feeIsEstimated = false,
        string? pnlResult = null)
    {
        if (!recordEvent)
        {
            return null;
        }

        var ev = BuildShadowEvent(
            shadow, kind, message, symbol, action, qty, price, quoteUsdt,
            leadOrderTimeMs, detectDelayMs, realizedPnlUsdt, feesUsdt, feeIsEstimated, pnlResult);
        RememberEvent(ev);
        return ev;
    }

    private void PublishShadowLedger(ShadowSession shadow)
    {
        _shadowPnlByLead[shadow.LeadPortfolioId] = new LeadTradeAccum
        {
            ClosedWithPnl = shadow.ClosedCount,
            RealizedPnlUsdt = shadow.RealizedPnlUsdt,
            FeesUsdt = shadow.FeesUsdt
        };
    }

    private void LoadShadowStatesFromDb()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = db.CopyMirrorWatchlist
                .AsNoTracking()
                .Select(x => new { x.LeadPortfolioId, x.ShadowStateJson })
                .ToList();
            foreach (var row in rows)
            {
                TryApplyShadowState(row.LeadPortfolioId, row.ShadowStateJson);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror load shadow state failed");
        }
    }

    private void TryApplyShadowState(string leadPortfolioId, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        ShadowStateDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ShadowStateDto>(json);
        }
        catch
        {
            return;
        }

        if (dto is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!_shadows.TryGetValue(leadPortfolioId, out var shadow))
            {
                return;
            }

            shadow.Seen.Clear();
            foreach (var fp in dto.Seen)
            {
                if (!string.IsNullOrWhiteSpace(fp))
                {
                    shadow.Seen.TryAdd(fp, 0);
                }
            }

            RestoreShadowBook(shadow.OpenLong, dto.OpenLong);
            RestoreShadowBook(shadow.OpenShort, dto.OpenShort);
            shadow.ClosedCount = Math.Max(0, dto.ClosedCount);
            shadow.RealizedPnlUsdt = dto.RealizedPnlUsdt;
            shadow.FeesUsdt = dto.FeesUsdt;
            shadow.HistoryReady = dto.HistoryReady;
            shadow.HistoryVersion = dto.HistoryVersion;
            shadow.WarmingUp = !dto.HistoryReady || dto.HistoryVersion < ShadowHistoryVersion;
            if (shadow.HistoryReady)
            {
                PublishShadowLedger(shadow);
            }
        }
    }

    private static void RestoreShadowBook(
        ConcurrentDictionary<string, ShadowLot> book,
        Dictionary<string, ShadowLotDto>? source)
    {
        book.Clear();
        if (source is null)
        {
            return;
        }

        foreach (var kv in source)
        {
            if (kv.Value.Qty <= 0m || string.IsNullOrWhiteSpace(kv.Key))
            {
                continue;
            }

            book[kv.Key] = new ShadowLot
            {
                Qty = kv.Value.Qty,
                AvgEntry = kv.Value.AvgEntry,
                OpenFeesUsdt = kv.Value.OpenFeesUsdt,
                QuoteUsdt = kv.Value.QuoteUsdt,
                OpenedAtUtc = kv.Value.OpenedAtUtc == default ? DateTime.UtcNow : kv.Value.OpenedAtUtc
            };
        }
    }

    private async Task PersistShadowStateAsync(ShadowSession shadow, CancellationToken ct)
    {
        try
        {
            var dto = new ShadowStateDto
            {
                HistoryReady = shadow.HistoryReady,
                HistoryVersion = shadow.HistoryVersion,
                Seen = shadow.Seen.Keys.ToList(),
                OpenLong = SnapshotShadowBook(shadow.OpenLong),
                OpenShort = SnapshotShadowBook(shadow.OpenShort),
                ClosedCount = shadow.ClosedCount,
                RealizedPnlUsdt = shadow.RealizedPnlUsdt,
                FeesUsdt = shadow.FeesUsdt
            };
            var json = JsonSerializer.Serialize(dto);
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.CopyMirrorWatchlist.FirstOrDefaultAsync(x => x.LeadPortfolioId == shadow.LeadPortfolioId, ct);
            if (row is null)
            {
                return;
            }

            row.ShadowStateJson = json;
            row.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror persist shadow state failed lead={Lead}", shadow.LeadPortfolioId);
        }
    }

    private static Dictionary<string, ShadowLotDto> SnapshotShadowBook(ConcurrentDictionary<string, ShadowLot> book)
    {
        var map = new Dictionary<string, ShadowLotDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in book)
        {
            if (kv.Value.Qty <= 0m)
            {
                continue;
            }

            map[kv.Key] = new ShadowLotDto
            {
                Qty = kv.Value.Qty,
                AvgEntry = kv.Value.AvgEntry,
                OpenFeesUsdt = kv.Value.OpenFeesUsdt,
                QuoteUsdt = kv.Value.QuoteUsdt,
                OpenedAtUtc = kv.Value.OpenedAtUtc
            };
        }

        return map;
    }

    private async Task PersistEventsBatchAsync(IReadOnlyList<CopyMirrorEvent> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var ev in events)
            {
                db.CopyMirrorEvents.Add(new CopyMirrorPersistedEvent
                {
                    Utc = ev.Utc,
                    Kind = Trunc(ev.Kind, 24),
                    Message = Trunc(ev.Message, 2000),
                    LeadPortfolioId = Trunc(ev.LeadPortfolioId ?? string.Empty, 40),
                    LeadNickname = Trunc(ev.LeadNickname ?? string.Empty, 120),
                    Symbol = TruncNullable(ev.Symbol, 32),
                    Action = TruncNullable(ev.Action, 16),
                    Mode = TruncNullable(ev.Mode, 16),
                    Qty = ev.Qty,
                    Price = ev.Price,
                    QuoteUsdt = ev.QuoteUsdt,
                    LeadOrderTimeMs = ev.LeadOrderTimeMs,
                    DetectDelayMs = ev.DetectDelayMs,
                    ExecDelayMs = ev.ExecDelayMs,
                    RealizedPnlUsdt = ev.RealizedPnlUsdt,
                    FeesUsdt = ev.FeesUsdt,
                    FeeIsEstimated = ev.FeeIsEstimated,
                    PnlResult = TruncNullable(ev.PnlResult, 16)
                });
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror persist shadow event batch failed count={Count}", events.Count);
        }
    }

    private static string ShadowDisplay(ShadowSession shadow) =>
        string.IsNullOrWhiteSpace(shadow.Nickname)
            ? ShortLead(shadow.LeadPortfolioId)
            : $"{shadow.Nickname}|{ShortLead(shadow.LeadPortfolioId)}";

    private void PushShadowEvent(
        ShadowSession shadow,
        string kind,
        string message,
        string? symbol = null,
        string? action = null,
        decimal? qty = null,
        decimal? price = null,
        decimal? quoteUsdt = null,
        long? leadOrderTimeMs = null,
        int? detectDelayMs = null,
        decimal? realizedPnlUsdt = null,
        decimal? feesUsdt = null,
        bool feeIsEstimated = false,
        string? pnlResult = null)
    {
        var ev = BuildShadowEvent(
            shadow, kind, message, symbol, action, qty, price, quoteUsdt,
            leadOrderTimeMs, detectDelayMs, realizedPnlUsdt, feesUsdt, feeIsEstimated, pnlResult);
        RememberEvent(ev);
        _ = PersistEventAsync(ev);
    }

    private static CopyMirrorEvent BuildShadowEvent(
        ShadowSession shadow,
        string kind,
        string message,
        string? symbol = null,
        string? action = null,
        decimal? qty = null,
        decimal? price = null,
        decimal? quoteUsdt = null,
        long? leadOrderTimeMs = null,
        int? detectDelayMs = null,
        decimal? realizedPnlUsdt = null,
        decimal? feesUsdt = null,
        bool feeIsEstimated = false,
        string? pnlResult = null) =>
        new()
        {
            Utc = DateTime.UtcNow,
            Kind = kind,
            Message = message,
            LeadPortfolioId = shadow.LeadPortfolioId,
            LeadNickname = shadow.Nickname,
            Symbol = symbol,
            Action = action,
            Mode = "shadow",
            Qty = qty,
            Price = price,
            QuoteUsdt = quoteUsdt,
            LeadOrderTimeMs = leadOrderTimeMs,
            DetectDelayMs = detectDelayMs,
            RealizedPnlUsdt = realizedPnlUsdt,
            FeesUsdt = feesUsdt,
            FeeIsEstimated = feeIsEstimated,
            PnlResult = pnlResult
        };

    private CopyMirrorSessionStatus ToSessionStatus(MirrorSession s)
    {
        var open = new Dictionary<string, decimal>(s.OpenQty, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.OpenFutLong)
        {
            open[$"FUT-L:{kv.Key}"] = kv.Value;
        }

        foreach (var kv in s.OpenFutShort)
        {
            open[$"FUT-S:{kv.Key}"] = kv.Value;
        }

        _pnlByLead.TryGetValue(s.Settings.LeadPortfolioId, out var pnl);
        return new CopyMirrorSessionStatus
        {
            Settings = CloneSettings(s.Settings),
            WarmingUp = s.WarmingUp,
            LastPollUtc = s.LastPollUtc,
            LastSuccessUtc = s.LastSuccessUtc,
            LastError = s.LastError,
            SeenOrders = s.Seen.Count,
            MirroredBuys = s.MirroredBuys,
            MirroredSells = s.MirroredSells,
            Skipped = s.Skipped,
            LastPollMs = s.LastPollMs,
            FailStreak = s.FailStreak,
            RecommendedDelayMs = ComputeSessionDelay(s),
            OpenSpotQty = open,
            RealizedPnlUsdt = pnl?.RealizedPnlUsdt ?? 0m,
            RealizedFeesUsdt = pnl?.FeesUsdt ?? 0m,
            ClosedWithPnlCount = pnl?.ClosedWithPnl ?? 0
        };
    }

    private static int ComputeSessionDelay(MirrorSession s)
    {
        var baseMs = Math.Clamp(s.Settings.PollIntervalMs <= 0 ? 3500 : s.Settings.PollIntervalMs, 2500, 30_000);
        if (!s.Settings.Enabled || s.FailStreak <= 0)
        {
            return baseMs;
        }

        var extra = Math.Min(40_000, (int)(1500 * Math.Pow(1.65, Math.Min(s.FailStreak, 10))));
        return Math.Min(45_000, baseMs + extra);
    }

    private void PushHubEvent(
        MirrorSession session,
        string kind,
        string message,
        string? symbol = null,
        string? action = null,
        string? mode = null,
        decimal? qty = null,
        decimal? price = null,
        decimal? quoteUsdt = null,
        long? leadOrderTimeMs = null,
        int? detectDelayMs = null,
        int? execDelayMs = null,
        decimal? realizedPnlUsdt = null,
        decimal? feesUsdt = null,
        bool feeIsEstimated = false,
        string? pnlResult = null)
    {
        var ev = new CopyMirrorEvent
        {
            Utc = DateTime.UtcNow,
            Kind = kind,
            Message = message,
            LeadPortfolioId = session.Settings.LeadPortfolioId,
            LeadNickname = session.Settings.LeadNickname,
            Symbol = symbol,
            Action = action,
            Mode = mode,
            Qty = qty,
            Price = price,
            QuoteUsdt = quoteUsdt,
            LeadOrderTimeMs = leadOrderTimeMs,
            DetectDelayMs = detectDelayMs,
            ExecDelayMs = execDelayMs,
            RealizedPnlUsdt = realizedPnlUsdt,
            FeesUsdt = feesUsdt,
            FeeIsEstimated = feeIsEstimated,
            PnlResult = pnlResult
        };
        RememberEvent(ev);
        _ = PersistEventAsync(ev);
    }

    private void PushHubEventStandalone(string kind, string message)
    {
        var ev = new CopyMirrorEvent
        {
            Utc = DateTime.UtcNow,
            Kind = kind,
            Message = message
        };
        RememberEvent(ev);
        _ = PersistEventAsync(ev);
    }

    private void RememberEvent(CopyMirrorEvent ev)
    {
        _hubEvents.Enqueue(ev);
        while (_hubEvents.Count > EventCacheMax && _hubEvents.TryDequeue(out _))
        {
        }

        lock (_eventGate)
        {
            _eventCache.Insert(0, ev);
            if (_eventCache.Count > EventCacheMax)
            {
                _eventCache.RemoveRange(EventCacheMax, _eventCache.Count - EventCacheMax);
            }
        }

        ApplyPnlAccum(ev);
        ApplyShadowPnlAccum(ev);
        if (!string.IsNullOrWhiteSpace(ev.LeadPortfolioId))
        {
            _leadDbCache.TryRemove(ev.LeadPortfolioId, out _);
        }
    }

    private void ApplyPnlAccum(CopyMirrorEvent ev)
    {
        if (ev.Kind != "executed" ||
            !string.Equals(ev.Action, "SELL", StringComparison.OrdinalIgnoreCase) ||
            ev.RealizedPnlUsdt is null)
        {
            return;
        }

        var pnl = ev.RealizedPnlUsdt.Value;
        var fees = ev.FeesUsdt ?? 0m;
        lock (_pnlGate)
        {
            _pnlHub.ClosedWithPnl++;
            _pnlHub.RealizedPnlUsdt += pnl;
            _pnlHub.FeesUsdt += fees;
        }

        if (string.IsNullOrWhiteSpace(ev.LeadPortfolioId))
        {
            return;
        }

        var acc = _pnlByLead.GetOrAdd(ev.LeadPortfolioId, _ => new LeadTradeAccum());
        lock (_pnlGate)
        {
            acc.ClosedWithPnl++;
            acc.RealizedPnlUsdt += pnl;
            acc.FeesUsdt += fees;
        }
    }

    private void ApplyShadowPnlAccum(CopyMirrorEvent ev)
    {
        if (ev.Kind != "shadow" ||
            !string.Equals(ev.Action, "SELL", StringComparison.OrdinalIgnoreCase) ||
            ev.RealizedPnlUsdt is null ||
            string.IsNullOrWhiteSpace(ev.LeadPortfolioId))
        {
            return;
        }

        var acc = _shadowPnlByLead.GetOrAdd(ev.LeadPortfolioId, _ => new LeadTradeAccum());
        lock (_pnlGate)
        {
            acc.ClosedWithPnl++;
            acc.RealizedPnlUsdt += ev.RealizedPnlUsdt.Value;
            acc.FeesUsdt += ev.FeesUsdt ?? 0m;
        }
    }

    private void RebuildShadowPnlAccumFromEvents(IEnumerable<CopyMirrorEvent> events)
    {
        var byLead = new Dictionary<string, LeadTradeAccum>(StringComparer.Ordinal);
        foreach (var ev in events)
        {
            if (ev.Kind != "shadow" ||
                !string.Equals(ev.Action, "SELL", StringComparison.OrdinalIgnoreCase) ||
                ev.RealizedPnlUsdt is null ||
                string.IsNullOrWhiteSpace(ev.LeadPortfolioId))
            {
                continue;
            }

            if (!byLead.TryGetValue(ev.LeadPortfolioId, out var acc))
            {
                acc = new LeadTradeAccum();
                byLead[ev.LeadPortfolioId] = acc;
            }

            acc.ClosedWithPnl++;
            acc.RealizedPnlUsdt += ev.RealizedPnlUsdt.Value;
            acc.FeesUsdt += ev.FeesUsdt ?? 0m;
        }

        lock (_pnlGate)
        {
            _shadowPnlByLead.Clear();
            foreach (var kv in byLead)
            {
                _shadowPnlByLead[kv.Key] = kv.Value;
            }
        }
    }

    private CopyMirrorTradeStats GetShadowTradeStats(string leadPortfolioId)
    {
        var id = leadPortfolioId.Trim();
        lock (_gate)
        {
            if (_shadows.TryGetValue(id, out var shadow) && shadow.HistoryReady)
            {
                return new CopyMirrorTradeStats
                {
                    LeadPortfolioId = id,
                    ClosedCount = shadow.ClosedCount,
                    RealizedPnlUsdt = shadow.RealizedPnlUsdt,
                    FeesUsdt = shadow.FeesUsdt
                };
            }
        }

        if (_shadowPnlByLead.TryGetValue(id, out var acc))
        {
            return new CopyMirrorTradeStats
            {
                LeadPortfolioId = id,
                ClosedCount = acc.ClosedWithPnl,
                RealizedPnlUsdt = acc.RealizedPnlUsdt,
                FeesUsdt = acc.FeesUsdt
            };
        }

        return LoadShadowTradeStatsFromDb(id);
    }

    private CopyMirrorTradeStats LoadShadowTradeStatsFromDb(string leadPortfolioId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var closes = db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x =>
                    x.LeadPortfolioId == leadPortfolioId &&
                    x.Action == "SELL" &&
                    x.Kind == "shadow" &&
                    x.RealizedPnlUsdt != null)
                .Select(x => new { x.RealizedPnlUsdt, x.FeesUsdt })
                .ToList();
            return new CopyMirrorTradeStats
            {
                LeadPortfolioId = leadPortfolioId,
                ClosedCount = closes.Count,
                RealizedPnlUsdt = closes.Sum(x => x.RealizedPnlUsdt ?? 0m),
                FeesUsdt = closes.Sum(x => x.FeesUsdt ?? 0m)
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror GetShadowTradeStats DB fail lead={Lead}", leadPortfolioId);
            return new CopyMirrorTradeStats { LeadPortfolioId = leadPortfolioId };
        }
    }

    private void RebuildPnlAccumFromEvents(IEnumerable<CopyMirrorEvent> events)
    {
        var hub = new LeadTradeAccum();
        var byLead = new Dictionary<string, LeadTradeAccum>(StringComparer.Ordinal);
        foreach (var ev in events)
        {
            if (ev.Kind != "executed" ||
                !string.Equals(ev.Action, "SELL", StringComparison.OrdinalIgnoreCase) ||
                ev.RealizedPnlUsdt is null)
            {
                continue;
            }

            hub.ClosedWithPnl++;
            hub.RealizedPnlUsdt += ev.RealizedPnlUsdt.Value;
            hub.FeesUsdt += ev.FeesUsdt ?? 0m;
            if (string.IsNullOrWhiteSpace(ev.LeadPortfolioId))
            {
                continue;
            }

            if (!byLead.TryGetValue(ev.LeadPortfolioId, out var acc))
            {
                acc = new LeadTradeAccum();
                byLead[ev.LeadPortfolioId] = acc;
            }

            acc.ClosedWithPnl++;
            acc.RealizedPnlUsdt += ev.RealizedPnlUsdt.Value;
            acc.FeesUsdt += ev.FeesUsdt ?? 0m;
        }

        lock (_pnlGate)
        {
            _pnlHub = hub;
            _pnlByLead.Clear();
            foreach (var kv in byLead)
            {
                _pnlByLead[kv.Key] = kv.Value;
            }
        }
    }

    private async Task PersistEventAsync(CopyMirrorEvent ev)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.CopyMirrorEvents.Add(new CopyMirrorPersistedEvent
            {
                Utc = ev.Utc,
                Kind = Trunc(ev.Kind, 24),
                Message = Trunc(ev.Message, 2000),
                LeadPortfolioId = Trunc(ev.LeadPortfolioId ?? string.Empty, 40),
                LeadNickname = Trunc(ev.LeadNickname ?? string.Empty, 120),
                Symbol = TruncNullable(ev.Symbol, 32),
                Action = TruncNullable(ev.Action, 16),
                Mode = TruncNullable(ev.Mode, 16),
                Qty = ev.Qty,
                Price = ev.Price,
                QuoteUsdt = ev.QuoteUsdt,
                LeadOrderTimeMs = ev.LeadOrderTimeMs,
                DetectDelayMs = ev.DetectDelayMs,
                ExecDelayMs = ev.ExecDelayMs,
                RealizedPnlUsdt = ev.RealizedPnlUsdt,
                FeesUsdt = ev.FeesUsdt,
                FeeIsEstimated = ev.FeeIsEstimated,
                PnlResult = TruncNullable(ev.PnlResult, 16)
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror persist event failed kind={Kind} action={Action} symbol={Symbol}",
                ev.Kind, ev.Action, ev.Symbol);
        }
    }

    private async Task LoadPersistedEventsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.CopyMirrorEvents
                .AsNoTracking()
                .OrderByDescending(x => x.Utc)
                .ThenByDescending(x => x.Id)
                .Take(EventCacheMax)
                .ToListAsync(ct);

            var mapped = rows.Select(MapPersistedEvent).ToList();

            // Agregado PnL desde TODOS los cierres en DB (no solo la ventana de cache).
            var pnlRows = await db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x => x.Action == "SELL" && x.Kind == "executed" && x.RealizedPnlUsdt != null)
                .Select(x => new { x.LeadPortfolioId, x.RealizedPnlUsdt, x.FeesUsdt })
                .ToListAsync(ct);
            RebuildPnlAccumFromEvents(pnlRows.Select(r => new CopyMirrorEvent
            {
                Kind = "executed",
                Action = "SELL",
                LeadPortfolioId = r.LeadPortfolioId,
                RealizedPnlUsdt = r.RealizedPnlUsdt,
                FeesUsdt = r.FeesUsdt
            }));

            var shadowRows = await db.CopyMirrorEvents
                .AsNoTracking()
                .Where(x => x.Action == "SELL" && x.Kind == "shadow" && x.RealizedPnlUsdt != null)
                .Select(x => new { x.LeadPortfolioId, x.RealizedPnlUsdt, x.FeesUsdt })
                .ToListAsync(ct);
            RebuildShadowPnlAccumFromEvents(shadowRows.Select(r => new CopyMirrorEvent
            {
                Kind = "shadow",
                Action = "SELL",
                LeadPortfolioId = r.LeadPortfolioId,
                RealizedPnlUsdt = r.RealizedPnlUsdt,
                FeesUsdt = r.FeesUsdt
            }));

            lock (_eventGate)
            {
                _eventCache.Clear();
                _eventCache.AddRange(mapped);
            }

            while (_hubEvents.TryDequeue(out _))
            {
            }

            foreach (var ev in mapped.AsEnumerable().Reverse())
            {
                _hubEvents.Enqueue(ev);
            }

            logger.LogInformation(
                "CopyMirror loaded {Count} persisted event(s); closedWithPnl={Closed} pnl={Pnl:0.####}; shadowLeads={Shadow}",
                mapped.Count, _pnlHub.ClosedWithPnl, _pnlHub.RealizedPnlUsdt, _shadowPnlByLead.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror load events from DB failed");
        }
    }

    public async Task TryAutoCloseExpiredAsync(IServiceProvider scopedServices, CancellationToken ct = default)
    {
        int maxHoldHours;
        List<(MirrorSession Session, string Symbol, string Side, string Venue, decimal Qty, LotBasis Basis)> candidates;
        lock (_gate)
        {
            maxHoldHours = Math.Clamp(_hubConfig.MaxHoldHours, 2, 48);
            var cutoff = DateTime.UtcNow.AddHours(-maxHoldHours);
            candidates = [];
            foreach (var session in _sessions.Values.Where(s => s.Settings.Enabled && !s.Settings.DryRun))
            {
                foreach (var kv in session.OpenFutLong)
                {
                    if (kv.Value > 0m &&
                        session.FutLongBasis.TryGetValue(kv.Key, out var b) &&
                        b.OpenedAtUtc <= cutoff)
                    {
                        candidates.Add((session, kv.Key, "LONG", "Futures", kv.Value, b));
                    }
                }

                foreach (var kv in session.OpenFutShort)
                {
                    if (kv.Value > 0m &&
                        session.FutShortBasis.TryGetValue(kv.Key, out var b) &&
                        b.OpenedAtUtc <= cutoff)
                    {
                        candidates.Add((session, kv.Key, "SHORT", "Futures", kv.Value, b));
                    }
                }

                foreach (var kv in session.OpenQty)
                {
                    if (kv.Value > 0m &&
                        session.SpotBasis.TryGetValue(kv.Key, out var b) &&
                        b.OpenedAtUtc <= cutoff)
                    {
                        candidates.Add((session, kv.Key, "LONG", "Spot", kv.Value, b));
                    }
                }
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        var spotExec = scopedServices.GetRequiredService<IBinanceTradeExecutionService>();
        var futExec = scopedServices.GetRequiredService<IBinanceFuturesExecutionService>();

        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await TryAutoCloseOneAsync(c.Session, c.Symbol, c.Side, c.Venue, c.Qty, c.Basis, maxHoldHours, spotExec, futExec, ct);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Auto-close failed {Lead} {Symbol}", c.Session.Settings.LeadPortfolioId, c.Symbol);
            }
        }
    }

    private async Task TryAutoCloseOneAsync(
        MirrorSession session,
        string symbol,
        string positionSide,
        string venue,
        decimal qty,
        LotBasis basis,
        int maxHoldHours,
        IBinanceTradeExecutionService spotExec,
        IBinanceFuturesExecutionService futExec,
        CancellationToken ct)
    {
        if (basis.AvgEntry <= 0m || qty <= 0m)
        {
            return;
        }

        var isShort = positionSide == "SHORT";
        var mark = venue == "Spot"
            ? await spotExec.GetLastPriceAsync(symbol, ct)
            : await futExec.GetMarkPriceAsync(symbol, ct);
        if (mark <= 0m)
        {
            return;
        }

        var feeRate = venue == "Spot" ? SpotTakerFeeRate : FuturesTakerFeeRate;
        var closeFeeEst = decimal.Round(qty * mark * feeRate, 8, MidpointRounding.AwayFromZero);
        var gross = isShort ? (basis.AvgEntry - mark) * qty : (mark - basis.AvgEntry) * qty;
        var net = decimal.Round(gross - basis.OpenFeesUsdt - closeFeeEst, 4, MidpointRounding.AwayFromZero);
        var holdH = Math.Max(0, (DateTime.UtcNow - basis.OpenedAtUtc).TotalHours);

        if (net < AutoCloseMinNetUsdt)
        {
            var omitKey = $"{session.Settings.LeadPortfolioId}|{venue}|{positionSide}|{symbol}";
            var now = DateTime.UtcNow;
            if (!_autoCloseOmitLogUtc.TryGetValue(omitKey, out var lastLog) || now - lastLog >= AutoCloseOmitLogEvery)
            {
                _autoCloseOmitLogUtc[omitKey] = now;
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] AUTO-CLOSE omitido {positionSide} {symbol}: " +
                    $"sin profit neto tras fees (net={Fmt(net)} USDT, hold={holdH:0.#}h/{maxHoldHours}h).",
                    symbol, "SELL", "live", qty, mark, null);
            }

            return;
        }

        if (venue == "Spot")
        {
            var fill = await spotExec.MarketSellAsync(symbol, qty, botId: null, ct);
            if (fill is null || fill.ExecutedQuantity <= 0m)
            {
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] AUTO-CLOSE Spot {symbol} falló: {spotExec.GetLastExecutionError()}",
                    symbol, "SELL", "live", qty, mark, null);
                return;
            }

            var (pnl, fees, result, feeEst) =
                ResolveClosePnl(isShort: false, fill.ExecutedQuantity, fill.AveragePrice, basis, fill);
            BookClear(session.OpenQty, session.SpotBasis, symbol);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredSells);
            PushHubEvent(session, "executed",
                FormatCloseMessage(session, "AUTO-CLOSE Spot", symbol, fill, pnl, fees, result, feeEst),
                symbol, "SELL", "live", fill.ExecutedQuantity, fill.AveragePrice, null,
                realizedPnlUsdt: pnl, feesUsdt: fees > 0m ? fees : null,
                feeIsEstimated: feeEst, pnlResult: result);
            return;
        }

        var futFill = await futExec.MarketPositionAsync(
            symbol,
            positionSide,
            open: false,
            quoteUsdtOrCloseQty: qty,
            quoteIsNotional: false,
            leverage: session.Settings.FuturesLeverage,
            ct);
        if (futFill is null || futFill.ExecutedQuantity <= 0m)
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] AUTO-CLOSE Futures {positionSide} {symbol} falló: {futExec.GetLastExecutionError()}",
                symbol, "SELL", "live", qty, mark, null);
            return;
        }

        var book = isShort ? session.OpenFutShort : session.OpenFutLong;
        var basisBook = isShort ? session.FutShortBasis : session.FutLongBasis;
        var (futPnl, futFees, futResult, futFeeEst) =
            ResolveClosePnl(isShort, futFill.ExecutedQuantity, futFill.AveragePrice, basis, futFill);
        BookClear(book, basisBook, symbol);
        PersistOpenPositions(session);
        Interlocked.Increment(ref session.MirroredSells);
        PushHubEvent(session, "executed",
            FormatCloseMessage(session, $"AUTO-CLOSE Futures {positionSide}", symbol, futFill, futPnl, futFees, futResult, futFeeEst),
            symbol, "SELL", "live", futFill.ExecutedQuantity, futFill.AveragePrice, null,
            realizedPnlUsdt: futPnl, feesUsdt: futFees > 0m ? futFees : null,
            feeIsEstimated: futFeeEst, pnlResult: futResult);
    }

    private async Task LoadHubConfigAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            var row = await db.CopyMirrorHubSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
            if (row is null)
            {
                row = new CopyMirrorHubSettings();
                db.CopyMirrorHubSettings.Add(row);
                await db.SaveChangesAsync(ct);
            }

            var parsedSlots = DeserializeSlots(row.SlotsJson);
            var loaded = NormalizeHub(new CopyMirrorHubConfig
            {
                Slots = parsedSlots ?? [],
                PoolSlots = row.PoolSlots,
                QuotePerTradeUsdt = row.QuotePerTradeUsdt,
                MaxHoldHours = row.MaxHoldHours
            });

            lock (_gate)
            {
                _hubConfig = loaded;
            }

            // Persist synthesized slots if DB still empty (migración N×quote → lista).
            if (string.IsNullOrWhiteSpace(row.SlotsJson))
            {
                await PersistHubConfigAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror load hub settings failed; using defaults.");
            lock (_gate)
            {
                _hubConfig = NormalizeHub(new CopyMirrorHubConfig());
            }
        }
    }

    private async Task PersistHubConfigAsync()
    {
        try
        {
            CopyMirrorHubConfig snap;
            lock (_gate)
            {
                snap = CloneHubUnlocked();
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.CopyMirrorHubSettings.FirstOrDefaultAsync(x => x.Id == 1);
            if (row is null)
            {
                row = new CopyMirrorHubSettings { Id = 1 };
                db.CopyMirrorHubSettings.Add(row);
            }

            row.PoolSlots = snap.PoolSlots;
            row.QuotePerTradeUsdt = snap.QuotePerTradeUsdt;
            row.SlotsJson = SerializeSlots(snap.Slots);
            row.MaxHoldHours = snap.MaxHoldHours;
            row.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror persist hub settings failed");
        }
    }

    private CopyMirrorHubConfig CloneHubUnlocked() =>
        new()
        {
            Slots = _hubConfig.Slots
                .Select(s => new CopyMirrorPoolSlotConfig { Id = s.Id, QuoteUsdt = s.QuoteUsdt })
                .ToList(),
            PoolSlots = _hubConfig.PoolSlots,
            QuotePerTradeUsdt = _hubConfig.QuotePerTradeUsdt,
            MaxHoldHours = _hubConfig.MaxHoldHours
        };

    private static CopyMirrorHubConfig NormalizeHub(CopyMirrorHubConfig c)
    {
        var hold = Math.Clamp(c.MaxHoldHours <= 0 ? 8 : c.MaxHoldHours, 2, 48);
        var defaultQuote = decimal.Round(
            Math.Clamp(c.QuotePerTradeUsdt <= 0 ? 30m : c.QuotePerTradeUsdt, 20m, 5000m),
            0,
            MidpointRounding.AwayFromZero);
        var slots = new List<CopyMirrorPoolSlotConfig>();
        if (c.Slots is { Count: > 0 })
        {
            var seen = new HashSet<Guid>();
            foreach (var s in c.Slots.Take(10))
            {
                var id = s.Id == Guid.Empty ? Guid.NewGuid() : s.Id;
                if (!seen.Add(id))
                {
                    id = Guid.NewGuid();
                    seen.Add(id);
                }

                var q = decimal.Round(
                    Math.Clamp(s.QuoteUsdt <= 0 ? defaultQuote : s.QuoteUsdt, 20m, 5000m),
                    0,
                    MidpointRounding.AwayFromZero);
                slots.Add(new CopyMirrorPoolSlotConfig { Id = id, QuoteUsdt = q });
            }
        }

        if (slots.Count == 0)
        {
            var n = Math.Clamp(c.PoolSlots <= 0 ? 3 : c.PoolSlots, 1, 10);
            for (var i = 0; i < n; i++)
            {
                slots.Add(new CopyMirrorPoolSlotConfig { Id = Guid.NewGuid(), QuoteUsdt = defaultQuote });
            }
        }

        return new CopyMirrorHubConfig
        {
            Slots = slots,
            PoolSlots = slots.Count,
            QuotePerTradeUsdt = slots[0].QuoteUsdt,
            MaxHoldHours = hold
        };
    }

    private static string SerializeSlots(IReadOnlyList<CopyMirrorPoolSlotConfig> slots) =>
        JsonSerializer.Serialize(
            slots.Select(s => new SlotJsonDto { Id = s.Id, QuoteUsdt = s.QuoteUsdt }).ToList());

    private static List<CopyMirrorPoolSlotConfig>? DeserializeSlots(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<SlotJsonDto>>(json);
            if (list is null || list.Count == 0)
            {
                return null;
            }

            return list
                .Select(s => new CopyMirrorPoolSlotConfig
                {
                    Id = s.Id == Guid.Empty ? Guid.NewGuid() : s.Id,
                    QuoteUsdt = s.QuoteUsdt
                })
                .ToList();
        }
        catch
        {
            return null;
        }
    }

    private sealed class SlotJsonDto
    {
        public Guid Id { get; set; }
        public decimal QuoteUsdt { get; set; }
    }

    private void RebuildBusySlotsUnlocked()
    {
        _busySlots.Clear();
        var known = _hubConfig.Slots.Select(s => s.Id).ToHashSet();
        var used = new HashSet<Guid>();
        var remapped = false;
        var bases = _sessions.Values
            .SelectMany(s => s.SpotBasis.Values
                .Concat(s.FutLongBasis.Values)
                .Concat(s.FutShortBasis.Values))
            .ToList();

        foreach (var b in bases)
        {
            var claimedAny = false;
            foreach (var slotId in EnumerateLotSlots(b).ToList())
            {
                if (known.Contains(slotId) && used.Add(slotId))
                {
                    _busySlots.Add(slotId);
                    claimedAny = true;
                }
            }

            if (claimedAny)
            {
                continue;
            }

            var next = _hubConfig.Slots.FirstOrDefault(s => !used.Contains(s.Id));
            if (next is null)
            {
                continue;
            }

            if (b.SlotId != next.Id)
            {
                b.SlotId = next.Id;
                remapped = true;
            }

            used.Add(next.Id);
            _busySlots.Add(next.Id);
        }

        if (remapped)
        {
            foreach (var session in _sessions.Values.Where(s => s.Settings.Enabled))
            {
                PersistOpenPositions(session);
            }
        }
    }

    private List<CopyMirrorPoolSlotStatus> SnapshotPoolSlotStatesUnlocked() =>
        _hubConfig.Slots
            .Select(s => new CopyMirrorPoolSlotStatus
            {
                Id = s.Id,
                QuoteUsdt = s.QuoteUsdt,
                Busy = _busySlots.Contains(s.Id)
            })
            .ToList();

    private List<CopyMirrorPoolLotStatus> SnapshotPoolLotsUnlocked()
    {
        var lots = new List<CopyMirrorPoolLotStatus>();
        foreach (var session in _sessions.Values.Where(s => s.Settings.Enabled))
        {
            void Add(string symbol, string side, string venue, decimal qty, LotBasis? b)
            {
                if (qty <= 0m || b is null)
                {
                    return;
                }

                lots.Add(new CopyMirrorPoolLotStatus
                {
                    LeadPortfolioId = session.Settings.LeadPortfolioId,
                    LeadNickname = session.Settings.LeadNickname,
                    Symbol = symbol,
                    PositionSide = side,
                    Venue = venue,
                    Qty = qty,
                    AvgEntry = b.AvgEntry,
                    OpenFeesUsdt = b.OpenFeesUsdt,
                    OpenedAtUtc = b.OpenedAtUtc == default ? DateTime.UtcNow : b.OpenedAtUtc,
                    SlotId = b.SlotId,
                    QuoteUsdt = EnumerateLotSlots(b).Sum(SlotQuoteUnlocked)
                });
            }

            foreach (var kv in session.OpenQty)
            {
                session.SpotBasis.TryGetValue(kv.Key, out var b);
                Add(kv.Key, "LONG", "Spot", kv.Value, b);
            }

            foreach (var kv in session.OpenFutLong)
            {
                session.FutLongBasis.TryGetValue(kv.Key, out var b);
                Add(kv.Key, "LONG", "Futures", kv.Value, b);
            }

            foreach (var kv in session.OpenFutShort)
            {
                session.FutShortBasis.TryGetValue(kv.Key, out var b);
                Add(kv.Key, "SHORT", "Futures", kv.Value, b);
            }
        }

        return lots.OrderBy(x => x.OpenedAtUtc).ToList();
    }

    private static string Trunc(string? value, int max)
    {
        var v = value ?? string.Empty;
        return v.Length <= max ? v : v[..max];
    }

    private static string? TruncNullable(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= max ? value : value[..max];
    }

    private static string DisplayName(MirrorSession s) =>
        string.IsNullOrWhiteSpace(s.Settings.LeadNickname)
            ? ShortId(s.Settings.LeadPortfolioId)
            : s.Settings.LeadNickname;

    private static string ShortId(string id) =>
        string.IsNullOrEmpty(id) ? "" : (id.Length <= 10 ? id : id[..6] + "…" + id[^4..]);

    private static bool IsBinanceBusy(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("busy", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("try again later", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("rate", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("418", StringComparison.OrdinalIgnoreCase);
    }

    private static CopyMirrorVenueMode ResolvePersistedVenue(CopyMirrorPersistedSession row)
    {
        if (Enum.IsDefined(typeof(CopyMirrorVenueMode), row.VenueMode) &&
            (row.VenueMode != 0 || !row.AllowFutures))
        {
            return (CopyMirrorVenueMode)row.VenueMode;
        }

        // Legacy: solo AllowFutures sin VenueMode real → Auto.
        return row.AllowFutures ? CopyMirrorVenueMode.Auto : CopyMirrorVenueMode.SpotOnly;
    }

    private static CopyMirrorSettings Normalize(CopyMirrorSettings s) => new()
    {
        Enabled = s.Enabled,
        DryRun = s.DryRun,
        LongOnly = s.LongOnly,
        VenueMode = Enum.IsDefined(typeof(CopyMirrorVenueMode), s.VenueMode)
            ? s.VenueMode
            : CopyMirrorVenueMode.Auto,
        FuturesLeverage = Math.Clamp(s.FuturesLeverage <= 0 ? 1 : s.FuturesLeverage, 1, 5),
        LeadPortfolioId = (s.LeadPortfolioId ?? string.Empty).Trim(),
        LeadNickname = (s.LeadNickname ?? string.Empty).Trim(),
        // Min 20: suelo Binance Futures; el ejecutor puede subir mas (p.ej. BTC min ~100).
        QuotePerTradeUsdt = Math.Clamp(s.QuotePerTradeUsdt <= 0 ? 30m : s.QuotePerTradeUsdt, 20m, 5000m),
        MaxOpenPositions = Math.Clamp(s.MaxOpenPositions <= 0 ? 3 : s.MaxOpenPositions, 1, 20),
        PollIntervalMs = Math.Clamp(s.PollIntervalMs <= 0 ? 3500 : s.PollIntervalMs, 2500, 30_000)
    };

    private static CopyMirrorSettings CloneSettings(CopyMirrorSettings s) => new()
    {
        Enabled = s.Enabled,
        DryRun = s.DryRun,
        LongOnly = s.LongOnly,
        VenueMode = s.VenueMode,
        FuturesLeverage = s.FuturesLeverage,
        LeadPortfolioId = s.LeadPortfolioId,
        LeadNickname = s.LeadNickname,
        QuotePerTradeUsdt = s.QuotePerTradeUsdt,
        MaxOpenPositions = s.MaxOpenPositions,
        PollIntervalMs = s.PollIntervalMs
    };

    private static string Fmt(decimal v) =>
        v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime? MaxNullable(IEnumerable<DateTime?> values)
    {
        DateTime? max = null;
        foreach (var v in values)
        {
            if (v is null)
            {
                continue;
            }

            if (max is null || v > max)
            {
                max = v;
            }
        }

        return max;
    }
}
