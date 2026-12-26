using System.Globalization;
using Grpc.Core;
using Ledger.Contracts.Grpc.V1;
using Ledger.Worker.Movimentacoes.Data;
using Ledger.Worker.Movimentacoes.Extrato;

namespace Ledger.Worker.Movimentacoes.Grpc;

public sealed class MovimentacoesGrpcService : LedgerMovimentacoes.LedgerMovimentacoesBase
{
    private readonly TransferService _transferService;
    private readonly MongoExtratoStore _extratoStore;
    private readonly ILogger<MovimentacoesGrpcService> _logger;

    public MovimentacoesGrpcService(
        TransferService transferService,
        MongoExtratoStore extratoStore,
        ILogger<MovimentacoesGrpcService> logger)
    {
        _transferService = transferService;
        _extratoStore = extratoStore;
        _logger = logger;
    }

    public override async Task<CriarContaGrpcResponse> CriarConta(CriarContaGrpcRequest request, ServerCallContext context)
    {
        var correlationId = ResolveCorrelationId(request.CorrelationId, context);
        using var scope = BeginScope(correlationId, "CriarConta");

        if (!Guid.TryParse(request.Id, out var id) || id == Guid.Empty)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "id deve ser um UUID valido."));
        }

        var nome = request.Nome?.Trim() ?? string.Empty;
        if (nome.Length is 0 or > 200)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "nome e obrigatorio e deve ter ate 200 caracteres."));
        }

        if (request.SaldoInicialCentavos < 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "saldo_inicial_centavos nao pode ser negativo."));
        }

        var result = await _transferService.CreateAccountAsync(id, nome, request.SaldoInicialCentavos, context.CancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Conta {ContaId} criada={Criada}; saldo={SaldoCentavos}.", result.Account.Id, result.Created, result.Account.SaldoCentavos);

        return new CriarContaGrpcResponse
        {
            Id = result.Account.Id.ToString(),
            Nome = result.Account.Nome,
            SaldoCentavos = result.Account.SaldoCentavos,
            Criada = result.Created,
        };
    }

    public override async Task<ConsultarSaldoGrpcResponse> ConsultarSaldo(ConsultarSaldoGrpcRequest request, ServerCallContext context)
    {
        var correlationId = ResolveCorrelationId(request.CorrelationId, context);
        using var scope = BeginScope(correlationId, "ConsultarSaldo");

        if (!Guid.TryParse(request.ContaId, out var id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "conta_id deve ser um UUID valido."));
        }

        var account = await _transferService.GetAccountAsync(id, context.CancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new ConsultarSaldoGrpcResponse { Encontrada = false, ContaId = request.ContaId };
        }

        return new ConsultarSaldoGrpcResponse
        {
            Encontrada = true,
            ContaId = account.Id.ToString(),
            SaldoCentavos = account.SaldoCentavos,
        };
    }

    public override async Task<ConsultarExtratoGrpcResponse> ConsultarExtrato(ConsultarExtratoGrpcRequest request, ServerCallContext context)
    {
        var correlationId = ResolveCorrelationId(request.CorrelationId, context);
        using var scope = BeginScope(correlationId, "ConsultarExtrato");

        if (!Guid.TryParse(request.ContaId, out var id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "conta_id deve ser um UUID valido."));
        }

        if (!string.IsNullOrWhiteSpace(request.MesReferencia) && !DateTime.TryParseExact(
            request.MesReferencia,
            "yyyy-MM",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "mes_referencia deve estar no formato yyyy-MM."));
        }

        var account = await _transferService.GetAccountAsync(id, context.CancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new ConsultarExtratoGrpcResponse { Encontrada = false };
        }

        var items = await _extratoStore.ListAsync(id.ToString(), request.MesReferencia, context.CancellationToken).ConfigureAwait(false);
        var response = new ConsultarExtratoGrpcResponse { Encontrada = true };
        response.Itens.AddRange(items.Select(static item => new ExtratoItemGrpc
        {
            Id = item.Id,
            ContaId = item.ContaId,
            OperationId = item.OperationId,
            CorrelationId = item.CorrelationId,
            Tipo = item.Tipo,
            ValorCentavos = item.ValorCentavos,
            SaldoAposCentavos = item.SaldoAposCentavos,
            ParceiroContaId = item.ParceiroContaId,
            DataHoraUtc = item.DataHoraUtc.ToString("O", CultureInfo.InvariantCulture),
            MesReferencia = item.MesReferencia,
        }));
        return response;
    }

    public override async Task<ConsultarMovimentacaoGrpcResponse> ConsultarMovimentacao(ConsultarMovimentacaoGrpcRequest request, ServerCallContext context)
    {
        var correlationId = ResolveCorrelationId(request.CorrelationId, context);
        using var scope = BeginScope(correlationId, "ConsultarMovimentacao");

        if (!Guid.TryParse(request.OperationId, out var id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "operation_id deve ser um UUID valido."));
        }

        var operation = await _transferService.GetOperationAsync(id, context.CancellationToken).ConfigureAwait(false);
        if (operation is null)
        {
            return new ConsultarMovimentacaoGrpcResponse { Encontrada = false, OperationId = request.OperationId };
        }

        return new ConsultarMovimentacaoGrpcResponse
        {
            Encontrada = true,
            OperationId = operation.Id.ToString(),
            Status = operation.Status,
            CorrelationId = operation.CorrelationId,
            ErrorCode = operation.ErrorCode ?? string.Empty,
        };
    }

    private static string ResolveCorrelationId(string requested, ServerCallContext context)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return requested;
        }

        return context.RequestHeaders.GetValue("x-correlation-id") ?? Guid.CreateVersion7().ToString();
    }

    private IDisposable? BeginScope(string correlationId, string method)
    {
        return _logger.BeginScope(new Dictionary<string, object>
        {
            ["correlationId"] = correlationId,
            ["grpcMethod"] = method,
            ["workerRole"] = "movimentacoes",
        });
    }
}
