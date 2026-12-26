using System.Text.Json;
using Dapper;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.RabbitMq;
using Ledger.Infrastructure.Resilience;
using Ledger.Worker.Movimentacoes.Data;
using Ledger.Worker.Movimentacoes.Extrato;
using Ledger.Worker.Movimentacoes.Grpc;
using Ledger.Worker.Movimentacoes.Messaging;
using Ledger.Worker.Movimentacoes.Workers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Npgsql;

DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

var grpcOptions = builder.Configuration.GetSection(GrpcOptions.SectionName).Get<GrpcOptions>() ?? new GrpcOptions();
var healthPort = builder.Configuration.GetValue<int?>("Health:Port") ?? 8081;
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(healthPort, listen => listen.Protocols = HttpProtocols.Http1);
    options.ListenAnyIP(grpcOptions.Port, listen => listen.Protocols = HttpProtocols.Http2);
});

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

builder.Services.AddGrpc();

builder.Services.AddOptions<ResilienceOptions>()
    .BindConfiguration(ResilienceOptions.SectionName)
    .Validate(static options => options.TimeoutSeconds >= 1, "Resilience__TimeoutSeconds deve ser >= 1.")
    .Validate(static options => options.Retry.MaxAttempts >= 1, "Resilience__Retry__MaxAttempts deve ser >= 1.")
    .Validate(static options => options.Retry.BaseDelayMs >= 1, "Resilience__Retry__BaseDelayMs deve ser >= 1.")
    .Validate(static options => options.Retry.BackoffMultiplier >= 1, "Resilience__Retry__BackoffMultiplier deve ser >= 1.")
    .Validate(static options => options.CircuitBreaker.FailureRatio is > 0 and <= 1, "Resilience__CircuitBreaker__FailureRatio deve estar entre 0 e 1.")
    .Validate(static options => options.CircuitBreaker.MinimumThroughput >= 1, "Resilience__CircuitBreaker__MinimumThroughput deve ser >= 1.")
    .Validate(static options => options.CircuitBreaker.BreakDurationSeconds >= 1, "Resilience__CircuitBreaker__BreakDurationSeconds deve ser >= 1.")
    .ValidateOnStart();

builder.Services.AddOptions<OutboxOptions>()
    .BindConfiguration(OutboxOptions.SectionName)
    .Validate(static options => options.BatchSize >= 1, "Outbox__BatchSize deve ser >= 1.")
    .Validate(static options => options.PollIntervalMs >= 50, "Outbox__PollIntervalMs deve ser >= 50.")
    .Validate(static options => options.MaxAttempts >= 1, "Outbox__MaxAttempts deve ser >= 1.")
    .ValidateOnStart();

builder.Services.AddOptions<GrpcOptions>()
    .BindConfiguration(GrpcOptions.SectionName)
    .Validate(static options => options.Port is > 0 and <= 65535, "Grpc__Port deve estar entre 1 e 65535.")
    .ValidateOnStart();

builder.Services.AddOptions<RabbitMqOptions>()
    .BindConfiguration(RabbitMqOptions.SectionName)
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Host), "RabbitMQ__Host e obrigatorio.")
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Username), "RabbitMQ__Username e obrigatorio.")
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Password), "RabbitMQ__Password e obrigatorio.")
    .ValidateOnStart();

var postgresConnection = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings__Postgres nao configurada.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(postgresConnection));

var mongoConnection = builder.Configuration.GetConnectionString("Mongo")
    ?? throw new InvalidOperationException("ConnectionStrings__Mongo nao configurada.");
builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoConnection));
builder.Services.AddSingleton(new MongoExtratoSettings
{
    Database = builder.Configuration["Mongo:ExtratoDatabase"] ?? "ledger_extrato",
    Collection = builder.Configuration["Mongo:ExtratoCollection"] ?? "movimentacoes",
});
builder.Services.AddSingleton(new OutboxMongoSettings
{
    Database = builder.Configuration["Mongo:OutboxDatabase"] ?? "ledger_outbox",
    Collection = builder.Configuration["Mongo:OutboxCollection"] ?? "outbox",
});
builder.Services.AddSingleton<IOutboxStore, MongoOutboxStore>();

builder.Services.AddSingleton<ResiliencePipelineFactory>();
builder.Services.AddSingleton<MongoExtratoStore>();
builder.Services.AddSingleton<TransferService>();
builder.Services.AddSingleton<ExtratoProjectionService>();
builder.Services.AddSingleton(sp => new RabbitMqPublisher(sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value));
builder.Services.AddHostedService<ExtratoProjectionWorker>();
builder.Services.AddHostedService<MovimentacoesConsumerWorker>();

var app = builder.Build();

await DatabaseMigrator.MigrateAsync(
    app.Services.GetRequiredService<NpgsqlDataSource>(),
    CancellationToken.None).ConfigureAwait(false);
await app.Services.GetRequiredService<MongoExtratoStore>().EnsureIndexesAsync(CancellationToken.None).ConfigureAwait(false);
await app.Services.GetRequiredService<IOutboxStore>().EnsureIndexesAsync(CancellationToken.None).ConfigureAwait(false);

app.MapGrpcService<MovimentacoesGrpcService>();
app.MapGet("/health/ready", static () => Results.Ok(new { status = "Healthy", role = "movimentacoes" }));

app.Run();

public partial class Program;
