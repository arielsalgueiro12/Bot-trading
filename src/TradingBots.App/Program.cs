using System.Globalization;
using System.Net;
// Modo publico: JWT deshabilitado (descomentar para volver a exigir login en API).
// using System.Text;
// using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
// using Microsoft.IdentityModel.Tokens;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using TradingBots.App.Data;
using TradingBots.App.Components;
using TradingBots.App.Models;
using TradingBots.App.Services;
using TradingBots.App.Services.Strategies;
using TradingBots.App;

// En contenedores con bajo limite inotify (Render free), el reload de appsettings
// por FileSystemWatcher puede tumbar el proceso. Desactivado via
// DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false (Dockerfile/render.yaml).
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection(JwtSettings.SectionName));
builder.Services.Configure<AdminUserSettings>(builder.Configuration.GetSection(AdminUserSettings.SectionName));
var dbProvider = builder.Configuration["Database:Provider"] ?? Environment.GetEnvironmentVariable("DB_PROVIDER") ?? "SqlServer";
builder.Services.AddDbContext<AppDbContext>(options =>
{
    if (dbProvider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        var sqliteConnection = builder.Configuration.GetConnectionString("SqliteConnection") ?? "Data Source=tradingbots.db";
        options.UseSqlite(sqliteConnection);
    }
    else if (dbProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase) || dbProvider.Equals("PostgreSql", StringComparison.OrdinalIgnoreCase))
    {
        var postgresConnection = builder.Configuration.GetConnectionString("PostgresConnection");
        if (string.IsNullOrWhiteSpace(postgresConnection))
        {
            postgresConnection = Environment.GetEnvironmentVariable("DATABASE_URL");
        }
        if (string.IsNullOrWhiteSpace(postgresConnection))
        {
            postgresConnection = builder.Configuration.GetConnectionString("DefaultConnection");
        }
        if (string.IsNullOrWhiteSpace(postgresConnection))
        {
            throw new InvalidOperationException("Falta cadena de conexion Postgres.");
        }
        options.UseNpgsql(NormalizePostgresConnection(postgresConnection));
    }
    else
    {
        options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"));
    }
});
builder.Services.AddHttpClient<IBinanceMarketService, BinanceMarketService>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    .ConfigureHttpClient(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBotsApp/1.0");
    });
builder.Services.AddHttpClient<IBinanceTradeExecutionService, BinanceTradeExecutionService>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    .ConfigureHttpClient(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBotsApp/1.0");
    });
builder.Services.AddHttpClient<IBinanceFuturesExecutionService, BinanceFuturesExecutionService>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    .ConfigureHttpClient(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBotsApp/1.0");
    });
builder.Services.AddScoped<IBotService, BotService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<ClientAuthSession>();
builder.Services.AddScoped<UiLoadingState>();
builder.Services.AddScoped<IBinanceSettingsService, BinanceSettingsService>();
builder.Services.AddSingleton<ITradeMlService, TradeMlService>();
builder.Services.AddScoped<IMarketAdvisorService, MarketAdvisorService>();
builder.Services.AddScoped<IAutoTraderService, AutoTraderService>();
builder.Services.AddScoped<IBotSupervisorService, BotSupervisorService>();
builder.Services.AddScoped<IPortfolioRiskService, PortfolioRiskService>();
builder.Services.AddScoped<IControlAutotuneService, ControlAutotuneService>();
builder.Services.AddScoped<IMarketHistoryService, MarketHistoryService>();
builder.Services.AddScoped<IMarketStructureService, MarketStructureService>();
builder.Services.AddScoped<IBacktestService, BacktestService>();
builder.Services.AddSingleton<IBacktestGateService, BacktestGateService>();
builder.Services.AddHostedService<BacktestGateHostedService>();
builder.Services.AddScoped<IBotMaintenanceService, BotMaintenanceService>();
builder.Services.AddSingleton<IStrategySignalProvider, MomentumStrategySignal>();
builder.Services.AddSingleton<IStrategySignalProvider, PullbackStrategySignal>();
builder.Services.AddSingleton<IStrategySignalProvider, PullbackHtfStrategySignal>();
builder.Services.AddSingleton<IStrategySignalProvider, MeanReversionStrategySignal>();
builder.Services.AddSingleton<IStrategySignalRegistry, StrategySignalRegistry>();
builder.Services.AddSingleton<IRuntimeStatusService, RuntimeStatusService>();
builder.Services.AddHostedService<BotExecutionBackgroundService>();
builder.Services.AddHostedService<MarketHistoryBackgroundService>();
builder.Services.AddHttpClient<TradingBots.App.Services.CopyMirror.IBinanceCopyTradingLeadClient, TradingBots.App.Services.CopyMirror.BinanceCopyTradingLeadClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    .ConfigureHttpClient(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(20);
        client.BaseAddress = new Uri("https://www.binance.com/");
    });
builder.Services.AddSingleton<TradingBots.App.Services.CopyMirror.ICopyMirrorService, TradingBots.App.Services.CopyMirror.CopyMirrorService>();
builder.Services.AddHostedService<TradingBots.App.Services.CopyMirror.CopyMirrorHostedService>();

// --- Autenticacion JWT (comentada: app publica, ver PublicAppMode.Enabled) ---
// var jwtSettings = builder.Configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>() ?? new JwtSettings();
// var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SecretKey));
// builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//     .AddJwtBearer(options =>
//     {
//         options.TokenValidationParameters = new TokenValidationParameters
//         {
//             ValidateIssuer = true,
//             ValidateAudience = true,
//             ValidateLifetime = true,
//             ValidateIssuerSigningKey = true,
//             ValidIssuer = jwtSettings.Issuer,
//             ValidAudience = jwtSettings.Audience,
//             IssuerSigningKey = key
//         };
//     });
// builder.Services.AddAuthorization();

