using Archiver.OperationUi.Core;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F593: a progress update fitted the window to its content again, so a size the user dragged it
// to snapped back on the next file.
public sealed class WindowFitTests
{
    [Fact]
    public void NeverFitted_Fits() =>
        WindowFit.ShouldFit(viewChanged: false, currentWidth: 522, currentHeight: 264, fitted: null).Should().BeTrue();

    [Fact]
    public void StillAtTheFittedSize_FitsAgain_SoTheContentCanGrow() =>
        WindowFit.ShouldFit(viewChanged: false, currentWidth: 522, currentHeight: 264, fitted: (522, 264)).Should().BeTrue();

    [Theory]
    [InlineData(786, 393)]
    [InlineData(522, 400)]
    [InlineData(700, 264)]
    [InlineData(400, 200)]
    public void ResizedByTheUser_KeepsTheUsersSize(int width, int height) =>
        WindowFit.ShouldFit(viewChanged: false, currentWidth: width, currentHeight: height, fitted: (522, 264)).Should().BeFalse();

    [Fact]
    public void ResizedByTheUser_ButTheViewChanged_FitsTheNewView() =>
        WindowFit.ShouldFit(viewChanged: true, currentWidth: 786, currentHeight: 393, fitted: (522, 264)).Should().BeTrue();

    // --- T-F642: the stacked window's height and place ---

    private static readonly double[] TwoRows = [96, 96];
    private static readonly double[] ThreeRows = [96, 96, 96];
    private static readonly double[] FiveRows = [96, 96, 96, 96, 96];
    private static readonly double[] SixRows = [96, 96, 96, 96, 96, 96];
    private static readonly double[] MixedRows = [96, 308, 180];
    private static readonly double[] LargeTextRows = [145, 145, 145];

    [Fact]
    public void Stack_IsTheChromePlusItsRows()
    {
        WindowFit.StackHeight(TwoRows, workAreaHeight: 1040).Should().Be(240);
        WindowFit.StackHeight(ThreeRows, workAreaHeight: 1040).Should().Be(336);
        WindowFit.StackHeight(FiveRows, workAreaHeight: 1040).Should().Be(528);
    }

    [Fact]
    public void SixRows_StopAtTheCapAndScroll() =>
        WindowFit.StackHeight(SixRows, workAreaHeight: 1040).Should().Be(WindowFit.MaxStackHeight);

    [Fact]
    public void RowsOfDifferentHeights_AddUpToTheCap() =>
        WindowFit.StackHeight(MixedRows, workAreaHeight: 1040).Should().Be(WindowFit.MaxStackHeight);

    [Fact]
    public void LargeText_Rows_StillFitUnderTheCap() =>
        WindowFit.StackHeight(LargeTextRows, workAreaHeight: 1040).Should().Be(48 + 435);

    [Theory]
    [InlineData(1000, 560)]
    [InlineData(464, 348)]
    [InlineData(150, 144)]
    public void TheCap_IsThreeQuartersOfASmallWorkArea_NeverUnderTheFloor(double workArea, double expected) =>
        WindowFit.StackHeight(SixRows, workAreaHeight: workArea).Should().Be(expected);

    [Fact]
    public void NoRows_IsTheFloor() =>
        WindowFit.StackHeight([], workAreaHeight: 1040).Should().Be(WindowFit.MinStackHeight);

    [Theory]
    [InlineData(100, 240, 100)]
    [InlineData(900, 240, 800)]
    [InlineData(-50, 240, 0)]
    [InlineData(500, 2000, 0)]
    public void Top_StaysPut_MovesUpWhenItWouldRunOff_NeverAboveTheWorkArea(int top, int height, int expected) =>
        WindowFit.StackTop(top, height, workTop: 0, workBottom: 1040).Should().Be(expected);
}
