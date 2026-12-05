using System.Text;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F576 batch 4b: the round trip passes on the name as Pakko wrote it or its NFC form, so a libarchive
// that does not compose on read (none measured; T-F466 measured 3.5.2 and 3.8.9 composing) is not left
// on tar.exe for it.
public sealed class HelperWriterProbeTests
{
    [Fact]
    public void TheNameAsWritten_CameBack() =>
        HelperWriterProbe.NameCameBack(HelperWriterProbe.ProbeName).Should().BeTrue();

    [Fact]
    public void ItsNfcForm_CameBack() =>
        HelperWriterProbe.NameCameBack(HelperWriterProbe.ProbeName.Normalize(NormalizationForm.FormC)).Should().BeTrue();

    [Fact]
    public void TheProbeName_HoldsAComposableMark_SoTheTwoFormsDiffer() =>
        HelperWriterProbe.ProbeName.Normalize(NormalizationForm.FormC).Should().NotBe(HelperWriterProbe.ProbeName);

    [Theory]
    [InlineData("")]
    [InlineData("?.txt")]
    [InlineData("pakko.txt")]
    public void AnotherName_DidNotComeBack(string listed) =>
        HelperWriterProbe.NameCameBack(listed).Should().BeFalse();

    [Fact]
    public void TheNameWithItsSupplementaryCharacterLost_DidNotComeBack() =>
        HelperWriterProbe.NameCameBack(HelperWriterProbe.ProbeName.Replace(char.ConvertFromUtf32(0x1F600), "??", StringComparison.Ordinal))
            .Should().BeFalse();
}
