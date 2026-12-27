using System.Diagnostics;
using System.Globalization;
using Ledger.Api.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Correlation;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.Resilience;
using Microsoft.Extensions.Options;

namespace Ledger.Api.Features.Movimentacoes;

public static class MovimentacaoEndpoints
{
    public static void MapMovimentacoes(this WebApplication app)
    {
        app.MapPost("/api/v1/movimentacoes", SubmitAsync);
        app.MapGet("/api/v1/movimentacoes/{id}", GetStatusAsync);
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context,
        MovimentacaoRequest request,
        IdempotencyCoordinator idempotency,
        IOutboxStore outbox,
        GrpcGateway grpc,
        ResiliencePipelineFactory resilienceFactory,
        IOptions<ResilienceOptions> resilienceOptions,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        var idempotencyKey = context.Request.Headers[CorrelationHeaders.IdempotencyKey].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
        {
            return Results.BadRequest(new ErrorResponse("IDEMPOTENCY_KEY_OBRIGATORIA", "Header X-Idempotency-Key e obrigatorio (ate 200 caracteres).", correlationId));
        }

        var tipo = string.IsNullOrWhiteSpace(request.Tipo) ? MovimentacaoTipo.Transferencia : request.Tipo;
        switch (tipo)
        {
            case MovimentacaoTipo.Transferencia:
                if (!Guid.TryParse(request.ContaOrigemId, out _) || !Guid.TryParse(request.ContaDestinoId, out _))
                {
                    return Results.BadRequest(new ErrorResponse("VALIDACAO", "Contas de origem e destino devem ser UUIDs validos.", correlationId));
                }

                if (string.Equals(request.ContaOrigemId, request.ContaDestinoId, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new ErrorResponse("VALIDACAO", "Conta de origem e destino devem ser diferentes.", correlationId));
                }

                break;

            case MovimentacaoTipo.Credito:
                if (!Guid.TryParse(request.ContaDestinoId, out _))
                {
                    return Results.BadRequest(new ErrorResponse("VALIDACAO", "contaDestinoId deve ser um UUID valido.", correlationId));
                }

                break;

            case MovimentacaoTipo.Debito:
                if (!Guid.TryParse(request.ContaOrigemId, out _))
                {
                    return Results.BadRequest(new ErrorResponse("VALIDACAO", "contaOrigemId deve ser um UUID valido.", correlationId));
                }

                break;

            default:
                return Results.BadRequest(new ErrorResponse("VALIDACAO", "tipo deve ser transferencia, credito ou debito.", correlationId));
        }

        if (request.ValorCentavos <= 0)
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "valorCentavos deve ser maior que zero.", correlationId));
        }

        var payloadHash = PayloadHash.Compute(request);
        var operationId = Guid.CreateVersion7().ToString();
        var acquired = await idempotency.TryAcquireAsync(idempotencyKey, payloadHash, operationId, cancellationToken).ConfigureAwait(false);

        if (acquired.Outcome == IdempotencyOutcome.Conflict)
        {
            return Results.Conflict(new ErrorResponse("IDEMPOTENCY_CONFLICT", "Chave de idempotencia ja utilizada com outro payload.", correlationId));
        }

        if (acquired.Outcome == IdempotencyOutcome.Duplicate && !string.IsNullOrWhiteSpace(acquired.ExistingOperationId))
        {
            var existing = await outbox.GetByIdAsync(acquired.ExistingOperationId, cancellationToken).ConfigureAwait(false);
            var status = existing is null ? "Pendente" : MapOutboxStatus(existing.Status);
            return Results.Json(
                new MovimentacaoAcceptedResponse(acquired.ExistingOperationId, status, correlationId),
                statusCode: StatusCodes.Status202Accepted);
        }

        var now = DateTime.UtcNow;
        var document = new OutboxDocument
        {
            Id = operationId,
            TipoMovimentacao = tipo,
            IdempotencyKey = idempotencyKey,
            PayloadHash = payloadHash,
            CorrelationId = correlationId,
            TraceParent = Activity.Current?.Id,
            Status = OutboxStatus.Pending,
            Attempts = 0,
            CreatedAtUtc = now,
            NextAttemptAtUtc = now,
            ContaOrigemId = request.ContaOrigemId ?? string.Empty,
            ContaDestinoId = request.ContaDestinoId ?? string.Empty,
            ValorCentavos = request.ValorCentavos,
        };

        try
        {
            var pipeline = resilienceFactory.For("mongo-outbox", resilienceOptions.Value);
            var added = await pipeline.ExecuteAsync(
                async token => await outbox.AddAsync(document, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            if (!added.Added)
            {
                await idempotency.OverwriteAsync(idempotencyKey, payloadHash, added.Document.Id, cancellationToken).ConfigureAwait(false);
                return Results.Json(
                    new MovimentacaoAcceptedResponse(added.Document.Id, MapOutboxStatus(added.Document.Status), correlationId),
                    statusCode: StatusCodes.Status202Accepted);
            }

            return Results.Json(
                new MovimentacaoAcceptedResponse(operationId, "Pendente", correlationId),
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await idempotency.ReleaseAsync(idempotencyKey, payloadHash, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IResult> GetStatusAsync(
        string id,
        HttpContext context,
        IOutboxStore outbox,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        if (!Guid.TryParse(id, out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "id deve ser um UUID valido.", correlationId));
        }

        try
        {
            var response = await grpc.ConsultarMovimentacaoAsync(
                new ConsultarMovimentacaoGrpcRequest { OperationId = id, CorrelationId = correlationId },
                correlationId,
                cancellationToken).ConfigureAwait(false);

            if (response.Encontrada)
            {
                return Results.Ok(new MovimentacaoStatusResponse(response.OperationId, response.Status, response.CorrelationId, string.IsNullOrWhiteSpace(response.ErrorCode) ? null : response.ErrorCode));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fallback: o estado da outbox ainda informa que a operacao foi aceita.
        }

        var document = await outbox.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return Results.NotFound(new ErrorResponse("MOVIMENTACAO_NAO_ENCONTRADA", "Movimentacao nao encontrada.", correlationId));
        }

        return Results.Ok(new MovimentacaoStatusResponse(document.Id, MapOutboxStatus(document.Status), document.CorrelationId, document.LastError));
    }

    private static string MapOutboxStatus(string status) => status switch
    {
        OutboxStatus.Pending or OutboxStatus.Retry => "Pendente",
        OutboxStatus.Publishing or OutboxStatus.Published => "Processando",
        OutboxStatus.Failed => "Falha",
        _ => status,
    };
}
