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
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<ClientAuthSession>();
builder.Services.AddScoped<UiLoadingState>();
builder.Services.AddScoped<IBinanceSettingsService, BinanceSettingsService>();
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
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CopyMirrorWatchlist" ADD COLUMN IF NOT EXISTS "ShadowStateJson" text NOT NULL DEFAULT '';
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

        try
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE CopyMirrorWatchlist ADD COLUMN ShadowStateJson TEXT NOT NULL DEFAULT '';""");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    var stoppedAt = DateTime.UtcNow;
    await db.Bots.ExecuteUpdateAsync(s => s
        .SetProperty(b => b.State, BotState.Stopped)
        .SetProperty(b => b.IsAutoManaged, false)
        .SetProperty(b => b.UpdatedAtUtc, stoppedAt));

    if (!await db.BinanceSettings.AnyAsync())
    {
        db.BinanceSettings.Add(new BinanceConnectionSettings
        {
            IsEnabled = false,
            Environment = BinanceEnvironment.Sandbox,
            MaxAutoBots = 0,
            GlobalMaxDailyLossUsdt = StrategyExitProfiles.SafeLiveMaxDailyLossUsdt
        });
        await db.SaveChangesAsync();
    }
    else
    {
        await db.BinanceSettings.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.MaxAutoBots, 0)
            .SetProperty(x => x.UpdatedAtUtc, DateTime.UtcNow));
    }
}

// Login API deshabilitado en modo publico (reactivar con JWT arriba).
// app.MapPost("/api/auth/login", (LoginRequest request, IAuthService authService) =>
// {
//     var result = authService.Login(request);
//     return result is null ? Results.Unauthorized() : Results.Ok(result);
// });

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

app.MapGet("/api/copy-mirror/analytics", async (
    AppDbContext db,
    string? range,
    string? source,
    CancellationToken ct) =>
    Results.Ok(await TradingBots.App.Services.CopyMirror.CopyMirrorAnalytics.BuildAsync(db, range, source, ct)));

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

app.MapPost("/api/copy-mirror/force-close", async (
    string leadPortfolioId,
    TradingBots.App.Services.CopyMirror.ICopyMirrorService mirror,
    IServiceScopeFactory scopeFactory) =>
{
    try
    {
        using var scope = scopeFactory.CreateScope();
        await mirror.ForceCloseLeadAsync(leadPortfolioId, scope.ServiceProvider);
        return Results.Ok(new { status = mirror.GetStatus(), rankings = mirror.GetLeadRankings() });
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

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    utc = DateTime.UtcNow
}));

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
