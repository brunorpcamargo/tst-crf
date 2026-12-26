namespace Ledger.Infrastructure.Options;

public sealed class GrpcOptions
{
    public const string SectionName = "Grpc";

    public int Port { get; set; } = 8082;
    public string MovimentacoesAddress { get; set; } = "http://worker-movimentacoes:8082";
}
