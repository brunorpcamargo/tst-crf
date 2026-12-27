using MongoDB.Bson.Serialization.Attributes;

namespace Ledger.Worker.Movimentacoes.Extrato;

public sealed class ExtratoDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string ContaId { get; set; } = string.Empty;
    public string OperationId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string Tipo { get; set; } = string.Empty;
    public string Descritivo { get; set; } = string.Empty;
    public long ValorCentavos { get; set; }
    public long SaldoAposCentavos { get; set; }
    public string ParceiroContaId { get; set; } = string.Empty;
    public DateTime DataHoraUtc { get; set; }
    public string MesReferencia { get; set; } = string.Empty;
}
