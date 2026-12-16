using Microsoft.EntityFrameworkCore;
using TradingBots.App.Data;

namespace TradingBots.App.Services.CopyMirror;

public sealed class CopyAnalyticsReport
{
    public string Source { get; init; } = "copy";
    public string Range { get; init; } = "30d";
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public int ClosedCount { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public int Breakeven { get; init; }
    public decimal WinRatePercent { get; init; }
    public decimal NetPnlUsdt { get; init; }
    public decimal FeesUsdt { get; init; }
    public decimal? ProfitFactor { get; init; }
    public decimal AvgWinUsdt { get; init; }
    public decimal AvgLossUsdt { get; init; }
    public decimal BestTradeUsdt { get; init; }
    public decimal WorstTradeUsdt { get; init; }
    public decimal MaxDrawdownUsdt { get; init; }
    public decimal TodayPnlUsdt { get; init; }
    public decimal MonthPnlUsdt { get; init; }
    public decimal YearPnlUsdt { get; init; }
    public int TodayClosed { get; init; }
    public int MonthClosed { get; init; }
    public int YearClosed { get; init; }
    public IReadOnlyList<CopyAnalyticsBucket> Daily { get; init; } = [];
    public IReadOnlyList<CopyAnalyticsBucket> Monthly { get; init; } = [];
    public IReadOnlyList<CopyAnalyticsBucket> Yearly { get; init; } = [];
    public IReadOnlyList<CopyAnalyticsGroup> ByLead { get; init; } = [];
    public IReadOnlyList<CopyAnalyticsGroup> BySymbol { get; init; } = [];
    public IReadOnlyList<CopyAnalyticsPoint> Equity { get; init; } = [];
}

public sealed class CopyAnalyticsBucket
{
    public string Label { get; init; } = string.Empty;
    public int ClosedCount { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public decimal NetPnlUsdt { get; init; }
    public decimal FeesUsdt { get; init; }
}

public sealed class CopyAnalyticsGroup
{
    public string Label { get; init; } = string.Empty;
    public int ClosedCount { get; init; }
    public int Wins { get; init; }
    public decimal NetPnlUsdt { get; init; }
    public decimal FeesUsdt { get; init; }
    public decimal WinRatePercent { get; init; }
}

public sealed class CopyAnalyticsPoint
{
    public DateTime Utc { get; init; }
    public decimal PnlUsdt { get; init; }
    public decimal EquityUsdt { get; init; }
}

public static class CopyMirrorAnalytics
{
    public static async Task<CopyAnalyticsReport> BuildAsync(
        AppDbContext db,
        string? range,
        string? source,
        CancellationToken ct = default)
    {
        var src = NormalizeSource(source);
        var (from, to, rangeKey) = ResolveRange(range);
        var now = DateTime.UtcNow;
        var today = now.Date;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var yearStart = new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var rows = await db.CopyMirrorEvents
            .AsNoTracking()
            .Where(x =>
                x.Action == "SELL" &&
                x.RealizedPnlUsdt != null &&
                (src == "all"
                    ? x.Kind == "executed" || x.Kind == "shadow"
                    : src == "shadow"
                        ? x.Kind == "shadow"
                        : x.Kind == "executed"))
            .Select(x => new CloseRow(
                x.Utc,
                x.LeadPortfolioId,
                x.LeadNickname,
                x.Symbol,
                x.RealizedPnlUsdt!.Value,
                x.FeesUsdt ?? 0m))
            .ToListAsync(ct);

        var horizon = rows.Where(x => x.Utc >= yearStart).ToList();
        var inRange = rows.Where(x => x.Utc >= from && x.Utc <= to).OrderBy(x => x.Utc).ToList();

        var wins = inRange.Where(x => x.Pnl > 0.005m).ToList();
        var losses = inRange.Where(x => x.Pnl < -0.005m).ToList();
        var breakeven = inRange.Count - wins.Count - losses.Count;
        var grossWin = wins.Sum(x => x.Pnl);
        var grossLoss = Math.Abs(losses.Sum(x => x.Pnl));
        decimal? pf = grossLoss <= 0m ? (grossWin > 0m ? null : 0m) : decimal.Round(grossWin / grossLoss, 2);

        var equity = new List<CopyAnalyticsPoint>();
        decimal running = 0m;
        decimal peak = 0m;
        decimal maxDd = 0m;
        foreach (var row in inRange)
        {
            running += row.Pnl;
            if (running > peak)
            {
                peak = running;
            }

            var dd = peak - running;
            if (dd > maxDd)
            {
                maxDd = dd;
            }

            equity.Add(new CopyAnalyticsPoint
            {
                Utc = row.Utc,
                PnlUsdt = decimal.Round(row.Pnl, 4),
                EquityUsdt = decimal.Round(running, 4)
            });
        }

        return new CopyAnalyticsReport
        {
            Source = src,
            Range = rangeKey,
            FromUtc = from,
            ToUtc = to,
            ClosedCount = inRange.Count,
            Wins = wins.Count,
            Losses = losses.Count,
            Breakeven = Math.Max(0, breakeven),
            WinRatePercent = inRange.Count == 0 ? 0m : decimal.Round(wins.Count * 100m / inRange.Count, 1),
            NetPnlUsdt = decimal.Round(inRange.Sum(x => x.Pnl), 4),
            FeesUsdt = decimal.Round(inRange.Sum(x => x.Fees), 4),
            ProfitFactor = pf,
            AvgWinUsdt = wins.Count == 0 ? 0m : decimal.Round(grossWin / wins.Count, 4),
            AvgLossUsdt = losses.Count == 0 ? 0m : decimal.Round(losses.Sum(x => x.Pnl) / losses.Count, 4),
            BestTradeUsdt = inRange.Count == 0 ? 0m : decimal.Round(inRange.Max(x => x.Pnl), 4),
            WorstTradeUsdt = inRange.Count == 0 ? 0m : decimal.Round(inRange.Min(x => x.Pnl), 4),
            MaxDrawdownUsdt = decimal.Round(maxDd, 4),
            TodayPnlUsdt = decimal.Round(horizon.Where(x => x.Utc >= today).Sum(x => x.Pnl), 4),
            MonthPnlUsdt = decimal.Round(horizon.Where(x => x.Utc >= monthStart).Sum(x => x.Pnl), 4),
            YearPnlUsdt = decimal.Round(horizon.Sum(x => x.Pnl), 4),
            TodayClosed = horizon.Count(x => x.Utc >= today),
            MonthClosed = horizon.Count(x => x.Utc >= monthStart),
            YearClosed = horizon.Count,
            Daily = BuildDaily(inRange, from, to),
            Monthly = BuildCalendar(inRange, x => x.Utc.ToString("yyyy-MM")),
            Yearly = BuildCalendar(inRange, x => x.Utc.ToString("yyyy")),
            ByLead = BuildGroups(inRange, x => string.IsNullOrWhiteSpace(x.Nick) ? ShortId(x.LeadId) : x.Nick),
            BySymbol = BuildGroups(inRange, x => string.IsNullOrWhiteSpace(x.Symbol) ? "—" : x.Symbol!),
            Equity = equity
        };
    }

