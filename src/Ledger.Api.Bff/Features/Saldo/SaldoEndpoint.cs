using Ledger.Api.Bff.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;

namespace Ledger.Api.Bff.Features.Saldo;

public static class SaldoEndpoint
{
    public static void MapSaldo(this WebApplication app)
    {
        app.MapGet("/mobile/v1/saldo/{contaId}", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        string contaId,
        HttpContext context,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        if (!Guid.TryParse(contaId, out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "contaId deve ser um UUID valido.", correlationId));
        }

        var response = await grpc.ConsultarSaldoAsync(
            new ConsultarSaldoGrpcRequest { ContaId = contaId, CorrelationId = correlationId },
            correlationId,
            cancellationToken).ConfigureAwait(false);

        if (!response.Encontrada)
        {
            return Results.NotFound(new ErrorResponse("CONTA_NAO_ENCONTRADA", "Conta nao encontrada.", correlationId));
        }

        return Results.Ok(new SaldoResponse(response.ContaId, response.SaldoCentavos));
    }
}
