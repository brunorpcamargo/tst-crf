using System.Diagnostics;
using System.Globalization;
using Grpc.Core;
using Ledger.Contracts.Grpc.V1;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.Resilience;
using Ledger.Worker.Movimentacoes.Data;
using Ledger.Worker.Movimentacoes.Extrato;
using Microsoft.Extensions.Options;

namespace Ledger.Worker.Movimentacoes.Grpc;

public sealed class MovimentacoesGrpcService : LedgerMovimentacoes.LedgerMovimentacoesBase
{
    private readonly TransferService _transferService;
    private readonly MongoExtratoStore _extratoStore;
    private readonly IOutboxStore _outboxStore;
    private readonly ResiliencePipelineFactory _pipelineFactory;
    private readonly IOptions<ResilienceOptions> _resilienceOptions;
    private readonly ILogger<MovimentacoesGrpcService> _logger;

    public MovimentacoesGrpcService(
        TransferService transferService,
        MongoExtratoStore extratoStore,
        IOutboxStore outboxStore,
        ResiliencePipelineFactory pipelineFactory,
        IOptions<ResilienceOptions> resilienceOptions,
        ILogger<MovimentacoesGrpcService> logger)
    {
        _transferService = transferService;
        _extratoStore = extratoStore;
        _outboxStore = outboxStore;
        _pipelineFactory = pipelineFactory;
        _resilienceOptions = resilienceOptions;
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

    public override async Task<SolicitarMovimentacaoGrpcResponse> SolicitarMovimentacao(SolicitarMovimentacaoGrpcRequest request, ServerCallContext context)
    {
        var correlationId = ResolveCorrelationId(request.CorrelationId, context);
        using var scope = BeginScope(correlationId, "SolicitarMovimentacao");

        var tipo = string.IsNullOrWhiteSpace(request.Tipo) ? MovimentacaoTipo.Transferencia : request.Tipo;

        string? contaOrigemId = null;
        string? contaDestinoId = null;
        switch (tipo)
        {
            case MovimentacaoTipo.Transferencia:
                if (!Guid.TryParse(request.ContaOrigemId, out var origemId) || origemId == Guid.Empty ||
                    !Guid.TryParse(request.ContaDestinoId, out var destinoId) || destinoId == Guid.Empty)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "conta_origem_id e conta_destino_id devem ser UUIDs validos."));
                }

                if (origemId == destinoId)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "conta de origem e destino devem ser diferentes."));
                }

                contaOrigemId = request.ContaOrigemId;
                contaDestinoId = request.ContaDestinoId;
                break;

            case MovimentacaoTipo.Credito:
                if (!Guid.TryParse(request.ContaDestinoId, out var creditoId) || creditoId == Guid.Empty)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "conta_destino_id deve ser um UUID valido."));
                }

                contaDestinoId = request.ContaDestinoId;
                break;

            case MovimentacaoTipo.Debito:
                if (!Guid.TryParse(request.ContaOrigemId, out var debitoId) || debitoId == Guid.Empty)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "conta_origem_id deve ser um UUID valido."));
                }

                contaOrigemId = request.ContaOrigemId;
                break;

            default:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "tipo deve ser transferencia, credito ou debito."));
        }

        if (request.ValorCentavos <= 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "valor_centavos deve ser maior que zero."));
        }

        var idempotencyKey = request.IdempotencyKey?.Trim() ?? string.Empty;
        if (idempotencyKey.Length is 0 or > 200)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "idempotency_key e obrigatoria (ate 200 caracteres)."));
        }

        var payloadHash = PayloadHash.Compute(tipo, contaOrigemId, contaDestinoId, request.ValorCentavos);
        var operationId = Guid.CreateVersion7().ToString();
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
            ContaOrigemId = contaOrigemId ?? string.Empty,
            ContaDestinoId = contaDestinoId ?? string.Empty,
            ValorCentavos = request.ValorCentavos,
        };

        var pipeline = _pipelineFactory.For("mongo-outbox", _resilienceOptions.Value);
        var added = await pipeline.ExecuteAsync(
            async token => await _outboxStore.AddAsync(document, token).ConfigureAwait(false),
            context.CancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Movimentacao {OperationId} aceita (tipo={Tipo}, idempotency={IdempotencyKey}, duplicada={Duplicada}).",
            added.Document.Id,
            tipo,
            idempotencyKey,
            !added.Added);

        return new SolicitarMovimentacaoGrpcResponse
        {
            OperationId = added.Document.Id,
            Status = "Pendente",
            CorrelationId = correlationId,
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
            Descritivo = item.Descritivo,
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