    private static List<CopyAnalyticsBucket> BuildDaily(List<CloseRow> rows, DateTime from, DateTime to)
    {
        var byDay = rows.GroupBy(x => x.Utc.Date).ToDictionary(g => g.Key, g => g.ToList());
        var list = new List<CopyAnalyticsBucket>();
        var cursor = from.Date;
        var end = to.Date;
        var spanDays = (end - cursor).TotalDays;
        if (spanDays > 400)
        {
            cursor = end.AddDays(-400);
        }

        while (cursor <= end)
        {
            byDay.TryGetValue(cursor, out var day);
            day ??= [];
            list.Add(Bucket(cursor.ToString("dd/MM"), day));
            cursor = cursor.AddDays(1);
        }

        return list;
    }

    private static List<CopyAnalyticsBucket> BuildCalendar(List<CloseRow> rows, Func<CloseRow, string> key)
    {
        return rows
            .GroupBy(key)
            .OrderBy(g => g.Key)
            .Select(g => Bucket(g.Key, g.ToList()))
            .ToList();
    }

    private static CopyAnalyticsBucket Bucket(string label, List<CloseRow> rows) => new()
    {
        Label = label,
        ClosedCount = rows.Count,
        Wins = rows.Count(x => x.Pnl > 0.005m),
        Losses = rows.Count(x => x.Pnl < -0.005m),
        NetPnlUsdt = decimal.Round(rows.Sum(x => x.Pnl), 4),
        FeesUsdt = decimal.Round(rows.Sum(x => x.Fees), 4)
    };

    private static List<CopyAnalyticsGroup> BuildGroups(List<CloseRow> rows, Func<CloseRow, string> key) =>
        rows.GroupBy(key)
            .Select(g =>
            {
                var list = g.ToList();
                var wins = list.Count(x => x.Pnl > 0.005m);
                return new CopyAnalyticsGroup
                {
                    Label = g.Key,
                    ClosedCount = list.Count,
                    Wins = wins,
                    NetPnlUsdt = decimal.Round(list.Sum(x => x.Pnl), 4),
                    FeesUsdt = decimal.Round(list.Sum(x => x.Fees), 4),
                    WinRatePercent = list.Count == 0 ? 0m : decimal.Round(wins * 100m / list.Count, 1)
                };
            })
            .OrderByDescending(x => x.NetPnlUsdt)
            .ToList();

    private static string NormalizeSource(string? source)
    {
        var s = (source ?? "copy").Trim().ToLowerInvariant();
        return s is "shadow" or "all" ? s : "copy";
    }

    private static (DateTime From, DateTime To, string Key) ResolveRange(string? range)
    {
        var now = DateTime.UtcNow;
        var key = (range ?? "30d").Trim().ToLowerInvariant();
        var from = key switch
        {
            "7d" => now.Date.AddDays(-6),
            "90d" => now.Date.AddDays(-89),
            "ytd" => new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            "all" => DateTime.SpecifyKind(DateTime.UnixEpoch, DateTimeKind.Utc),
            _ => now.Date.AddDays(-29)
        };
        if (key is not ("7d" or "90d" or "ytd" or "all"))
        {
            key = "30d";
        }

        return (from, now, key);
    }

    private static string ShortId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "—";
        }

        return id.Length <= 10 ? id : $"{id[..6]}…{id[^4..]}";
    }

    private sealed record CloseRow(DateTime Utc, string LeadId, string Nick, string? Symbol, decimal Pnl, decimal Fees);
}
