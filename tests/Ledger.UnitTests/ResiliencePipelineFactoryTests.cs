using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Resilience;
using Xunit;

namespace Ledger.UnitTests;

public sealed class ResiliencePipelineFactoryTests
{
    [Fact]
    public void Build_Returns_Pipeline_For_Valid_Options()
    {
        Assert.NotNull(ResiliencePipelineFactory.Build(new ResilienceOptions()));
    }

    [Fact]
    public void For_Caches_By_Dependency_Key()
    {
        var factory = new ResiliencePipelineFactory();
        var options = new ResilienceOptions();

        Assert.Same(factory.For("postgres", options), factory.For("postgres", options));
        Assert.NotSame(factory.For("postgres", options), factory.For("mongo", options));
    }

    [Fact]
    public void For_Rejects_Invalid_Arguments()
    {
        var factory = new ResiliencePipelineFactory();
        Assert.Throws<ArgumentNullException>(() => factory.For("x", null!));
        Assert.Throws<ArgumentException>(() => factory.For("   ", new ResilienceOptions()));
    }
}
