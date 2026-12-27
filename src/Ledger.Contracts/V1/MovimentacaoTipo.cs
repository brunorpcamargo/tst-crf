namespace Ledger.Contracts.V1;

public static class MovimentacaoTipo
{
    public const string Transferencia = "Transferencia";
    public const string Credito = "Credito";
    public const string Debito = "Debito";

    public static string Descritivo(string tipo) => tipo switch
    {
        Credito => "Recebimento",
        Debito => "Pagamento",
        _ => "Transferencia",
    };
}
