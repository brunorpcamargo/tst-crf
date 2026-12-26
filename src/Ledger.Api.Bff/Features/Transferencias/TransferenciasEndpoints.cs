using Ledger.Api.Bff.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Correlation;

namespace Ledger.Api.Bff.Features.Transferencias;

public static class TransferenciasEndpoints
{
    public static void MapTransferencias(this WebApplication app)
    {
        app.MapPost("/mobile/v1/transferencias", SubmitAsync);
        app.MapGet("/mobile/v1/transferencias/{id}", GetStatusAsync);
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context,
        MovimentacaoRequest request,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        var idempotencyKey = context.Request.Headers[CorrelationHeaders.IdempotencyKey].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
        {
            return Results.BadRequest(new ErrorResponse("IDEMPOTENCY_KEY_OBRIGATORIA", "Header X-Idempotency-Key e obrigatorio (ate 200 caracteres).", correlationId));
        }

        if (!Guid.TryParse(request.ContaOrigemId, out _) || !Guid.TryParse(request.ContaDestinoId, out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "Contas de origem e destino devem ser UUIDs validos.", correlationId));
        }

        if (string.Equals(request.ContaOrigemId, request.ContaDestinoId, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "Conta de origem e destino devem ser diferentes.", correlationId));
        }

        if (request.ValorCentavos <= 0)
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "valorCentavos deve ser maior que zero.", correlationId));
        }

        var response = await grpc.SolicitarMovimentacaoAsync(
            new SolicitarMovimentacaoGrpcRequest
            {
                ContaOrigemId = request.ContaOrigemId,
                ContaDestinoId = request.ContaDestinoId,
                ValorCentavos = request.ValorCentavos,
                IdempotencyKey = idempotencyKey,
                CorrelationId = correlationId,
            },
            correlationId,
            cancellationToken).ConfigureAwait(false);

        return Results.Json(
            new MovimentacaoAcceptedResponse(response.OperationId, response.Status, response.CorrelationId),
            statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> GetStatusAsync(
        string id,
        HttpContext context,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        if (!Guid.TryParse(id, out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "id deve ser um UUID valido.", correlationId));
        }

        var response = await grpc.ConsultarMovimentacaoAsync(
            new ConsultarMovimentacaoGrpcRequest { OperationId = id, CorrelationId = correlationId },
            correlationId,
            cancellationToken).ConfigureAwait(false);

        if (!response.Encontrada)
        {
            return Results.NotFound(new ErrorResponse("MOVIMENTACAO_NAO_ENCONTRADA", "Movimentacao nao encontrada.", correlationId));
        }

        return Results.Ok(new MovimentacaoStatusResponse(
            response.OperationId,
            response.Status,
            response.CorrelationId,
            string.IsNullOrWhiteSpace(response.ErrorCode) ? null : response.ErrorCode));
    }
}
