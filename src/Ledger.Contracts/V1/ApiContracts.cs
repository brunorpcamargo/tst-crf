namespace Ledger.Contracts.V1;

public sealed record CriarContaRequest(string Id, string Nome, long SaldoInicialCentavos);

public sealed record CriarContaResponse(string Id, string Nome, long SaldoCentavos, bool Criada);

public sealed record MovimentacaoRequest(string Tipo, string? ContaOrigemId, string? ContaDestinoId, long ValorCentavos);

public sealed record MovimentacaoAcceptedResponse(string OperationId, string Status, string CorrelationId);

public sealed record MovimentacaoStatusResponse(string OperationId, string Status, string CorrelationId, string? ErrorCode);

public sealed record SaldoResponse(string ContaId, long SaldoCentavos);

public sealed record ExtratoItemResponse(
    string Id,
    string ContaId,
    string OperationId,
    string CorrelationId,
    string Tipo,
    long ValorCentavos,
    long SaldoAposCentavos,
    string ParceiroContaId,
    DateTime DataHoraUtc,
    string MesReferencia,
    string Descritivo);

public sealed record ExtratoResponse(string ContaId, string? MesReferencia, IReadOnlyList<ExtratoItemResponse> Itens);

public sealed record ErrorResponse(string Codigo, string Mensagem, string CorrelationId);
