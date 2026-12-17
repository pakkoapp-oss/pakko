using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F618: the creation card's "use more memory" checkbox; the user's request, 2026-12-17.
public sealed class MoreMemoryOptionTests
{
    [Fact]
    public void Unticked_IsPakkosDefault() =>
        MemoryBudget.CreationLimit(MoreMemoryOption.LimitBytes(userChecked: false)).Should().Be(MemoryBudget.DefaultCreation);

    // Lifted is the machine's budget (half its memory, 1 to 4 GiB), never more: the writer's job still
    // holds it.
    [Fact]
    public void Ticked_IsThisMachinesBudget()
    {
        long held = MemoryBudget.CreationLimit(MoreMemoryOption.LimitBytes(userChecked: true));

        held.Should().BeGreaterThanOrEqualTo(MemoryBudget.DefaultCreation).And.BeLessThanOrEqualTo(4L << 30);
        held.Should().Be(MemoryBudget.CreationLimit(long.MaxValue));
    }
}
