using System.Security.Cryptography;
using System.Text;

namespace Ledger.Contracts.V1;

public static class PayloadHash
{
    public static string Compute(MovimentacaoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Compute(request.ContaOrigemId, request.ContaDestinoId, request.ValorCentavos);
    }

    public static string Compute(MovimentacaoSolicitada message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Compute(message.ContaOrigemId, message.ContaDestinoId, message.ValorCentavos);
    }

    public static string Compute(string contaOrigemId, string contaDestinoId, long valorCentavos)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contaOrigemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contaDestinoId);

        var canonical = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"transferencia|{contaOrigemId.Trim().ToLowerInvariant()}|{contaDestinoId.Trim().ToLowerInvariant()}|{valorCentavos}");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
