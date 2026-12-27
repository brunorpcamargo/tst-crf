using System.Security.Cryptography;
using System.Text;

namespace Ledger.Contracts.V1;

public static class PayloadHash
{
    public static string Compute(MovimentacaoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Compute(request.Tipo, request.ContaOrigemId, request.ContaDestinoId, request.ValorCentavos);
    }

    public static string Compute(MovimentacaoSolicitada message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Compute(message.Tipo, message.ContaOrigemId, message.ContaDestinoId, message.ValorCentavos);
    }

    public static string Compute(string contaOrigemId, string contaDestinoId, long valorCentavos)
        => Compute(MovimentacaoTipo.Transferencia, contaOrigemId, contaDestinoId, valorCentavos);

    public static string Compute(string tipo, string? contaOrigemId, string? contaDestinoId, long valorCentavos)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tipo);

        var canonical = tipo switch
        {
            MovimentacaoTipo.Credito => Canonical("credito", contaDestinoId, valorCentavos),
            MovimentacaoTipo.Debito => Canonical("debito", contaOrigemId, valorCentavos),
            _ => Canonical("transferencia", contaOrigemId, contaDestinoId, valorCentavos),
        };

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }

    private static string Canonical(string prefix, string? first, long valorCentavos)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{prefix}|{Normalize(first)}|{valorCentavos}");

    private static string Canonical(string prefix, string? first, string? second, long valorCentavos)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{prefix}|{Normalize(first)}|{Normalize(second)}|{valorCentavos}");

    private static string Normalize(string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Trim().ToLowerInvariant();
    }

    public static string ComputeReserva(ReservaSolicitada message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ComputeReserva(message.ContaId, message.ValorCentavos);
    }

    public static string ComputeReserva(string contaId, long valorCentavos)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contaId);

        var canonical = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"reserva|{contaId.Trim().ToLowerInvariant()}|{valorCentavos}");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
