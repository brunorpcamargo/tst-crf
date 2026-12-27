using System.Globalization;
using Ledger.Api.Bff.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;

namespace Ledger.Api.Bff.Features.Extrato;

public static class ExtratoEndpoint
{
    public static void MapExtrato(this WebApplication app)
    {
        app.MapGet("/mobile/v1/extrato/{contaId}", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        string contaId,
        string? mes,
        HttpContext context,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        if (!Guid.TryParse(contaId, out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "contaId deve ser um UUID valido.", correlationId));
        }

        if (!string.IsNullOrWhiteSpace(mes) && !DateTime.TryParseExact(
            mes,
            "yyyy-MM",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _))
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "mes deve estar no formato yyyy-MM.", correlationId));
        }

        var response = await grpc.ConsultarExtratoAsync(
            new ConsultarExtratoGrpcRequest
            {
                ContaId = contaId,
                MesReferencia = mes ?? string.Empty,
                CorrelationId = correlationId,
            },
            correlationId,
            cancellationToken).ConfigureAwait(false);

        if (!response.Encontrada)
        {
            return Results.NotFound(new ErrorResponse("CONTA_NAO_ENCONTRADA", "Conta nao encontrada.", correlationId));
        }

        var items = response.Itens.Select(static item => new ExtratoItemResponse(
            item.Id,
            item.ContaId,
            item.OperationId,
            item.CorrelationId,
            item.Tipo,
            item.ValorCentavos,
            item.SaldoAposCentavos,
            item.ParceiroContaId,
            DateTime.Parse(item.DataHoraUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            item.MesReferencia,
            item.Descritivo)).ToArray();

        return Results.Ok(new ExtratoResponse(contaId, string.IsNullOrWhiteSpace(mes) ? null : mes, items));
    }
}
