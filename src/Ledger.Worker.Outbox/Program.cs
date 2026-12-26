using System.Text.Json;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.RabbitMq;
using Ledger.Worker.Outbox.Workers;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

builder.Services.AddOptions<OutboxOptions>()
    .BindConfiguration(OutboxOptions.SectionName)
    .Validate(static options => options.BatchSize >= 1, "Outbox__BatchSize deve ser >= 1.")
    .Validate(static options => options.PollIntervalMs >= 50, "Outbox__PollIntervalMs deve ser >= 50.")
    .Validate(static options => options.MaxAttempts >= 1, "Outbox__MaxAttempts deve ser >= 1.")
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

builder.Services.AddOptions<RabbitMqOptions>()
    .BindConfiguration(RabbitMqOptions.SectionName)
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Host), "RabbitMQ__Host e obrigatorio.")
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Username), "RabbitMQ__Username e obrigatorio.")
    .Validate(static options => !string.IsNullOrWhiteSpace(options.Password), "RabbitMQ__Password e obrigatorio.")
    .ValidateOnStart();

var mongoConnection = builder.Configuration.GetConnectionString("Mongo")
    ?? throw new InvalidOperationException("ConnectionStrings__Mongo nao configurada.");
builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoConnection));
builder.Services.AddSingleton(new OutboxMongoSettings
{
    Database = builder.Configuration["Mongo:OutboxDatabase"] ?? "ledger_outbox",
    Collection = builder.Configuration["Mongo:OutboxCollection"] ?? "outbox",
});
builder.Services.AddSingleton<IOutboxStore, MongoOutboxStore>();
builder.Services.AddSingleton(sp => new RabbitMqPublisher(sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value));
builder.Services.AddHostedService<OutboxPublisherWorker>();

var app = builder.Build();

app.MapGet("/health/ready", static () => Results.Ok(new { status = "Healthy", role = "outbox" }));

app.Run();

public partial class Program;
