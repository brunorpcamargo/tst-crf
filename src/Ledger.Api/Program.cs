using System.Text.Json;
using System.Threading.RateLimiting;
using Grpc.Net.Client;
using Ledger.Api.Features.Contas;
using Ledger.Api.Features.Extrato;
using Ledger.Api.Features.Movimentacoes;
using Ledger.Api.Features.Saldo;
using Ledger.Api.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Infrastructure.Correlation;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.Resilience;
using MongoDB.Driver;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

builder.Services.AddProblemDetails();

builder.Services.AddOptions<IdempotencyOptions>()
    .BindConfiguration(IdempotencyOptions.SectionName)
    .Validate(static options => options.HashTtlHours >= 1, "Idempotency__HashTtlHours deve ser >= 1.")
    .ValidateOnStart();

builder.Services.AddOptions<RateLimitingOptions>()
    .BindConfiguration(RateLimitingOptions.SectionName)
    .Validate(static options => options.PermitLimitPerSecond >= 1, "RateLimiting__PermitLimitPerSecond deve ser >= 1.")
    .ValidateOnStart();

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

builder.Services.AddOptions<GrpcOptions>()
    .BindConfiguration(GrpcOptions.SectionName)
    .Validate(static options => Uri.TryCreate(options.MovimentacoesAddress, UriKind.Absolute, out _), "Grpc__MovimentacoesAddress deve ser uma URI absoluta.")
    .ValidateOnStart();

var redisConnection = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("ConnectionStrings__Redis nao configurada.");
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var options = ConfigurationOptions.Parse(redisConnection);
    options.AbortOnConnectFail = false;
    return ConnectionMultiplexer.Connect(options);
});
builder.Services.AddSingleton<IIdempotencyStore, RedisIdempotencyStore>();
builder.Services.AddSingleton<IdempotencyCoordinator>();

var mongoConnection = builder.Configuration.GetConnectionString("Mongo")
    ?? throw new InvalidOperationException("ConnectionStrings__Mongo nao configurada.");
builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoConnection));
builder.Services.AddSingleton(new OutboxMongoSettings
{
    Database = builder.Configuration["Mongo:OutboxDatabase"] ?? "ledger_outbox",
    Collection = builder.Configuration["Mongo:OutboxCollection"] ?? "outbox",
});
builder.Services.AddSingleton<IOutboxStore, MongoOutboxStore>();

builder.Services.AddSingleton<ResiliencePipelineFactory>();

var grpcOptions = builder.Configuration.GetSection(GrpcOptions.SectionName).Get<GrpcOptions>() ?? new GrpcOptions();
var grpcChannel = GrpcChannel.ForAddress(grpcOptions.MovimentacoesAddress);
builder.Services.AddSingleton(new LedgerMovimentacoes.LedgerMovimentacoesClient(grpcChannel));
builder.Services.AddSingleton<GrpcGateway>();

var rateLimitOptions = builder.Configuration.GetSection(RateLimitingOptions.SectionName).Get<RateLimitingOptions>() ?? new RateLimitingOptions();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
        RateLimitPartition.GetFixedWindowLimiter(
            "global",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimitOptions.PermitLimitPerSecond,
                Window = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.OnRejected = async (context, token) =>
    {
        var httpContext = context.HttpContext;
        var correlationId = httpContext.GetCorrelationId();
        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.Headers.RetryAfter = "1";
        await httpContext.Response.WriteAsJsonAsync(
            new Ledger.Contracts.V1.ErrorResponse("RATE_LIMITED", "Limite de requisicoes por segundo excedido.", correlationId),
            token).ConfigureAwait(false);
    };
});

var app = builder.Build();

await app.Services.GetRequiredService<IOutboxStore>().EnsureIndexesAsync(CancellationToken.None).ConfigureAwait(false);

app.UseExceptionHandler();
app.UseMiddleware<CorrelationMiddleware>();
app.UseRateLimiter();

app.MapGet("/health", static () => Results.Ok(new { status = "Healthy", service = "api" }));
app.MapCriarConta();
app.MapMovimentacoes();
app.MapSaldo();
app.MapExtrato();

app.Run();

public partial class Program;
