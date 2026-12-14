using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F603: the creation card's "test the archive before keeping it" checkbox.
public sealed class TestArchiveOptionTests
{
    [Fact]
    public void NoPolicy_OffAndChangeable()
    {
        var policy = new GroupPolicyOptions();

        TestArchiveOption.InitiallyChecked(policy).Should().BeFalse();
        TestArchiveOption.CanChange(policy).Should().BeTrue();
    }

    [Fact]
    public void Policy_TickedAndFixed()
    {
        var policy = new GroupPolicyOptions { TestCreatedArchives = true };

        TestArchiveOption.InitiallyChecked(policy).Should().BeTrue();
        TestArchiveOption.CanChange(policy).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Requested_TheUsersTickOrThePolicy(bool userChecked, bool policy, bool expected)
    {
        TestArchiveOption.Requested(new GroupPolicyOptions { TestCreatedArchives = policy }, userChecked).Should().Be(expected);
    }

    [Fact]
    public void NullPolicy_Throws()
    {
        Action act = () => TestArchiveOption.Requested(null!, true);

        act.Should().Throw<ArgumentNullException>();
    }
}
