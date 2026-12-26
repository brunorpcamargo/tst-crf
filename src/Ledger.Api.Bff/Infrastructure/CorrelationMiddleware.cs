using System.Diagnostics;
using Ledger.Infrastructure.Correlation;

namespace Ledger.Api.Bff.Infrastructure;

public sealed class CorrelationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationMiddleware> _logger;

    public CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = context.Request.Headers[CorrelationHeaders.CorrelationId].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 128)
        {
            correlationId = Guid.CreateVersion7().ToString();
        }

        context.Items[CorrelationHeaders.CorrelationId] = correlationId;
        context.Response.Headers[CorrelationHeaders.CorrelationId] = correlationId;
        Activity.Current?.SetTag("correlation.id", correlationId);

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["correlationId"] = correlationId,
            ["traceId"] = Activity.Current?.TraceId.ToString() ?? string.Empty,
            ["spanId"] = Activity.Current?.SpanId.ToString() ?? string.Empty,
            ["httpMethod"] = context.Request.Method,
            ["httpPath"] = context.Request.Path.Value ?? string.Empty,
            ["role"] = "bff",
        }))
        {
            await _next(context);
        }
    }
}

public static class HttpContextCorrelationExtensions
{
    public static string GetCorrelationId(this HttpContext context)
    {
        return context.Items[CorrelationHeaders.CorrelationId] as string
            ?? context.Response.Headers[CorrelationHeaders.CorrelationId].FirstOrDefault()
            ?? Guid.CreateVersion7().ToString();
    }
}
