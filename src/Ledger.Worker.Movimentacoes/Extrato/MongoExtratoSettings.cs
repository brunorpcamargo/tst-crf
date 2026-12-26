namespace Ledger.Worker.Movimentacoes.Extrato;

public sealed class MongoExtratoSettings
{
    public string Database { get; init; } = "ledger_extrato";
    public string Collection { get; init; } = "movimentacoes";
}