static string NormalizePostgresConnection(string raw)
{
    if (string.IsNullOrWhiteSpace(raw))
    {
        throw new InvalidOperationException("Cadena Postgres vacia.");
    }

    if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
        raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(raw);
        var userInfo = uri.UserInfo.Split(':', 2, StringSplitOptions.None);
        var username = Uri.UnescapeDataString(userInfo[0]);
        var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
        var database = uri.AbsolutePath.Trim('/');
        var sslMode = "Require";
        if (!string.IsNullOrWhiteSpace(uri.Query))
        {
            var pairs = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var pair in pairs)
            {
                var kv = pair.Split('=', 2, StringSplitOptions.None);
                if (kv.Length == 2 && kv[0].Equals("sslmode", StringComparison.OrdinalIgnoreCase))
                {
                    sslMode = Uri.UnescapeDataString(kv[1]);
                    break;
                }
            }
        }
        var port = uri.Port > 0 ? uri.Port : 5432;
        return $"Host={uri.Host};Port={port};Database={database};Username={username};Password={password};SSL Mode={sslMode};Trust Server Certificate=true";
    }

    return raw;
}

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAntiforgery();
// app.UseAuthentication();
// app.UseAuthorization();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    if (db.Database.IsSqlServer())
    {
        await db.Database.ExecuteSqlRawAsync("""
        IF OBJECT_ID(N'[BinanceSettings]', N'U') IS NULL
        BEGIN
            CREATE TABLE [BinanceSettings](
                [Id] int NOT NULL PRIMARY KEY,
                [IsEnabled] bit NOT NULL,
                [Environment] int NOT NULL,
                [ApiKey] nvarchar(300) NOT NULL,
                [ApiSecret] nvarchar(300) NOT NULL,
                [UpdatedAtUtc] datetime2 NOT NULL
            );
        END
        """);
    await db.Database.ExecuteSqlRawAsync("""
        IF OBJECT_ID(N'[InvestmentSuggestions]', N'U') IS NULL
        BEGIN
            CREATE TABLE [InvestmentSuggestions](
                [Id] uniqueidentifier NOT NULL PRIMARY KEY,
                [Symbol] nvarchar(30) NOT NULL,
                [Signal] nvarchar(10) NOT NULL,
                [Score] decimal(10,4) NOT NULL,
                [PriceChangePercent24h] decimal(10,4) NOT NULL,
                [Rationale] nvarchar(500) NOT NULL,
                [CreatedAtUtc] datetime2 NOT NULL
            );
            CREATE INDEX [IX_InvestmentSuggestions_CreatedAtUtc] ON [InvestmentSuggestions]([CreatedAtUtc]);
        END
        """);
    await db.Database.ExecuteSqlRawAsync("""
        IF OBJECT_ID(N'[OrderAuditEvents]', N'U') IS NULL
        BEGIN
            CREATE TABLE [OrderAuditEvents](
                [Id] uniqueidentifier NOT NULL PRIMARY KEY,
                [BotId] uniqueidentifier NULL,
                [Symbol] nvarchar(30) NOT NULL,
                [Side] nvarchar(10) NOT NULL,
                [Stage] nvarchar(30) NOT NULL,
                [Status] nvarchar(20) NOT NULL,
                [Message] nvarchar(600) NOT NULL,
                [RequestedQuoteQty] decimal(18,8) NOT NULL,
                [RequestedBaseQty] decimal(18,8) NOT NULL,
                [ExecutedQty] decimal(18,8) NOT NULL,
                [ExecutedPrice] decimal(18,8) NOT NULL,
                [LatencyMs] int NOT NULL,
                [IsLive] bit NOT NULL,
                [CreatedAtUtc] datetime2 NOT NULL
            );
            CREATE INDEX [IX_OrderAuditEvents_CreatedAtUtc] ON [OrderAuditEvents]([CreatedAtUtc]);
            CREATE INDEX [IX_OrderAuditEvents_BotId_CreatedAtUtc] ON [OrderAuditEvents]([BotId],[CreatedAtUtc]);
        END
        """);
    await db.Database.ExecuteSqlRawAsync("""
        IF COL_LENGTH('Bots', 'IsAutoManaged') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [IsAutoManaged] bit NOT NULL CONSTRAINT DF_Bots_IsAutoManaged DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'AutoScaleReferencePnlUsdt') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [AutoScaleReferencePnlUsdt] decimal(18,2) NOT NULL CONSTRAINT DF_Bots_AutoScaleReferencePnlUsdt DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'StrategyType') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [StrategyType] int NOT NULL CONSTRAINT DF_Bots_StrategyType DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'PositionQuantity') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [PositionQuantity] decimal(18,8) NOT NULL CONSTRAINT DF_Bots_PositionQuantity DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'AverageEntryPrice') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [AverageEntryPrice] decimal(18,8) NOT NULL CONSTRAINT DF_Bots_AverageEntryPrice DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'PositionSymbol') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [PositionSymbol] nvarchar(30) NOT NULL CONSTRAINT DF_Bots_PositionSymbol DEFAULT('');
        END
        IF COL_LENGTH('Bots', 'MaxConsecutiveLossTrades') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [MaxConsecutiveLossTrades] int NOT NULL CONSTRAINT DF_Bots_MaxConsecutiveLossTrades DEFAULT(5);
        END
        IF COL_LENGTH('Bots', 'ConsecutiveLossTrades') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [ConsecutiveLossTrades] int NOT NULL CONSTRAINT DF_Bots_ConsecutiveLossTrades DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'MaxExposurePercent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [MaxExposurePercent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_MaxExposurePercent DEFAULT(100);
        END
        IF COL_LENGTH('Bots', 'CooldownMinutesAfterLoss') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [CooldownMinutesAfterLoss] int NOT NULL CONSTRAINT DF_Bots_CooldownMinutesAfterLoss DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'CooldownUntilUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [CooldownUntilUtc] datetime2 NULL;
        END
        IF COL_LENGTH('Bots', 'CooldownSymbol') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [CooldownSymbol] nvarchar(30) NOT NULL CONSTRAINT DF_Bots_CooldownSymbol DEFAULT('');
        END
        IF COL_LENGTH('Bots', 'LastExecutionError') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [LastExecutionError] nvarchar(500) NOT NULL CONSTRAINT DF_Bots_LastExecutionError DEFAULT('');
        END
        IF COL_LENGTH('Bots', 'TakeProfit1Percent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TakeProfit1Percent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_TakeProfit1Percent DEFAULT(1.5);
        END
        IF COL_LENGTH('Bots', 'TakeProfit1SellPercent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TakeProfit1SellPercent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_TakeProfit1SellPercent DEFAULT(50);
        END
        IF COL_LENGTH('Bots', 'TakeProfit2Percent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TakeProfit2Percent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_TakeProfit2Percent DEFAULT(3);
        END
        IF COL_LENGTH('Bots', 'TrailingActivationPercent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TrailingActivationPercent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_TrailingActivationPercent DEFAULT(1.2);
        END
        IF COL_LENGTH('Bots', 'TrailingStopPercent') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TrailingStopPercent] decimal(10,4) NOT NULL CONSTRAINT DF_Bots_TrailingStopPercent DEFAULT(0.8);
        END
        IF COL_LENGTH('Bots', 'MaxHoldingMinutes') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [MaxHoldingMinutes] int NOT NULL CONSTRAINT DF_Bots_MaxHoldingMinutes DEFAULT(180);
        END
        IF COL_LENGTH('Bots', 'PositionOpenedAtUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [PositionOpenedAtUtc] datetime2 NULL;
        END
        IF COL_LENGTH('Bots', 'PeakPriceSinceEntry') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [PeakPriceSinceEntry] decimal(18,8) NOT NULL CONSTRAINT DF_Bots_PeakPriceSinceEntry DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'TakeProfit1Taken') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [TakeProfit1Taken] bit NOT NULL CONSTRAINT DF_Bots_TakeProfit1Taken DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'RollingExpectancyUsdt') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [RollingExpectancyUsdt] decimal(18,4) NOT NULL CONSTRAINT DF_Bots_RollingExpectancyUsdt DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'NegativeEdgeCycles') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [NegativeEdgeCycles] int NOT NULL CONSTRAINT DF_Bots_NegativeEdgeCycles DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'LastAutoScaleUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [LastAutoScaleUtc] datetime2 NULL;
        END
        IF COL_LENGTH('Bots', 'LastRiskAdjustmentUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [LastRiskAdjustmentUtc] datetime2 NULL;
        END
        IF COL_LENGTH('Bots', 'OutOfTopCycles') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [OutOfTopCycles] int NOT NULL CONSTRAINT DF_Bots_OutOfTopCycles DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'MlRoundTripRealizedUsdt') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [MlRoundTripRealizedUsdt] decimal(18,4) NOT NULL CONSTRAINT DF_Bots_MlRoundTripRealizedUsdt DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'LastRunningStartedAtUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [LastRunningStartedAtUtc] datetime2 NULL;
        END
        IF COL_LENGTH('Bots', 'AutoResumeBlocked') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [AutoResumeBlocked] bit NOT NULL CONSTRAINT DF_Bots_AutoResumeBlocked DEFAULT(0);
        END
        IF COL_LENGTH('Bots', 'CreatedAtUtc') IS NULL
        BEGIN
            ALTER TABLE [Bots] ADD [CreatedAtUtc] datetime2 NOT NULL CONSTRAINT DF_Bots_CreatedAtUtc DEFAULT(GETUTCDATE());
        END
        IF COL_LENGTH('InvestmentSuggestions', 'SuggestedStrategy') IS NULL
        BEGIN
            ALTER TABLE [InvestmentSuggestions] ADD [SuggestedStrategy] int NOT NULL CONSTRAINT DF_InvestmentSuggestions_SuggestedStrategy DEFAULT(0);
        END
        IF COL_LENGTH('BinanceSettings', 'ExecutionMode') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [ExecutionMode] int NOT NULL CONSTRAINT DF_BinanceSettings_ExecutionMode DEFAULT(0);
        END
        IF COL_LENGTH('BinanceSettings', 'LiveSafetyConfirmed') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [LiveSafetyConfirmed] bit NOT NULL CONSTRAINT DF_BinanceSettings_LiveSafetyConfirmed DEFAULT(0);
        END
        IF COL_LENGTH('BinanceSettings', 'LiveEnabledByChecklist') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [LiveEnabledByChecklist] bit NOT NULL CONSTRAINT DF_BinanceSettings_LiveEnabledByChecklist DEFAULT(0);
        END
        IF COL_LENGTH('BinanceSettings', 'GlobalKillSwitch') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [GlobalKillSwitch] bit NOT NULL CONSTRAINT DF_BinanceSettings_GlobalKillSwitch DEFAULT(1);
        END
        IF COL_LENGTH('BinanceSettings', 'MaxAutoBots') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MaxAutoBots] int NOT NULL CONSTRAINT DF_BinanceSettings_MaxAutoBots DEFAULT(10);
        END
        IF COL_LENGTH('BinanceSettings', 'AutoControlTuningEnabled') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [AutoControlTuningEnabled] bit NOT NULL CONSTRAINT DF_BinanceSettings_AutoControlTuningEnabled DEFAULT(1);
        END
        IF COL_LENGTH('BinanceSettings', 'SupervisorInactiveMinutes') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [SupervisorInactiveMinutes] int NOT NULL CONSTRAINT DF_BinanceSettings_SupervisorInactiveMinutes DEFAULT(180);
        END
        IF COL_LENGTH('BinanceSettings', 'RebalanceOutOfTopCycles') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [RebalanceOutOfTopCycles] int NOT NULL CONSTRAINT DF_BinanceSettings_RebalanceOutOfTopCycles DEFAULT(3);
        END
        IF COL_LENGTH('BinanceSettings', 'MinActiveBeforePauseMinutes') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MinActiveBeforePauseMinutes] int NOT NULL CONSTRAINT DF_BinanceSettings_MinActiveBeforePauseMinutes DEFAULT(20);
        END
        IF COL_LENGTH('BinanceSettings', 'MinStoppedBeforeReactivateMinutes') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MinStoppedBeforeReactivateMinutes] int NOT NULL CONSTRAINT DF_BinanceSettings_MinStoppedBeforeReactivateMinutes DEFAULT(5);
        END
        IF COL_LENGTH('BinanceSettings', 'LastAutoControlTuneUtc') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [LastAutoControlTuneUtc] datetime2 NULL;
        END
        IF COL_LENGTH('BinanceSettings', 'MlEnabled') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MlEnabled] bit NOT NULL CONSTRAINT DF_BinanceSettings_MlEnabled DEFAULT(0);
        END
        IF COL_LENGTH('BinanceSettings', 'MlShadowMode') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MlShadowMode] bit NOT NULL CONSTRAINT DF_BinanceSettings_MlShadowMode DEFAULT(1);
        END
        IF COL_LENGTH('BinanceSettings', 'MlMinWinProbability') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MlMinWinProbability] decimal(10,4) NOT NULL CONSTRAINT DF_BinanceSettings_MlMinWinProbability DEFAULT(0.55);
        END
        IF COL_LENGTH('BinanceSettings', 'MlMinSamples') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MlMinSamples] int NOT NULL CONSTRAINT DF_BinanceSettings_MlMinSamples DEFAULT(80);
        END
        IF COL_LENGTH('BinanceSettings', 'MinStoppedAfterRiskStopMinutes') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MinStoppedAfterRiskStopMinutes] int NOT NULL CONSTRAINT DF_BinanceSettings_MinStoppedAfterRiskStopMinutes DEFAULT(45);
        END
        IF COL_LENGTH('BinanceSettings', 'GlobalMaxDailyLossUsdt') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [GlobalMaxDailyLossUsdt] decimal(18,2) NOT NULL CONSTRAINT DF_BinanceSettings_GlobalMaxDailyLossUsdt DEFAULT(15);
        END
        IF COL_LENGTH('BinanceSettings', 'BtcCrashGatePercent') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [BtcCrashGatePercent] decimal(10,4) NOT NULL CONSTRAINT DF_BinanceSettings_BtcCrashGatePercent DEFAULT(3);
        END
        IF COL_LENGTH('BinanceSettings', 'MaxConcurrentAltPositions') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [MaxConcurrentAltPositions] int NOT NULL CONSTRAINT DF_BinanceSettings_MaxConcurrentAltPositions DEFAULT(4);
        END
        IF COL_LENGTH('BinanceSettings', 'NeverTradedStopHours') IS NULL
        BEGIN
            ALTER TABLE [BinanceSettings] ADD [NeverTradedStopHours] int NOT NULL CONSTRAINT DF_BinanceSettings_NeverTradedStopHours DEFAULT(36);
        END
        IF COL_LENGTH('MlTradeObservations', 'IsShadow') IS NULL
        BEGIN
            ALTER TABLE [MlTradeObservations] ADD [IsShadow] bit NOT NULL CONSTRAINT DF_MlTradeObservations_IsShadow DEFAULT(0);
        END
        IF COL_LENGTH('MlTradeObservations', 'RejectReason') IS NULL
        BEGIN
            ALTER TABLE [MlTradeObservations] ADD [RejectReason] nvarchar(200) NULL;
        END
        IF OBJECT_ID(N'[MlTradeObservations]', N'U') IS NULL
        BEGIN
            CREATE TABLE [MlTradeObservations](
                [Id] uniqueidentifier NOT NULL PRIMARY KEY,
                [BotId] uniqueidentifier NOT NULL,
                [Symbol] nvarchar(30) NOT NULL,
                [StrategyType] int NOT NULL,
                [EntryAtUtc] datetime2 NOT NULL,
                [EntryPrice] decimal(18,8) NOT NULL,
                [PredictedWinProbability] decimal(10,6) NOT NULL,
                [EmaGapPct] decimal(10,6) NOT NULL,
                [Rsi14] decimal(10,6) NOT NULL,
                [MacdHistogram] decimal(18,8) NOT NULL,
                [RelativeVolume] decimal(10,6) NOT NULL,
                [PriceChangePercent24h] decimal(10,6) NOT NULL,
                [QuoteVolume24h] decimal(18,2) NOT NULL,
                [ClosedAtUtc] datetime2 NULL,
                [RealizedPnlUsdt] decimal(18,4) NULL,
                [IsWin] bit NULL
            );
            CREATE INDEX [IX_MlTradeObservations_BotId_Symbol_EntryAtUtc] ON [MlTradeObservations]([BotId],[Symbol],[EntryAtUtc]);
            CREATE INDEX [IX_MlTradeObservations_ClosedAtUtc] ON [MlTradeObservations]([ClosedAtUtc]);
        END
        IF OBJECT_ID(N'[MarketCandles]', N'U') IS NULL
        BEGIN
            CREATE TABLE [MarketCandles](
                [Id] bigint NOT NULL IDENTITY(1,1) PRIMARY KEY,
                [Symbol] nvarchar(30) NOT NULL,
                [Interval] nvarchar(10) NOT NULL,
                [OpenTimeUtc] datetime2 NOT NULL,
                [Open] decimal(18,8) NOT NULL,
                [High] decimal(18,8) NOT NULL,
                [Low] decimal(18,8) NOT NULL,
                [Close] decimal(18,8) NOT NULL,
                [QuoteVolume] decimal(18,2) NOT NULL
            );
            CREATE UNIQUE INDEX [IX_MarketCandles_Symbol_Interval_OpenTimeUtc] ON [MarketCandles]([Symbol],[Interval],[OpenTimeUtc]);
        END
        """);
    }

    if (db.Database.IsNpgsql())
    {
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "MinStoppedAfterRiskStopMinutes" integer NOT NULL DEFAULT 45;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "GlobalMaxDailyLossUsdt" numeric(18,2) NOT NULL DEFAULT 15;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "BtcCrashGatePercent" numeric(10,4) NOT NULL DEFAULT 3;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "MaxConcurrentAltPositions" integer NOT NULL DEFAULT 4;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "NeverTradedStopHours" integer NOT NULL DEFAULT 36;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "FuturesApiKey" varchar(300) NOT NULL DEFAULT '';""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "BinanceSettings" ADD COLUMN IF NOT EXISTS "FuturesApiSecret" varchar(300) NOT NULL DEFAULT '';""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "MlTradeObservations" ADD COLUMN IF NOT EXISTS "IsShadow" boolean NOT NULL DEFAULT FALSE;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "MlTradeObservations" ADD COLUMN IF NOT EXISTS "RejectReason" varchar(200) NULL;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Bots" ADD COLUMN IF NOT EXISTS "MlRoundTripRealizedUsdt" numeric(18,4) NOT NULL DEFAULT 0;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "MlTradeObservations" ALTER COLUMN "IsWin" DROP NOT NULL;""");
        await db.Database.ExecuteSqlRawAsync(
            """UPDATE "MlTradeObservations" SET "IsWin" = NULL WHERE "ClosedAtUtc" IS NULL;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Bots" ADD COLUMN IF NOT EXISTS "LastRunningStartedAtUtc" timestamp with time zone NULL;""");
        await db.Database.ExecuteSqlRawAsync(
            """UPDATE "Bots" SET "LastRunningStartedAtUtc" = "UpdatedAtUtc" WHERE "State" = 1 AND "LastRunningStartedAtUtc" IS NULL;""");
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Bots" ADD COLUMN IF NOT EXISTS "AutoResumeBlocked" boolean NOT NULL DEFAULT FALSE;""");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MarketCandles"(
                "Id" bigserial PRIMARY KEY,
                "Symbol" varchar(30) NOT NULL,
                "Interval" varchar(10) NOT NULL,
                "OpenTimeUtc" timestamp with time zone NOT NULL,
                "Open" numeric(18,8) NOT NULL,
                "High" numeric(18,8) NOT NULL,
                "Low" numeric(18,8) NOT NULL,
                "Close" numeric(18,8) NOT NULL,
                "QuoteVolume" numeric(18,2) NOT NULL
            );
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_MarketCandles_Symbol_Interval_OpenTimeUtc"
            ON "MarketCandles"("Symbol","Interval","OpenTimeUtc");
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "CopyMirrorSessions"(
                "LeadPortfolioId" varchar(40) PRIMARY KEY,
                "LeadNickname" varchar(120) NOT NULL DEFAULT '',
                "Enabled" boolean NOT NULL DEFAULT FALSE,
                "DryRun" boolean NOT NULL DEFAULT TRUE,
                "LongOnly" boolean NOT NULL DEFAULT TRUE,
                "QuotePerTradeUsdt" numeric(18,2) NOT NULL DEFAULT 15,
                "PollIntervalMs" integer NOT NULL DEFAULT 3500,
                "UpdatedAtUtc" timestamp with time zone NOT NULL
            );
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_CopyMirrorSessions_Enabled"
            ON "CopyMirrorSessions"("Enabled");
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "AllowFutures" boolean NOT NULL DEFAULT FALSE;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "FuturesLeverage" integer NOT NULL DEFAULT 1;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "VenueMode" integer NOT NULL DEFAULT 0;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "OpenPositionsJson" text NOT NULL DEFAULT '';
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "MaxOpenPositions" integer NOT NULL DEFAULT 3;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "MirroredBuys" integer NOT NULL DEFAULT 0;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorSessions" ADD COLUMN IF NOT EXISTS "MirroredSells" integer NOT NULL DEFAULT 0;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "CopyMirrorEvents"(
                "Id" bigserial PRIMARY KEY,
                "Utc" timestamp with time zone NOT NULL,
                "Kind" varchar(24) NOT NULL DEFAULT 'info',
                "Message" varchar(2000) NOT NULL DEFAULT '',
                "LeadPortfolioId" varchar(40) NOT NULL DEFAULT '',
                "LeadNickname" varchar(120) NOT NULL DEFAULT '',
                "Symbol" varchar(32) NULL,
                "Action" varchar(16) NULL,
                "Mode" varchar(16) NULL,
                "Qty" numeric(18,8) NULL,
                "Price" numeric(18,8) NULL,
                "QuoteUsdt" numeric(18,2) NULL,
                "LeadOrderTimeMs" bigint NULL,
                "DetectDelayMs" integer NULL,
                "ExecDelayMs" integer NULL
            );
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_CopyMirrorEvents_Utc" ON "CopyMirrorEvents"("Utc");
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_CopyMirrorEvents_Lead_Utc"
            ON "CopyMirrorEvents"("LeadPortfolioId", "Utc");
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorEvents" ADD COLUMN IF NOT EXISTS "RealizedPnlUsdt" numeric(18,8) NULL;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorEvents" ADD COLUMN IF NOT EXISTS "FeesUsdt" numeric(18,8) NULL;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorEvents" ADD COLUMN IF NOT EXISTS "FeeIsEstimated" boolean NOT NULL DEFAULT false;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorEvents" ADD COLUMN IF NOT EXISTS "PnlResult" varchar(16) NULL;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "CopyMirrorHubSettings"(
                "Id" integer PRIMARY KEY,
                "PoolSlots" integer NOT NULL DEFAULT 3,
                "QuotePerTradeUsdt" numeric(18,2) NOT NULL DEFAULT 30,
                "SlotsJson" text NOT NULL DEFAULT '',
                "MaxHoldHours" integer NOT NULL DEFAULT 8,
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT NOW()
            );
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorHubSettings" ADD COLUMN IF NOT EXISTS "SlotsJson" text NOT NULL DEFAULT '';
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "CopyMirrorHubSettings" ("Id", "PoolSlots", "QuotePerTradeUsdt", "SlotsJson", "MaxHoldHours", "UpdatedAtUtc")
            VALUES (1, 3, 30, '', 8, NOW())
            ON CONFLICT ("Id") DO NOTHING;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "CopyMirrorWatchlist"(
                "LeadPortfolioId" varchar(40) PRIMARY KEY,
                "Nickname" varchar(120) NOT NULL DEFAULT '',
                "Notes" varchar(500) NOT NULL DEFAULT '',
                "Priority" integer NOT NULL DEFAULT 100,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT NOW(),
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT NOW()
            );
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_CopyMirrorWatchlist_Priority"
            ON "CopyMirrorWatchlist"("Priority");
            """);
    }

    if (db.Database.IsSqlite())
    {
        foreach (var sql in new[]
                 {
                     """ALTER TABLE BinanceSettings ADD COLUMN MinStoppedAfterRiskStopMinutes INTEGER NOT NULL DEFAULT 45;""",
                     """ALTER TABLE BinanceSettings ADD COLUMN GlobalMaxDailyLossUsdt REAL NOT NULL DEFAULT 15;""",
                     """ALTER TABLE BinanceSettings ADD COLUMN BtcCrashGatePercent REAL NOT NULL DEFAULT 3;""",
                     """ALTER TABLE BinanceSettings ADD COLUMN MaxConcurrentAltPositions INTEGER NOT NULL DEFAULT 4;""",
                     """ALTER TABLE BinanceSettings ADD COLUMN NeverTradedStopHours INTEGER NOT NULL DEFAULT 36;""",
                     """ALTER TABLE BinanceSettings ADD COLUMN FuturesApiKey TEXT NOT NULL DEFAULT '';""",
                     """ALTER TABLE BinanceSettings ADD COLUMN FuturesApiSecret TEXT NOT NULL DEFAULT '';""",
                     """ALTER TABLE MlTradeObservations ADD COLUMN IsShadow INTEGER NOT NULL DEFAULT 0;""",
                     """ALTER TABLE MlTradeObservations ADD COLUMN RejectReason TEXT NULL;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN AllowFutures INTEGER NOT NULL DEFAULT 0;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN FuturesLeverage INTEGER NOT NULL DEFAULT 1;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN VenueMode INTEGER NOT NULL DEFAULT 0;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN OpenPositionsJson TEXT NOT NULL DEFAULT '';""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN MaxOpenPositions INTEGER NOT NULL DEFAULT 3;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN MirroredBuys INTEGER NOT NULL DEFAULT 0;""",
                     """ALTER TABLE CopyMirrorSessions ADD COLUMN MirroredSells INTEGER NOT NULL DEFAULT 0;"""
                 })
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql);
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
            }
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS CopyMirrorEvents(
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Utc TEXT NOT NULL,
                    Kind TEXT NOT NULL DEFAULT 'info',
                    Message TEXT NOT NULL DEFAULT '',
                    LeadPortfolioId TEXT NOT NULL DEFAULT '',
                    LeadNickname TEXT NOT NULL DEFAULT '',
                    Symbol TEXT NULL,
                    Action TEXT NULL,
                    Mode TEXT NULL,
                    Qty REAL NULL,
                    Price REAL NULL,
                    QuoteUsdt REAL NULL,
                    LeadOrderTimeMs INTEGER NULL,
                    DetectDelayMs INTEGER NULL,
                    ExecDelayMs INTEGER NULL,
                    RealizedPnlUsdt REAL NULL,
                    FeesUsdt REAL NULL,
                    FeeIsEstimated INTEGER NOT NULL DEFAULT 0,
                    PnlResult TEXT NULL
                );
                """);
        }
        catch (SqliteException)
        {
        }

        foreach (var sql in new[]
                 {
                     """ALTER TABLE CopyMirrorEvents ADD COLUMN RealizedPnlUsdt REAL NULL;""",
                     """ALTER TABLE CopyMirrorEvents ADD COLUMN FeesUsdt REAL NULL;""",
                     """ALTER TABLE CopyMirrorEvents ADD COLUMN FeeIsEstimated INTEGER NOT NULL DEFAULT 0;""",
                     """ALTER TABLE CopyMirrorEvents ADD COLUMN PnlResult TEXT NULL;"""
                 })
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql);
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
            }
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS CopyMirrorHubSettings(
                    Id INTEGER PRIMARY KEY,
                    PoolSlots INTEGER NOT NULL DEFAULT 3,
                    QuotePerTradeUsdt REAL NOT NULL DEFAULT 30,
                    SlotsJson TEXT NOT NULL DEFAULT '',
                    MaxHoldHours INTEGER NOT NULL DEFAULT 8,
                    UpdatedAtUtc TEXT NOT NULL
                );
                """);
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT OR IGNORE INTO CopyMirrorHubSettings (Id, PoolSlots, QuotePerTradeUsdt, SlotsJson, MaxHoldHours, UpdatedAtUtc)
                VALUES (1, 3, 30, '', 8, datetime('now'));
                """);
        }
        catch (SqliteException)
        {
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE CopyMirrorHubSettings ADD COLUMN SlotsJson TEXT NOT NULL DEFAULT '';""");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS CopyMirrorWatchlist(
                    LeadPortfolioId TEXT PRIMARY KEY,
                    Nickname TEXT NOT NULL DEFAULT '',
                    Notes TEXT NOT NULL DEFAULT '',
                    Priority INTEGER NOT NULL DEFAULT 100,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );
                """);
        }
        catch (SqliteException)
        {
        }
    }

    // AutoPilot HTF: alinear perfil expectancy (SL/TP/parcial/trail) en bots sin posicion.
    var nowBudgetAlign = DateTime.UtcNow;
    var htfBudget = StrategyExitProfiles.HtfBudgetUsdt;
    var htfQuote = StrategyExitProfiles.HtfQuotePerTradeUsdt;
    var htfParams = StrategyExitProfiles.AutoPilotParams(StrategyType.PullbackHtf);
    await db.Bots
        .Where(b => b.IsAutoManaged &&
                    b.StrategyType == StrategyType.PullbackHtf &&
                    b.PositionQuantity <= 0m)
        .ExecuteUpdateAsync(s => s
            .SetProperty(b => b.BudgetUsdt, htfBudget)
            .SetProperty(b => b.MaxPositionPerTradeUsdt, htfQuote)
            .SetProperty(b => b.StopLossPercent, htfParams.Sl)
            .SetProperty(b => b.TakeProfitPercent, htfParams.Tp)
            .SetProperty(b => b.TakeProfit1Percent, StrategyExitProfiles.HtfTakeProfit1Percent)
            .SetProperty(b => b.TakeProfit1SellPercent, StrategyExitProfiles.HtfTakeProfit1SellPercent)
            .SetProperty(b => b.TakeProfit2Percent, htfParams.Tp)
            .SetProperty(b => b.TrailingActivationPercent, htfParams.TrailAct)
            .SetProperty(b => b.TrailingStopPercent, htfParams.TrailStop)
            .SetProperty(b => b.MaxHoldingMinutes, htfParams.MaxHold)
            .SetProperty(b => b.MaxDailyLossUsdt, StrategyExitProfiles.HtfMaxDailyLossUsdt)
            .SetProperty(b => b.MaxConsecutiveLossTrades, StrategyExitProfiles.HtfMaxConsecutiveLosses)
            .SetProperty(b => b.UpdatedAtUtc, nowBudgetAlign));

    if (!await db.Bots.AnyAsync())
    {
        var seedStart = DateTime.UtcNow;
        db.Bots.Add(new TradingBot
        {
            Name = "PullbackHtf-BTC",
            BudgetUsdt = htfBudget,
            MaxPositionPerTradeUsdt = htfQuote,
            StopLossPercent = htfParams.Sl,
            TakeProfitPercent = htfParams.Tp,
            TakeProfit1Percent = StrategyExitProfiles.HtfTakeProfit1Percent,
            TakeProfit1SellPercent = StrategyExitProfiles.HtfTakeProfit1SellPercent,
            TakeProfit2Percent = htfParams.Tp,
            TrailingActivationPercent = htfParams.TrailAct,
            TrailingStopPercent = htfParams.TrailStop,
            MaxHoldingMinutes = htfParams.MaxHold,
            MaxDailyLossUsdt = StrategyExitProfiles.HtfMaxDailyLossUsdt,
            MaxConsecutiveLossTrades = StrategyExitProfiles.HtfMaxConsecutiveLosses,
            StrategyType = StrategyType.PullbackHtf,
            IsAutoManaged = true,
            Symbols = ["BTCUSDT"],
            State = BotState.Stopped,
            UpdatedAtUtc = seedStart
        });
        await db.SaveChangesAsync();
    }

    if (!await db.BinanceSettings.AnyAsync())
    {
        db.BinanceSettings.Add(new BinanceConnectionSettings
        {
            IsEnabled = false,
            Environment = BinanceEnvironment.Sandbox,
            MaxAutoBots = StrategyExitProfiles.SafeLiveMaxAutoBots,
            GlobalMaxDailyLossUsdt = StrategyExitProfiles.SafeLiveMaxDailyLossUsdt
        });
        await db.SaveChangesAsync();
    }
    else
    {
        // Flota segura HTF: cap SafeLiveMaxAutoBots (5). MaxAutoBots=0 (halt viejo) se reabre. Un valor 1..5 se respeta.
        await db.BinanceSettings
            .Where(x => x.MaxAutoBots == 0 || x.MaxAutoBots > StrategyExitProfiles.SafeLiveMaxAutoBots)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.MaxAutoBots, StrategyExitProfiles.SafeLiveMaxAutoBots)
                .SetProperty(x => x.UpdatedAtUtc, DateTime.UtcNow));
        await db.BinanceSettings
            .Where(x => x.GlobalMaxDailyLossUsdt > StrategyExitProfiles.SafeLiveMaxDailyLossUsdt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.GlobalMaxDailyLossUsdt, StrategyExitProfiles.SafeLiveMaxDailyLossUsdt)
                .SetProperty(x => x.UpdatedAtUtc, DateTime.UtcNow));
    }
}

