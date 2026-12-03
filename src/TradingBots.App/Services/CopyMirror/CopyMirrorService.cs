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
    void Stop();
    void Stop(string leadPortfolioId);
    int GetRecommendedDelayMs();
    Task RestorePersistedSessionsAsync(CancellationToken ct = default);
    /// <summary>Traza persistida (memoria + DB). Filtra por lead opcional.</summary>
    IReadOnlyList<CopyMirrorEvent> GetEvents(string? leadPortfolioId = null, int take = 300);
    Task<IReadOnlyList<CopyLeadSummary>> GetLeaderboardAsync(
        string dataType = "PNL",
        string nickname = "",
        CancellationToken ct = default);
    Task<CopyLeadBoardResult> GetSpotCompatibleLeaderboardAsync(CancellationToken ct = default);
    Task PollOnceAsync(IServiceProvider scopedServices, CancellationToken ct = default);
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
    private const int EventCacheMax = 2500;
    private CopyLeadBoardResult? _spotBoardCache;
    private DateTime _spotBoardCacheUtc = DateTime.MinValue;
    private static readonly TimeSpan SpotBoardCacheTtl = TimeSpan.FromMinutes(12);
    private int _restored;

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

            return new CopyMirrorStatus
            {
                ActiveCount = sessions.Count,
                MaxConcurrent = CopyMirrorStatus.MaxConcurrentMirrors,
                Sessions = sessions,
                RecentEvents = SnapshotEvents(null, 120),
                RecentMovements = SnapshotEvents(null, 80)
                    .Where(e => e.IsMovement && e.Action is "BUY" or "SELL")
                    .ToList(),
                Settings = primary?.Settings ?? new CopyMirrorSettings(),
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
                OpenSpotQty = allOpen
            };
        }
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
        return SnapshotEvents(leadPortfolioId, take);
    }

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

            await LoadPersistedEventsAsync(ct);

            if (rows.Count > 0)
            {
                logger.LogInformation("CopyMirror restored {Count} persisted session(s) after restart.", rows.Count);
                PushHubEventStandalone(
                    "info",
                    $"Restaurados {rows.Count} mirror(s) persistidos tras reinicio/deploy.");
            }
            else
            {
                logger.LogInformation("CopyMirror restore: no active sessions; event trail loaded if present.");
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
                F = b?.OpenFeesUsdt ?? 0m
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
            if (e > 0m || f > 0m)
            {
                basis[item.Name] = new LotBasis { AvgEntry = e, OpenFeesUsdt = f };
            }
        }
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
        decimal openFeeUsdt)
    {
        if (fillQty <= 0m)
        {
            return;
        }

        book.AddOrUpdate(symbol, fillQty, (_, cur) => cur + fillQty);
        basis.AddOrUpdate(
            symbol,
            _ => new LotBasis { AvgEntry = fillPrice, OpenFeesUsdt = Math.Max(0m, openFeeUsdt) },
            (_, cur) =>
            {
                var total = book.TryGetValue(symbol, out var q) ? q : fillQty;
                var prev = Math.Max(0m, total - fillQty);
                var avg = prev > 0m && fillPrice > 0m && cur.AvgEntry > 0m
                    ? ((cur.AvgEntry * prev) + (fillPrice * fillQty)) / total
                    : (fillPrice > 0m ? fillPrice : cur.AvgEntry);
                return new LotBasis
                {
                    AvgEntry = avg,
                    OpenFeesUsdt = cur.OpenFeesUsdt + Math.Max(0m, openFeeUsdt)
                };
            });
    }

    private static void BookClear(
        ConcurrentDictionary<string, decimal> book,
        ConcurrentDictionary<string, LotBasis> basis,
        string symbol)
    {
        book.TryRemove(symbol, out _);
        basis.TryRemove(symbol, out _);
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
    }

    private sealed class OpenLotDto
    {
        public decimal Q { get; set; }
        public decimal E { get; set; }
        public decimal F { get; set; }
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

        var leadAction = string.Equals(order.Side, "BUY", StringComparison.OrdinalIgnoreCase) ? "BUY"
            : string.Equals(order.Side, "SELL", StringComparison.OrdinalIgnoreCase) ? "SELL"
            : order.Side;
        PushHubEvent(session, "detected",
            $"[{DisplayName(session)}] LEAD {leadAction} {order.PositionSide} {order.Symbol} qty={Fmt(order.ExecutedQty)} @ {Fmt(order.AvgPrice)}",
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

        if (!TryMapLeadIntent(order, settings, out var intent, out var skipReason))
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] {order.Symbol} omitido ({skipReason}).",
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

        if (intent.IsOpen &&
            !CanOpenNewPosition(session, order.Symbol, intent.PositionSide, venue.Value, settings, out var openSkip))
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] OPEN {order.Symbol} omitido: {openSkip}",
                order.Symbol, actionLabel, settings.DryRun ? "dryrun" : "live",
                null, order.AvgPrice, settings.QuotePerTradeUsdt, order.OrderTimeMs, detectDelayMs);
            return;
        }

        if (settings.DryRun)
        {
            if (intent.IsOpen)
            {
                Interlocked.Increment(ref session.MirroredBuys);
            }
            else
            {
                Interlocked.Increment(ref session.MirroredSells);
            }

            PushHubEvent(session, "dryrun",
                $"[{DisplayName(session)}] {(intent.IsOpen ? "ABRIR" : "CERRAR")} {intent.PositionSide} ({venueTag} dry-run) " +
                $"{order.Symbol} ~{Fmt(settings.QuotePerTradeUsdt)} USDT",
                order.Symbol, actionLabel, "dryrun", null, order.AvgPrice,
                intent.IsOpen ? settings.QuotePerTradeUsdt : null,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var execStart = DateTime.UtcNow;
        if (venue == MirrorVenue.Spot)
        {
            await ExecuteSpotAsync(session, order, settings, intent, spotExec, detectDelayMs, execStart, ct);
            return;
        }

        await ExecuteFuturesAsync(session, order, settings, intent, futExec, detectDelayMs, execStart, ct);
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

    /// <summary>
    /// Permite OPEN solo si no hay ya posicion en ese simbolo/lado
    /// y hay hueco bajo MaxOpenPositions.
    /// No refuerza (evita 16x30 USDT sobre el mismo short).
    /// </summary>
    private static bool CanOpenNewPosition(
        MirrorSession session,
        string symbol,
        string positionSide,
        MirrorVenue venue,
        CopyMirrorSettings settings,
        out string skipReason)
    {
        skipReason = string.Empty;
        var max = Math.Clamp(settings.MaxOpenPositions <= 0 ? 3 : settings.MaxOpenPositions, 1, 20);
        if (HasOpenLot(session, symbol, positionSide, venue))
        {
            skipReason =
                $"ya hay {positionSide} en {symbol}; no se refuerza " +
                $"(presupuesto: 1 entrada de {settings.QuotePerTradeUsdt:0.##} USDT por simbolo).";
            return false;
        }

        var openCount = CountOpenPositions(session);
        if (openCount >= max)
        {
            skipReason =
                $"max {max} posiciones abiertas ({openCount}). Esperando un cierre.";
            return false;
        }

        return true;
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
        CancellationToken ct)
    {
        if (intent.IsOpen)
        {
            var fill = await execution.MarketBuyAsync(order.Symbol, settings.QuotePerTradeUsdt, botId: null, ct);
            var execDelay = (int)(DateTime.UtcNow - execStart).TotalMilliseconds;
            if (fill is null)
            {
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] COMPRA Spot no ejecutada {order.Symbol}: {execution.GetLastExecutionError()}",
                    order.Symbol, "BUY", "live", null, null, settings.QuotePerTradeUsdt,
                    order.OrderTimeMs, detectDelayMs, execDelay);
                return;
            }

            BookOpen(session.OpenQty, session.SpotBasis, order.Symbol, fill.ExecutedQuantity, fill.AveragePrice, fill.CommissionUsdt);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredBuys);
            var openFeeNote = fill.CommissionUsdt > 0m
                ? $" fee={Fmt(fill.CommissionUsdt)}{(fill.FeeIsEstimated ? "~" : "")}"
                : string.Empty;
            PushHubEvent(session, "executed",
                $"[{DisplayName(session)}] COMPRA Spot {order.Symbol} qty={Fmt(fill.ExecutedQuantity)} @ {Fmt(fill.AveragePrice)}{openFeeNote}",
                order.Symbol, "BUY", "live", fill.ExecutedQuantity, fill.AveragePrice, settings.QuotePerTradeUsdt,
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
        CancellationToken ct)
    {
        var book = intent.PositionSide == "SHORT" ? session.OpenFutShort : session.OpenFutLong;
        var basisBook = intent.PositionSide == "SHORT" ? session.FutShortBasis : session.FutLongBasis;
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
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] OPEN {order.Symbol} omitido (bloqueado: {blockReason}).",
                order.Symbol, "BUY", "live", null, null, settings.QuotePerTradeUsdt,
                order.OrderTimeMs, detectDelayMs);
            return;
        }

        var fill = await execution.MarketPositionAsync(
            order.Symbol,
            intent.PositionSide,
            open: intent.IsOpen,
            quoteUsdtOrCloseQty: intent.IsOpen ? settings.QuotePerTradeUsdt : closeQty,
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
                session.BlockedFuturesSymbols[order.Symbol] = "TradFi agreement (-4411)";
                PushHubEvent(session, "info",
                    $"[{DisplayName(session)}] {order.Symbol} bloqueado: firma TradFi-Perps en Demo Binance. " +
                    $"No se reintentará. ({err})",
                    order.Symbol, action, "live", null, null, settings.QuotePerTradeUsdt,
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

            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] Futures {(intent.IsOpen ? "OPEN" : "CLOSE")} {intent.PositionSide} " +
                $"{order.Symbol} no ejecutada: {err}",
                order.Symbol, action, "live",
                intent.IsOpen ? null : closeQty, null,
                intent.IsOpen ? settings.QuotePerTradeUsdt : null,
                order.OrderTimeMs, detectDelayMs, execDelay);
            return;
        }

        // Evidencia: nunca registrar executed con qty=0.
        if (fill.ExecutedQuantity <= 0m)
        {
            PushHubEvent(session, "info",
                $"[{DisplayName(session)}] Futures {(intent.IsOpen ? "OPEN" : "CLOSE")} {intent.PositionSide} " +
                $"{order.Symbol} descartada: fill sin qty verificable.",
                order.Symbol, action, "live",
                intent.IsOpen ? null : closeQty, null,
                intent.IsOpen ? settings.QuotePerTradeUsdt : null,
                order.OrderTimeMs, detectDelayMs, execDelay);
            return;
        }

        if (intent.IsOpen)
        {
            BookOpen(book, basisBook, order.Symbol, fill.ExecutedQuantity, fill.AveragePrice, fill.CommissionUsdt);
            PersistOpenPositions(session);
            Interlocked.Increment(ref session.MirroredBuys);
            var openFeeNote = fill.CommissionUsdt > 0m
                ? $" fee={Fmt(fill.CommissionUsdt)}{(fill.FeeIsEstimated ? "~" : "")}"
                : string.Empty;
            PushHubEvent(session, "executed",
                $"[{DisplayName(session)}] OPEN Futures {intent.PositionSide} {order.Symbol} " +
                $"qty={Fmt(fill.ExecutedQuantity)} @ {Fmt(fill.AveragePrice)} x{settings.FuturesLeverage}{openFeeNote}",
                order.Symbol, "BUY", "live", fill.ExecutedQuantity, fill.AveragePrice, settings.QuotePerTradeUsdt,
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
        if (active.Count == 0)
        {
            return 3000;
        }

        var baseMs = active.Max(s => Math.Clamp(s.Settings.PollIntervalMs <= 0 ? 3500 : s.Settings.PollIntervalMs, 2500, 30_000));
        // Mas leads => mas delay base para no saturar Binance.
        baseMs += Math.Max(0, (active.Count - 1) * 800);
        var maxFail = active.Max(s => s.FailStreak);
        if (maxFail <= 0)
        {
            return Math.Min(45_000, baseMs);
        }

        var extra = Math.Min(40_000, (int)(1500 * Math.Pow(1.65, Math.Min(maxFail, 10))));
        return Math.Min(45_000, baseMs + extra);
    }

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
            OpenSpotQty = open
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
            logger.LogDebug(ex, "CopyMirror persist event failed");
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

            var mapped = rows.Select(r => new CopyMirrorEvent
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
            }).ToList();

            lock (_eventGate)
            {
                _eventCache.Clear();
                _eventCache.AddRange(mapped);
            }

            // Recargar cola en orden cronologico (viejo→nuevo) para Reverse() UI.
            while (_hubEvents.TryDequeue(out _))
            {
            }

            foreach (var ev in mapped.AsEnumerable().Reverse())
            {
                _hubEvents.Enqueue(ev);
            }

            logger.LogInformation("CopyMirror loaded {Count} persisted event(s).", mapped.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror load events from DB failed");
        }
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
