using Archiver.OperationUi.Core;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642, plan C: a row that ends clean while the pointer is over the stack stays where it is, so the rows under it do
// not move under a click aimed at them; it goes when the pointer leaves, or 3 s later at most.
public sealed class LeavingRowsTests
{
    [Fact]
    public void InTheStack_WithThePointerOver_TheRowIsHeld()
    {
        var leaving = new LeavingRows();

        leaving.Leave(3, stacked: true, pointerInside: true).Should().BeTrue();

        leaving.Held.Should().Equal(3);
    }

    [Fact]
    public void WithThePointerOutside_TheRowGoesAtOnce()
    {
        var leaving = new LeavingRows();

        leaving.Leave(3, stacked: true, pointerInside: false).Should().BeFalse();

        leaving.Held.Should().BeEmpty();
    }

    [Fact]
    public void OneOperationAlone_IsNeverHeld_NothingCanMoveUnderTheClick()
    {
        var leaving = new LeavingRows();

        leaving.Leave(3, stacked: false, pointerInside: true).Should().BeFalse();
    }

    [Fact]
    public void ThePointerLeaving_ReleasesEveryHeldRow()
    {
        var leaving = new LeavingRows();
        leaving.Leave(3, stacked: true, pointerInside: true);
        leaving.Leave(5, stacked: true, pointerInside: true);

        leaving.PointerMoved(inside: false).Should().Equal(3, 5);

        leaving.Held.Should().BeEmpty();
    }

    [Fact]
    public void ThePointerMovingInside_ReleasesNothing()
    {
        var leaving = new LeavingRows();
        leaving.Leave(3, stacked: true, pointerInside: true);

        leaving.PointerMoved(inside: true).Should().BeEmpty();

        leaving.Held.Should().Equal(3);
    }

    [Fact]
    public void TheTimeLimit_ReleasesThemEvenWithThePointerStillOver()
    {
        var leaving = new LeavingRows();
        leaving.Leave(3, stacked: true, pointerInside: true);

        leaving.Release().Should().Equal(3);

        leaving.Held.Should().BeEmpty();
        LeavingRows.HoldAtMost.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void ReleasedTwice_GivesTheRowsOnce()
    {
        var leaving = new LeavingRows();
        leaving.Leave(3, stacked: true, pointerInside: true);
        leaving.Release();

        leaving.Release().Should().BeEmpty();
        leaving.PointerMoved(inside: false).Should().BeEmpty();
    }

    // The second row ends after the pointer left and before the next look at it: the first one's place was forgotten
    // while its dimmed row stayed on screen.
    [Fact]
    public void ARowEndingWithThePointerGone_LeavesTheHeldOnesToBeReleased()
    {
        var leaving = new LeavingRows();
        leaving.Leave(3, stacked: true, pointerInside: true);

        leaving.Leave(5, stacked: true, pointerInside: false).Should().BeFalse();

        leaving.PointerMoved(inside: false).Should().Equal(3);
    }
}