// Consolidacion de flota al arranque (cap running, poda detenidos sin trades recientes).
try
{
    using var maintenanceScope = app.Services.CreateScope();
    var maintenance = maintenanceScope.ServiceProvider.GetRequiredService<IBotMaintenanceService>();
    var fleet = await maintenance.ConsolidateFleetAsync();
    app.Logger.LogInformation(
        "Fleet consolidate on startup: stopped={Stopped}, pruned={Pruned}, reactivated={Reactivated}, running={Running}, total={Total}",
        fleet.StoppedInactiveBots, fleet.PrunedBots, fleet.ReactivatedBots, fleet.RunningBotsAfter, fleet.TotalBotsAfter);
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Fleet consolidate on startup failed (non-fatal).");
}

// Login API deshabilitado en modo publico (reactivar con JWT arriba).
// app.MapPost("/api/auth/login", (LoginRequest request, IAuthService authService) =>
// {
//     var result = authService.Login(request);
//     return result is null ? Results.Unauthorized() : Results.Ok(result);
// });

app.MapGet("/api/bots", async (IBotService botService) => Results.Ok(await botService.GetBotsAsync()));

app.MapGet("/api/bots/paged", async (int page, int pageSize, IBotService botService) =>
    Results.Ok(await botService.GetBotsPageAsync(page, pageSize)));

