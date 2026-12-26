using Ledger.Api.Bff.Infrastructure;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;

namespace Ledger.Api.Bff.Features.Contas;

public static class CriarContaEndpoint
{
    public static void MapCriarConta(this WebApplication app)
    {
        app.MapPost("/mobile/v1/clientes", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        CriarContaRequest request,
        HttpContext context,
        GrpcGateway grpc,
        CancellationToken cancellationToken)
    {
        var correlationId = context.GetCorrelationId();
        if (!Guid.TryParse(request.Id, out var accountId) || accountId == Guid.Empty)
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "id deve ser um UUID valido.", correlationId));
        }

        if (string.IsNullOrWhiteSpace(request.Nome) || request.Nome.Length > 200)
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "nome e obrigatorio e deve ter ate 200 caracteres.", correlationId));
        }

        if (request.SaldoInicialCentavos < 0)
        {
            return Results.BadRequest(new ErrorResponse("VALIDACAO", "saldoInicialCentavos nao pode ser negativo.", correlationId));
        }

        var response = await grpc.CriarContaAsync(
            new CriarContaGrpcRequest
            {
                Id = request.Id,
                Nome = request.Nome.Trim(),
                SaldoInicialCentavos = request.SaldoInicialCentavos,
                CorrelationId = correlationId,
            },
            correlationId,
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(new CriarContaResponse(response.Id, response.Nome, response.SaldoCentavos, response.Criada));
    }
}
