using System.Text.RegularExpressions;
using Ledger.Contracts.V1;
using Xunit;

namespace Ledger.UnitTests;

public sealed class PayloadHashTests
{
    [Fact]
    public void Compute_Normalizes_ContaIds_Trim_And_Case()
    {
        var a = PayloadHash.Compute("  Conta-1 ", "conta-2", 123);
        var b = PayloadHash.Compute("conta-1", " CONTA-2 ", 123);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Compute_Is_Deterministic()
    {
        var request = new MovimentacaoRequest("a", "b", 100);
        Assert.Equal(PayloadHash.Compute(request), PayloadHash.Compute(request));
    }

    [Fact]
    public void Compute_Differs_For_Different_Values()
    {
        Assert.NotEqual(PayloadHash.Compute("a", "b", 100), PayloadHash.Compute("a", "b", 101));
        Assert.NotEqual(PayloadHash.Compute("a", "b", 100), PayloadHash.Compute("a", "c", 100));
    }

    [Fact]
    public void Compute_Returns_Lowercase_Sha256_Hex()
    {
        var hash = PayloadHash.Compute("a", "b", 100);
        Assert.Equal(64, hash.Length);
        Assert.True(Regex.IsMatch(hash, "^[0-9a-f]{64}$"), $"Hash invalido: {hash}");
    }

    [Fact]
    public void Compute_Rejects_Blank_Ids()
    {
        Assert.Throws<ArgumentException>(() => PayloadHash.Compute("", "b", 1));
        Assert.Throws<ArgumentException>(() => PayloadHash.Compute("a", "   ", 1));
    }

    [Fact]
    public void Message_And_Request_Produce_Same_Hash()
    {
        var request = new MovimentacaoRequest("contaA", "contaB", 500);
        var message = new MovimentacaoSolicitada("op", "key", "ignorado", "contaA", "contaB", 500, "corr");
        Assert.Equal(PayloadHash.Compute(request), PayloadHash.Compute(message));
    }
}