app.MapGet("/api/bots/{id:guid}", async (Guid id, IBotService botService) =>
{
    var bot = await botService.GetBotAsync(id);
    return bot is null ? Results.NotFound() : Results.Ok(bot);
});

app.MapGet("/api/bots/{id:guid}/trades", async (Guid id, AppDbContext db) =>
{
    var exists = await db.Bots.AnyAsync(x => x.Id == id);
    if (!exists)
    {
        return Results.NotFound();
    }

    var trades = await db.Trades
        .Where(x => x.BotId == id)
        .OrderByDescending(x => x.ExecutedAtUtc)
        .ToListAsync();

    return Results.Ok(trades);
});

app.MapPost("/api/bots", async (CreateOrUpdateBotRequest request, IBotService botService) =>
{
    var bot = await botService.CreateBotAsync(request);
    return Results.Created($"/api/bots/{bot.Id}", bot);
});

app.MapPut("/api/bots/{id:guid}", async (Guid id, CreateOrUpdateBotRequest request, IBotService botService) =>
{
    var bot = await botService.UpdateBotAsync(id, request);
    return bot is null ? Results.NotFound() : Results.Ok(bot);
});

app.MapPost("/api/bots/{id:guid}/start", async (Guid id, IBotService botService) =>
{
    var ok = await botService.SetBotStateAsync(id, BotState.Running);
    return ok ? Results.Ok() : Results.NotFound();
});

