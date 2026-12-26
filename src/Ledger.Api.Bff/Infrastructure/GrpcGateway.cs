using System.Diagnostics;
using Grpc.Core;
using Ledger.Contracts.Grpc.V1;
using Ledger.Infrastructure.Correlation;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace Ledger.Api.Bff.Infrastructure;

public sealed class GrpcGateway
{
    private readonly LedgerMovimentacoes.LedgerMovimentacoesClient _client;
    private readonly ResiliencePipeline _pipeline;
    private readonly int _timeoutSeconds;

    public GrpcGateway(LedgerMovimentacoes.LedgerMovimentacoesClient client, ResiliencePipelineFactory factory, IOptions<ResilienceOptions> options)
    {
        _client = client;
        _timeoutSeconds = Math.Max(1, options.Value.TimeoutSeconds);
        _pipeline = factory.For("grpc-movimentacoes", options.Value);
    }

    public async Task<CriarContaGrpcResponse> CriarContaAsync(CriarContaGrpcRequest request, string correlationId, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await _client.CriarContaAsync(request, CreateMetadata(correlationId), CreateDeadline(), token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SolicitarMovimentacaoGrpcResponse> SolicitarMovimentacaoAsync(SolicitarMovimentacaoGrpcRequest request, string correlationId, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await _client.SolicitarMovimentacaoAsync(request, CreateMetadata(correlationId), CreateDeadline(), token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsultarSaldoGrpcResponse> ConsultarSaldoAsync(ConsultarSaldoGrpcRequest request, string correlationId, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await _client.ConsultarSaldoAsync(request, CreateMetadata(correlationId), CreateDeadline(), token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsultarExtratoGrpcResponse> ConsultarExtratoAsync(ConsultarExtratoGrpcRequest request, string correlationId, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await _client.ConsultarExtratoAsync(request, CreateMetadata(correlationId), CreateDeadline(), token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConsultarMovimentacaoGrpcResponse> ConsultarMovimentacaoAsync(ConsultarMovimentacaoGrpcRequest request, string correlationId, CancellationToken cancellationToken)
    {
        return await _pipeline.ExecuteAsync(
            async token => await _client.ConsultarMovimentacaoAsync(request, CreateMetadata(correlationId), CreateDeadline(), token).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    private static Metadata CreateMetadata(string correlationId)
    {
        var metadata = new Metadata { { CorrelationHeaders.GrpcCorrelationId, correlationId } };
        var traceParent = Activity.Current?.Id;
        if (!string.IsNullOrWhiteSpace(traceParent))
        {
            metadata.Add(CorrelationHeaders.TraceParent, traceParent);
        }

        return metadata;
    }

    private DateTime CreateDeadline() => DateTime.UtcNow.AddSeconds(_timeoutSeconds);
}
