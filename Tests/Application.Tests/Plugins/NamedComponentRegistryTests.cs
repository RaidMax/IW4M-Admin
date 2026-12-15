using FluentAssertions;
using IW4MAdmin.Application.Plugin;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace Application.Tests.Plugins;

public class NamedComponentRegistryTests
{
    private readonly NamedComponentRegistry<IVpnLookupProvider> _registry = new();

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGet_IsCaseInsensitive()
    {
        var provider = new FakeVpnProvider("Example", VpnVerdict.Clean);
        _registry.TryAdd("a.cs", provider, out _).Should().BeTrue();

        _registry.TryGet("EXAMPLE", out var found).Should().BeTrue();
        found.Should().BeSameAs(provider);
        _registry.TryGet("missing", out _).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryAdd_SameNameFromAnotherOwner_IsRejected()
    {
        var first = new FakeVpnProvider("dup", VpnVerdict.Clean);
        _registry.TryAdd("a.cs", first, out _).Should().BeTrue();

        _registry.TryAdd("b.cs", new FakeVpnProvider("DUP", VpnVerdict.Vpn), out var existingOwner).Should().BeFalse();

        existingOwner.Should().Be("a.cs");
        _registry.TryGet("dup", out var found).Should().BeTrue();
        found.Should().BeSameAs(first);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryAdd_SameNameFromSameOwner_Replaces()
    {
        _registry.TryAdd("a.cs", new FakeVpnProvider("p", VpnVerdict.Clean), out _).Should().BeTrue();
        var replacement = new FakeVpnProvider("p", VpnVerdict.Vpn);

        _registry.TryAdd("A.CS", replacement, out _).Should().BeTrue();

        _registry.TryGet("p", out var found).Should().BeTrue();
        found.Should().BeSameAs(replacement);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RemoveOwner_RemovesOnlyThatOwnersComponents()
    {
        var mine = new FakeVpnProvider("mine", VpnVerdict.Clean);
        var theirs = new FakeVpnProvider("theirs", VpnVerdict.Clean);
        _registry.TryAdd("a.cs", mine, out _);
        _registry.TryAdd("b.cs", theirs, out _);

        var removed = _registry.RemoveOwner("a.cs");

        removed.Should().ContainSingle().Which.Should().BeSameAs(mine);
        _registry.GetAll().Should().ContainSingle().Which.Should().BeSameAs(theirs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryAdd_ComponentOfWrongContract_Throws()
    {
        var act = () => _registry.TryAdd("a.cs", new OtherComponent(), out _);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryAdd_ComponentWithoutName_Throws()
    {
        var act = () => _registry.TryAdd("a.cs", new FakeVpnProvider(" ", VpnVerdict.Clean), out _);

        act.Should().Throw<ArgumentException>();
    }

    private sealed class OtherComponent : INamedComponent
    {
        public string Name => "other";
    }
}

/// <summary>
/// Test provider returning a fixed verdict, optionally throwing or never completing.
/// </summary>
internal sealed class FakeVpnProvider(string name, VpnVerdict verdict, bool throws = false, bool hangs = false)
    : IVpnLookupProvider
{
    public string Name => name;
    public int Calls { get; private set; }

    public async Task<VpnLookupResult> LookupAsync(VpnLookupRequest request, CancellationToken token)
    {
        Calls++;

        if (throws)
        {
            throw new InvalidOperationException("provider failure");
        }

        if (hangs)
        {
            await Task.Delay(Timeout.Infinite, token);
        }

        return new VpnLookupResult(verdict);
    }
}