app.MapPost("/api/bots/{id:guid}/stop", async (Guid id, IBotService botService) =>
{
    var ok = await botService.SetBotStateAsync(id, BotState.Stopped);
    return ok ? Results.Ok() : Results.NotFound();
});

app.MapPost("/api/bots/{id:guid}/auto-block", async (Guid id, IBotService botService) =>
{
    var ok = await botService.SetAutoResumeBlockedAsync(id, true);
    return ok ? Results.NoContent() : Results.NotFound();
});

app.MapPost("/api/bots/{id:guid}/auto-unblock", async (Guid id, IBotService botService) =>
{
    var ok = await botService.SetAutoResumeBlockedAsync(id, false);
    return ok ? Results.NoContent() : Results.NotFound();
});

app.MapPost("/api/bots/{id:guid}/force-sell", async (Guid id, IBotService botService) =>
{
    var r = await botService.ForceSellAsync(id);
    return r.Outcome switch
    {
        "not_found" => Results.Json(r, statusCode: StatusCodes.Status404NotFound),
        "ok" => Results.Ok(r),
        _ => Results.BadRequest(r)
    };
});

app.MapGet("/api/copy-mirror/status", (TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
    Results.Ok(mirror.GetStatus()));

app.MapGet("/api/copy-mirror/events", (
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror,
    string? leadPortfolioId,
    int? take) =>
    Results.Ok(mirror.GetEvents(leadPortfolioId, take ?? 300)));

app.MapGet("/api/copy-mirror/stats", (
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror,
    string? leadPortfolioId) =>
    Results.Ok(mirror.GetTradeStats(leadPortfolioId)));

app.MapGet("/api/copy-mirror/watchlist", (TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
    Results.Ok(mirror.GetWatchlist()));

app.MapPost("/api/copy-mirror/watchlist", (
    TradingBots.App.Services.CopyMirror.CopyMirrorWatchlistItem request,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    try
    {
        mirror.AddToWatchlist(request.LeadPortfolioId, request.Nickname, request.Notes, request.Priority);
        return Results.Ok(mirror.GetWatchlist());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapDelete("/api/copy-mirror/watchlist/{leadPortfolioId}", (
    string leadPortfolioId,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    mirror.RemoveFromWatchlist(leadPortfolioId);
    return Results.Ok(mirror.GetWatchlist());
});

app.MapPost("/api/copy-mirror/watchlist/{leadPortfolioId}/priority", (
    string leadPortfolioId,
    int priority,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    try
    {
        mirror.SetWatchlistPriority(leadPortfolioId, priority);
        return Results.Ok(mirror.GetWatchlist());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/copy-mirror/rankings", (TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
    Results.Ok(mirror.GetLeadRankings()));

app.MapPost("/api/copy-mirror/promote", (
    TradingBots.App.Services.CopyMirror.CopyMirrorSettings request,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    try
    {
        mirror.PromoteFromWatchlist(request.LeadPortfolioId, request);
        return Results.Ok(mirror.GetStatus());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/copy-mirror/demote", (
    string leadPortfolioId,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    try
    {
        mirror.DemoteLead(leadPortfolioId);
        return Results.Ok(mirror.GetStatus());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/copy-mirror/rotate", (
    TradingBots.App.Services.CopyMirror.CopyMirrorSettings? request,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror,
    int? count) =>
{
    try
    {
        var result = mirror.RotateWorst(count ?? 1, request);
        return Results.Ok(new { result, status = mirror.GetStatus(), rankings = mirror.GetLeadRankings() });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/copy-mirror/start", async (
    TradingBots.App.Services.CopyMirror.CopyMirrorSettings request,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror,
    IServiceScopeFactory scopeFactory) =>
{
    if (string.IsNullOrWhiteSpace(request.LeadPortfolioId) ||
        !request.LeadPortfolioId.Trim().All(char.IsDigit))
    {
        return Results.BadRequest(new { error = "LeadPortfolioId numerico requerido." });
    }

    try
    {
        request.Enabled = true;
        request.LeadPortfolioId = request.LeadPortfolioId.Trim();
        mirror.UpdateSettings(request);
        using var scope = scopeFactory.CreateScope();
        await mirror.PollOnceAsync(scope.ServiceProvider);
        return Results.Ok(mirror.GetStatus());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/copy-mirror/stop", (
    string? leadPortfolioId,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    if (string.IsNullOrWhiteSpace(leadPortfolioId))
    {
        mirror.Stop();
    }
    else
    {
        mirror.Stop(leadPortfolioId);
    }

    return Results.Ok(mirror.GetStatus());
});

app.MapGet("/api/copy-mirror/hub", (TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
    Results.Ok(mirror.GetHubConfig()));

app.MapPost("/api/copy-mirror/hub", (
    TradingBots.App.Services.CopyMirror.CopyMirrorHubConfig request,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror) =>
{
    try
    {
        mirror.UpdateHubConfig(request);
        return Results.Ok(mirror.GetStatus());
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/market/overview", async (string? symbols, IBinanceMarketService marketService) =>
{
    var list = (symbols ?? "BTCUSDT,ETHUSDT,SOLUSDT")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var data = await marketService.GetMarketOverviewAsync(list);
    return Results.Ok(data);
});

app.MapGet("/api/settings/binance", async (IBinanceSettingsService settingsService) =>
{
    return Results.Ok(await settingsService.GetViewAsync());
});

app.MapPut("/api/settings/binance", async (UpdateBinanceSettingsRequest request, IBinanceSettingsService settingsService) =>
{
    try
    {
        var updated = await settingsService.UpdateAsync(request);
        return Results.Ok(updated);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/settings/binance/account-summary", async (IBinanceTradeExecutionService executionService) =>
{
    return Results.Ok(await executionService.GetAccountSummaryAsync());
});

app.MapGet("/api/settings/binance/futures-account-summary", async (IBinanceFuturesExecutionService futuresExecution) =>
{
    return Results.Ok(await futuresExecution.GetAccountSummaryAsync());
});

app.MapGet("/api/settings/binance/health", async (IBinanceTradeExecutionService executionService) =>
{
    return Results.Ok(await executionService.GetHealthAsync());
});

app.MapPost("/api/settings/binance/arm-live", async (LiveChecklistRequest request, IBinanceSettingsService settingsService) =>
{
    try
    {
        return Results.Ok(await settingsService.ArmLiveTradingAsync(request));
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/advisor/suggestions", async (IMarketAdvisorService advisorService) =>
{
    return Results.Ok(await advisorService.GetLatestSuggestionsAsync());
});

app.MapGet("/api/bots/performance", async (string? botIds, AppDbContext db) =>
{
    var filter = BotIdsQuery.Parse(botIds);
    var todayStart = DateTime.UtcNow.Date;
    IQueryable<TradingBot> bq = db.Bots;
    if (filter is { Count: > 0 })
    {
        bq = bq.Where(b => filter.Contains(b.Id));
    }

    var bots = await bq
        .OrderByDescending(x => x.State)
        .ThenBy(x => x.Name)
        .ToListAsync();
    if (bots.Count == 0)
    {
        return Results.Ok(Array.Empty<BotPerformanceItem>());
    }

    var idSet = bots.Select(x => x.Id).ToHashSet();
    // Solo SELL: el PnL se materializa al cerrar; no mezclar mark-to-market de posiciones abiertas.
    var sellsToday = await db.Trades
        .Where(x => x.ExecutedAtUtc >= todayStart && idSet.Contains(x.BotId) && x.Side == "SELL")
        .ToListAsync();

    var dailyMap = sellsToday
        .GroupBy(x => x.BotId)
        .ToDictionary(g => g.Key, g => g.Sum(x => x.RealizedPnlUsdt));
    var data = bots.Select(b => new BotPerformanceItem
    {
        BotId = b.Id,
        BotName = b.Name,
        DailyPnlUsdt = dailyMap.TryGetValue(b.Id, out var v) ? v : 0m,
        TotalPnlUsdt = b.RealizedPnlUsdt
    });
    return Results.Ok(data);
});

app.MapGet("/api/bots/signals", async (string? botIds, IBotService botService) =>
{
    var filter = BotIdsQuery.Parse(botIds);
    IEnumerable<Guid>? ids = filter is { Count: > 0 } ? filter : null;
    return Results.Ok(await botService.GetSignalDiagnosticsAsync(ids));
});

app.MapGet("/api/bots/analytics", async (string? botIds, AppDbContext db) =>
{
    var filter = BotIdsQuery.Parse(botIds);
    IQueryable<TradingBot> botsQuery = db.Bots;
    if (filter is { Count: > 0 })
    {
        botsQuery = botsQuery.Where(b => filter.Contains(b.Id));
    }

    var bots = await botsQuery
        .OrderByDescending(x => x.State)
        .ThenBy(x => x.Name)
        .ToListAsync();
    if (bots.Count == 0)
    {
        return Results.Ok(Array.Empty<BotAnalyticsItem>());
    }

    var idSet = bots.Select(x => x.Id).ToHashSet();
    var sellTrades = await db.Trades
        .Where(x => x.Side == "SELL" && idSet.Contains(x.BotId))
        .OrderBy(x => x.ExecutedAtUtc)
        .ToListAsync();
    var grouped = sellTrades.GroupBy(x => x.BotId).ToDictionary(x => x.Key, x => x.ToList());
    var result = new List<BotAnalyticsItem>();
    foreach (var bot in bots)
    {
        var closed = grouped.TryGetValue(bot.Id, out var list) ? list : [];
        var wins = closed.Where(x => x.RealizedPnlUsdt > 0m).ToList();
        var losses = closed.Where(x => x.RealizedPnlUsdt < 0m).ToList();
        var sumWins = wins.Sum(x => x.RealizedPnlUsdt);
        var sumLossAbs = Math.Abs(losses.Sum(x => x.RealizedPnlUsdt));
        var equity = 0m;
        var peak = 0m;
        var maxDd = 0m;
        foreach (var trade in closed)
        {
            equity += trade.RealizedPnlUsdt;
            peak = Math.Max(peak, equity);
            maxDd = Math.Max(maxDd, peak - equity);
        }

        result.Add(new BotAnalyticsItem
        {
            BotId = bot.Id,
            BotName = bot.Name,
            ClosedTrades = closed.Count,
            WinRatePercent = closed.Count == 0 ? 0m : decimal.Round((wins.Count * 100m) / closed.Count, 2),
            ProfitFactor = sumLossAbs <= 0m ? (sumWins > 0m ? 999m : 0m) : decimal.Round(sumWins / sumLossAbs, 4),
            AvgWinUsdt = wins.Count == 0 ? 0m : decimal.Round(sumWins / wins.Count, 4),
            AvgLossUsdt = losses.Count == 0 ? 0m : decimal.Round(losses.Sum(x => x.RealizedPnlUsdt) / losses.Count, 4),
            MaxDrawdownUsdt = decimal.Round(maxDd, 4),
            NetRealizedUsdt = decimal.Round(closed.Sum(x => x.RealizedPnlUsdt), 4)
        });
    }

    foreach (var item in result)
    {
        var score = 0m;
        if (item.ClosedTrades >= 100) score += 45m;
        else score += decimal.Round((item.ClosedTrades / 100m) * 45m, 2);

        var pfClamped = Math.Clamp(item.ProfitFactor, 0m, 2m);
        score += decimal.Round((pfClamped / 2m) * 35m, 2);

        var expectancyNorm = item.ClosedTrades == 0 ? 0m : item.NetRealizedUsdt / item.ClosedTrades;
        if (expectancyNorm > 0m)
        {
            score += Math.Min(20m, decimal.Round(expectancyNorm * 20m, 2));
        }

        item.SolidityScore = decimal.Round(score, 2);
        item.SolidityTier =
            item.ClosedTrades >= 200 && item.ProfitFactor > 1.2m && expectancyNorm > 0m ? "VERDE" :
            item.ClosedTrades >= 100 && item.ProfitFactor >= 1.0m ? "AMARILLO" :
            "ROJO";
        item.SolidityReason = item.SolidityTier switch
        {
            "VERDE" => "Muestra alta, PF>1.2 y expectancy positiva.",
            "AMARILLO" => "Muestra intermedia o edge moderado; requiere seguimiento.",
            _ => "Muestra insuficiente o edge no confirmado."
        };
    }

    return Results.Ok(result.OrderByDescending(x => x.NetRealizedUsdt));
});

// Expectancy neta post-fee por estrategia (KPI del plan quality-over-quantity).
app.MapGet("/api/dashboard/strategy-expectancy", async (string? dateFrom, string? dateTo, AppDbContext db) =>
{
    DateTime? fromUtc = null;
    DateTime? toUtcExclusive = null;
    if (!string.IsNullOrWhiteSpace(dateFrom) &&
        DateTime.TryParse(dateFrom, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedFrom))
    {
        fromUtc = parsedFrom.Date;
    }

    if (!string.IsNullOrWhiteSpace(dateTo) &&
        DateTime.TryParse(dateTo, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedTo))
    {
        toUtcExclusive = parsedTo.Date.AddDays(1);
    }

    var bots = await db.Bots.AsNoTracking().Select(b => new { b.Id, b.StrategyType }).ToListAsync();
    var strategyByBot = bots.ToDictionary(x => x.Id, x => x.StrategyType);
    var sellsQuery = db.Trades.AsNoTracking().Where(x => x.Side == "SELL");
    if (fromUtc is not null)
    {
        sellsQuery = sellsQuery.Where(x => x.ExecutedAtUtc >= fromUtc);
    }

    if (toUtcExclusive is not null)
    {
        sellsQuery = sellsQuery.Where(x => x.ExecutedAtUtc < toUtcExclusive);
    }

    var sells = await sellsQuery.Select(x => new { x.BotId, x.RealizedPnlUsdt }).ToListAsync();
    var items = sells
        .GroupBy(x => strategyByBot.TryGetValue(x.BotId, out var st) ? st : StrategyType.Momentum)
        .Select(g =>
        {
            var pnls = g.Select(x => x.RealizedPnlUsdt).ToList();
            var wins = pnls.Where(p => p > 0m).ToList();
            var losses = pnls.Where(p => p < 0m).ToList();
            var sumWins = wins.Sum();
            var sumLossAbs = Math.Abs(losses.Sum());
            var closed = pnls.Count;
            var net = pnls.Sum();
            return new StrategyExpectancyItem
            {
                Strategy = g.Key.ToString(),
                ClosedTrades = closed,
                WinRatePercent = closed == 0 ? 0m : decimal.Round(wins.Count * 100m / closed, 2),
                ProfitFactor = sumLossAbs <= 0m ? (sumWins > 0m ? 999m : 0m) : decimal.Round(sumWins / sumLossAbs, 4),
                NetRealizedUsdt = decimal.Round(net, 4),
                ExpectancyUsdt = closed == 0 ? 0m : decimal.Round(net / closed, 4),
                AvgWinUsdt = wins.Count == 0 ? 0m : decimal.Round(sumWins / wins.Count, 4),
                AvgLossUsdt = losses.Count == 0 ? 0m : decimal.Round(losses.Sum() / losses.Count, 4)
            };
        })
        .OrderByDescending(x => x.NetRealizedUsdt)
        .ToList();

    return Results.Ok(items);
});

// Lectura de diagnostico ML; sin JWT para poder comprobar en navegador / monitor basico.
app.MapGet("/api/ml/summary", async (IBinanceSettingsService settingsService, ITradeMlService mlService, CancellationToken ct) =>
{
    var settings = await settingsService.GetActiveSettingsAsync();
    return Results.Ok(await mlService.GetSummaryAsync(settings, ct));
});

app.MapGet("/api/ml/diagnostics", async (IBinanceSettingsService settingsService, ITradeMlService mlService, CancellationToken ct) =>
{
    var settings = await settingsService.GetActiveSettingsAsync();
    return Results.Ok(await mlService.GetDiagnosticsAsync(settings, ct));
});

app.MapGet("/api/audit/orders", async (int take, AppDbContext db) =>
{
    var safeTake = Math.Clamp(take <= 0 ? 50 : take, 1, 500);
    var data = await db.OrderAuditEvents
        .OrderByDescending(x => x.CreatedAtUtc)
        .Take(safeTake)
        .ToListAsync();
    return Results.Ok(data);
});

app.MapGet("/api/system/readiness", async (AppDbContext db, IBacktestGateService gate) =>
{
    var settings = await db.BinanceSettings.FirstOrDefaultAsync(x => x.Id == 1) ?? new BinanceConnectionSettings();
    var hasRunningBots = await db.Bots.AnyAsync(x => x.State == BotState.Running);
    var exchangeConfigured = !string.IsNullOrWhiteSpace(settings.ApiKey) && !string.IsNullOrWhiteSpace(settings.ApiSecret);
    var liveGuardsOk = settings.LiveEnabledByChecklist && !settings.GlobalKillSwitch &&
                       (settings.Environment != BinanceEnvironment.Production || settings.LiveSafetyConfirmed);
    var liveReady = settings.IsEnabled && settings.ExecutionMode == TradeExecutionMode.Live && exchangeConfigured && liveGuardsOk;
    var gateReady = gate.IsLiveReady;
    var summary = liveReady
        ? (gateReady
            ? "Sistema listo para Live con guardas y gate HTF OK. AutoPilot crea bots con señal BUY."
            : $"Live guards OK. Gate HTF informativo cerrado; AutoPilot crea bots con señal BUY (MaxAutoBots={settings.MaxAutoBots}). {gate.Summary}")
        : "Sistema funcional en paper/diagnostico. Live requiere checklist, credenciales y kill switch desactivado.";
    return Results.Ok(new SystemReadinessView
    {
        AppHealthy = true,
        HasRunningBots = hasRunningBots,
        ExchangeConfigured = exchangeConfigured,
        LiveGuardsOk = liveGuardsOk,
        LiveReady = liveReady,
        BacktestGateReady = gateReady,
        MaxAutoBots = settings.MaxAutoBots,
        GateSummary = gate.Summary,
        GateEvaluatedAtUtc = gate.EvaluatedAtUtc,
        Summary = summary
    });
});

app.MapGet("/api/dashboard/summary", async (IBotService botService, IBinanceMarketService marketService, IMarketAdvisorService advisorService, IRuntimeStatusService runtimeStatus, IBinanceSettingsService settingsService, AppDbContext db) =>
{
    var bots = (await botService.GetBotsAsync()).ToList();
    var exchangeSettings = await settingsService.GetActiveSettingsAsync();
    var allSymbols = bots.SelectMany(x => x.Symbols).Distinct().ToList();
    var market = allSymbols.Count == 0 ? [] : await marketService.GetMarketOverviewAsync(allSymbols);

    var todayStart = DateTime.UtcNow.Date;
    // Solo cierres SELL: no mostrar mark-to-market de compras abiertas.
    var sellsToday = await db.Trades
        .Where(x => x.ExecutedAtUtc >= todayStart && x.Side == "SELL")
        .ToListAsync();
    var dailyMap = sellsToday
        .GroupBy(x => x.BotId)
        .ToDictionary(g => g.Key, g => g.Sum(x => x.RealizedPnlUsdt));

    var summary = new DashboardSummary
    {
        TotalBots = bots.Count,
        RunningBots = bots.Count(x => x.State == BotState.Running),
        TotalBudget = bots.Sum(x => x.BudgetUsdt),
        TotalPnl = bots.Sum(x => x.RealizedPnlUsdt),
        Market = market,
        Suggestions = await advisorService.GetLatestSuggestionsAsync(),
        LastAutoTraderRunUtc = runtimeStatus.LastAutoTraderRunUtc,
        LastAutoTraderStatus = runtimeStatus.LastAutoTraderStatus,
        ExecutionMode = exchangeSettings.ExecutionMode,
        ExchangeEnvironment = exchangeSettings.Environment,
        RealTradingEnabled = exchangeSettings.IsEnabled &&
            exchangeSettings.ExecutionMode == TradeExecutionMode.Live &&
            exchangeSettings.LiveEnabledByChecklist &&
            !exchangeSettings.GlobalKillSwitch &&
            (!string.IsNullOrWhiteSpace(exchangeSettings.ApiKey) && !string.IsNullOrWhiteSpace(exchangeSettings.ApiSecret)) &&
            (exchangeSettings.Environment != BinanceEnvironment.Production || exchangeSettings.LiveSafetyConfirmed),
        BotPerformance = bots.Select(b => new BotPerformanceItem
        {
            BotId = b.Id,
            BotName = b.Name,
            DailyPnlUsdt = dailyMap.TryGetValue(b.Id, out var v) ? v : 0m,
            TotalPnlUsdt = b.RealizedPnlUsdt
        }).OrderByDescending(x => x.TotalPnlUsdt).ToList()
    };

    return Results.Ok(summary);
});

app.MapGet("/api/dashboard/trade-kpis", async (string? dateFrom, string? dateTo, AppDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(dateFrom) || string.IsNullOrWhiteSpace(dateTo))
    {
        return Results.BadRequest(new { error = "Indica dateFrom y dateTo en formato yyyy-MM-dd (calendario UTC)." });
    }

    if (!DateOnly.TryParse(dateFrom, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromDay) ||
        !DateOnly.TryParse(dateTo, CultureInfo.InvariantCulture, DateTimeStyles.None, out var toDay))
    {
        return Results.BadRequest(new { error = "Fechas invalidas. Usa yyyy-MM-dd." });
    }

    if (fromDay > toDay)
    {
        (fromDay, toDay) = (toDay, fromDay);
    }

    var rangeStart = new DateTime(fromDay.Year, fromDay.Month, fromDay.Day, 0, 0, 0, DateTimeKind.Utc);
    var rangeEndExclusive = new DateTime(toDay.Year, toDay.Month, toDay.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);

    var rows = await (
        from t in db.Trades.AsNoTracking()
        join b in db.Bots.AsNoTracking() on t.BotId equals b.Id
        where t.ExecutedAtUtc >= rangeStart && t.ExecutedAtUtc < rangeEndExclusive
        select new { t.Side, t.RealizedPnlUsdt, t.Price, t.Quantity, b.Id, b.Name }
    ).ToListAsync();

    var sells = rows.Where(x => string.Equals(x.Side, "SELL", StringComparison.OrdinalIgnoreCase)).ToList();
    var winning = sells.Count(x => x.RealizedPnlUsdt > 0m);
    var losing = sells.Count(x => x.RealizedPnlUsdt < 0m);
    var pnlList = rows.Select(x => x.RealizedPnlUsdt).ToList();

    var byBot = rows
        .GroupBy(x => new { x.Id, x.Name })
        .Select(g => new TradeKpisByBotItem
        {
            BotId = g.Key.Id,
            BotName = g.Key.Name,
            Trades = g.Count(),
            RealizedPnlUsdt = g.Sum(x => x.RealizedPnlUsdt)
        })
        .OrderByDescending(x => x.RealizedPnlUsdt)
        .ToList();

    var summary = new TradeKpisSummary
    {
        RangeFromUtc = rangeStart,
        RangeToUtcExclusive = rangeEndExclusive,
        TotalTrades = rows.Count,
        BuyCount = rows.Count(x => string.Equals(x.Side, "BUY", StringComparison.OrdinalIgnoreCase)),
        SellCount = sells.Count,
        TotalRealizedPnlUsdt = rows.Sum(x => x.RealizedPnlUsdt),
        GrossVolumeQuoteUsdt = rows.Sum(x => x.Price * x.Quantity),
        WinningSells = winning,
        LosingSells = losing,
        BestTradePnlUsdt = pnlList.Count > 0 ? pnlList.Max() : 0m,
        WorstTradePnlUsdt = pnlList.Count > 0 ? pnlList.Min() : 0m,
        ByBot = byBot
    };

    return Results.Ok(summary);
});

app.MapGet("/api/market/regime", async (string? symbolCsv, IMarketHistoryService marketHistory) =>
{
    var list = string.IsNullOrWhiteSpace(symbolCsv)
        ? Array.Empty<string>()
        : symbolCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (list.Length == 0)
    {
        return Results.BadRequest(new { error = "Indica symbolCsv=BTCUSDT,ETHUSDT" });
    }

    var regimes = await marketHistory.GetRegimesAsync(list);
    return Results.Ok(regimes.Values.OrderBy(x => x.Symbol));
});

app.MapPost("/api/market/history/sync", async (string? symbolCsv, IMarketHistoryService marketHistory) =>
{
    var list = string.IsNullOrWhiteSpace(symbolCsv)
        ? new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT" }
        : symbolCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    await marketHistory.SyncSymbolsAsync(list);
    return Results.Ok(new { synced = list.Length, symbols = list });
});

app.MapPost("/api/backtest/run", async (BacktestRequest request, IBacktestService backtest) =>
    Results.Ok(await backtest.RunAsync(request)));

app.MapGet("/api/backtest/gate-status", (IBacktestGateService gate) =>
    Results.Ok(new
    {
        liveReady = gate.IsLiveReady,
        summary = gate.Summary,
        evaluatedAtUtc = gate.EvaluatedAtUtc,
        symbols = gate.SymbolResults.Select(x => new
        {
            x.Symbol,
            x.ProfitFactor,
            x.ClosedTrades,
            x.NetPnlUsdt,
            x.CohortTier,
            x.CohortReason
        })
    }));

app.MapPost("/api/backtest/gate-refresh", async (IBacktestGateService gate) =>
{
    await gate.EvaluateAsync();
    return Results.Ok(new { liveReady = gate.IsLiveReady, summary = gate.Summary });
});

app.MapGet("/api/bots/regime-status", async (IBotMaintenanceService maintenance) =>
    Results.Ok(await maintenance.GetBotRegimeStatusAsync()));

app.MapPost("/api/bots/maintenance/consolidate", async (IBotMaintenanceService maintenance) =>
    Results.Ok(await maintenance.ConsolidateFleetAsync()));

app.MapGet("/api/system/cohort-readiness", async (AppDbContext db) =>
{
    var sellTrades = await db.Trades.Where(x => x.Side == "SELL").ToListAsync();
    var bots = await db.Bots.ToListAsync();
    var grouped = sellTrades.GroupBy(x => x.BotId).ToDictionary(x => x.Key, x => x.ToList());
    var analytics = new List<BotAnalyticsItem>();
    foreach (var bot in bots)
    {
        var closed = grouped.TryGetValue(bot.Id, out var list) ? list : [];
        var wins = closed.Where(x => x.RealizedPnlUsdt > 0m).ToList();
        var losses = closed.Where(x => x.RealizedPnlUsdt < 0m).ToList();
        var sumWins = wins.Sum(x => x.RealizedPnlUsdt);
        var sumLossAbs = Math.Abs(losses.Sum(x => x.RealizedPnlUsdt));
        var pf = sumLossAbs <= 0m ? (sumWins > 0m ? 999m : 0m) : sumWins / sumLossAbs;
        analytics.Add(new BotAnalyticsItem
        {
            BotId = bot.Id,
            BotName = bot.Name,
            ClosedTrades = closed.Count,
            WinRatePercent = closed.Count == 0 ? 0m : decimal.Round((wins.Count * 100m) / closed.Count, 2),
            ProfitFactor = decimal.Round(pf, 4),
            NetRealizedUsdt = decimal.Round(closed.Sum(x => x.RealizedPnlUsdt), 4)
        });
    }

    var totalClosed = sellTrades.Count;
    var aggWins = sellTrades.Where(x => x.RealizedPnlUsdt > 0m).Sum(x => x.RealizedPnlUsdt);
    var aggLoss = Math.Abs(sellTrades.Where(x => x.RealizedPnlUsdt < 0m).Sum(x => x.RealizedPnlUsdt));
    var aggPf = aggLoss <= 0m ? (aggWins > 0m ? 999m : 0m) : aggWins / aggLoss;
    var aggNet = sellTrades.Sum(x => x.RealizedPnlUsdt);
    var tier = totalClosed >= 200 && aggPf > 1.2m && aggNet > 0m ? "VERDE" :
        totalClosed >= 100 && aggPf >= 1.0m ? "AMARILLO" : "ROJO";
    return Results.Ok(new CohortReadinessView
    {
        LiveReadyBySample = tier is "VERDE" or "AMARILLO",
        TotalClosedSells = totalClosed,
        AggregateProfitFactor = decimal.Round(aggPf, 4),
        AggregateNetPnlUsdt = decimal.Round(aggNet, 4),
        Tier = tier,
        Summary = tier switch
        {
            "VERDE" => "Muestra y edge adecuados para considerar Live con tamano pequeno.",
            "AMARILLO" => "Edge moderado; seguir en paper y acumular mas cierres.",
            _ => "Muestra insuficiente o edge no confirmado; permanecer en paper."
        },
        BotAnalytics = analytics.OrderByDescending(x => x.NetRealizedUsdt).ToList()
    });
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
