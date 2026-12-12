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
}
