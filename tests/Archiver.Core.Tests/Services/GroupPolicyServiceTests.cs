using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// Hand-rolled fake — no mocking library is used anywhere in this repo. Values are keyed by
// (keyPath, valueName) so a test can simulate an absent key/value simply by not adding an entry.
file sealed class FakeRegistryReader : IRegistryReader
{
    private readonly Dictionary<(string KeyPath, string ValueName), int> _dwords = [];
    private readonly Dictionary<(string KeyPath, string ValueName), string[]> _multiStrings = [];

    public FakeRegistryReader WithDword(string keyPath, string valueName, int value)
    {
        _dwords[(keyPath, valueName)] = value;
        return this;
    }

    public FakeRegistryReader WithMultiString(string keyPath, string valueName, params string[] values)
    {
        _multiStrings[(keyPath, valueName)] = values;
        return this;
    }

    public int? GetDword(string keyPath, string valueName) =>
        _dwords.TryGetValue((keyPath, valueName), out int value) ? value : null;

    public string[]? GetMultiString(string keyPath, string valueName) =>
        _multiStrings.TryGetValue((keyPath, valueName), out string[]? value) ? value : null;

    public string? GetString(string keyPath, string valueName) => null;
}

public sealed class GroupPolicyServiceTests
{
    private const string PolicyKeyPath = @"Software\Policies\Pakko";
    private static readonly string[] ZipTarFormats = ["zip", "tar"];
    private static readonly string[] RarFormat = ["rar"];

    [Fact]
    public void Load_NoValuesPresent_ReturnsShippedDefaults()
    {
        GroupPolicyOptions options = GroupPolicyService.Load(new FakeRegistryReader());

        options.MotwMode.Should().Be(MotwMode.AllFiles);
        options.AllowedFormats.Should().BeNull();
        options.BlockedFormats.Should().BeNull();
        options.DisableTarExtraction.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, MotwMode.Disabled)]
    [InlineData(1, MotwMode.AllFiles)]
    [InlineData(2, MotwMode.UnsafeExtensionsOnly)]
    [InlineData(99, MotwMode.AllFiles)] // malformed/unknown value falls back to today's default
    public void Load_EnforceMotwPresent_MapsToExpectedMode(int dwordValue, MotwMode expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "EnforceMOTW", dwordValue);

        GroupPolicyService.Load(reader).MotwMode.Should().Be(expected);
    }

    // T-F360: the ADMX writes EnforceMOTW only when the policy is Enabled, so a valid value means
    // an administrator chose the mode and the user's checkbox no longer decides.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(99, false)]
    [InlineData(-1, false)]
    public void Load_EnforceMotwValue_SetsSetByPolicyOnlyForAKnownMode(int dwordValue, bool expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "EnforceMOTW", dwordValue);

        GroupPolicyService.Load(reader).MotwModeSetByPolicy.Should().Be(expected);
    }

    [Fact]
    public void Load_EnforceMotwAbsent_NotSetByPolicy()
    {
        GroupPolicyService.Load(new FakeRegistryReader()).MotwModeSetByPolicy.Should().BeFalse();
    }

    [Fact]
    public void Load_EnforceMotwAbsent_DiffersFromExplicitZero()
    {
        // DWORD=0 (Disabled) must not be conflated with an absent key (AllFiles default) —
        // absent and 0 are different registry states with different effective behavior.
        GroupPolicyOptions absent = GroupPolicyService.Load(new FakeRegistryReader());
        GroupPolicyOptions explicitZero = GroupPolicyService.Load(
            new FakeRegistryReader().WithDword(PolicyKeyPath, "EnforceMOTW", 0));

        absent.MotwMode.Should().Be(MotwMode.AllFiles);
        explicitZero.MotwMode.Should().Be(MotwMode.Disabled);
    }

    [Fact]
    public void Load_AllowedAndBlockedFormatsPresent_ReadBothLists()
    {
        FakeRegistryReader reader = new FakeRegistryReader()
            .WithMultiString(PolicyKeyPath, "AllowedFormats", "zip", "tar")
            .WithMultiString(PolicyKeyPath, "BlockedFormats", "rar");

        GroupPolicyOptions options = GroupPolicyService.Load(reader);

        options.AllowedFormats.Should().BeEquivalentTo(ZipTarFormats);
        options.BlockedFormats.Should().BeEquivalentTo(RarFormat);
    }

    [Fact]
    public void Load_EmptyMultiStringValue_TreatedAsAbsent()
    {
        FakeRegistryReader reader = new FakeRegistryReader()
            .WithMultiString(PolicyKeyPath, "AllowedFormats");

        GroupPolicyService.Load(reader).AllowedFormats.Should().BeNull();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void Load_DisableTarExtractionPresent_MapsToExpectedBool(int dwordValue, bool expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "DisableTarExtraction", dwordValue);

        GroupPolicyService.Load(reader).DisableTarExtraction.Should().Be(expected);
    }

    [Fact]
    public void Load_DisableTarExtractionAbsent_DefaultsToFalse()
    {
        GroupPolicyService.Load(new FakeRegistryReader()).DisableTarExtraction.Should().BeFalse();
    }

    // T-F275: only 1 disables recovery data; the ADMX writes 1 or 0.
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public void Load_DisableRecoveryDataPresent_MapsToExpectedBool(int dwordValue, bool expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "DisableRecoveryData", dwordValue);

        GroupPolicyService.Load(reader).DisableRecoveryData.Should().Be(expected);
    }

    [Fact]
    public void Load_DisableRecoveryDataAbsent_DefaultsToFalse()
    {
        GroupPolicyService.Load(new FakeRegistryReader()).DisableRecoveryData.Should().BeFalse();
    }

    // T-F496: only 1 forbids keeping a damaged file; absent or anything else leaves the choice to the user.
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public void Load_DisableKeepDamagedFilesPresent_MapsToExpectedBool(int dwordValue, bool expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "DisableKeepDamagedFiles", dwordValue);

        GroupPolicyService.Load(reader).DisableKeepDamagedFiles.Should().Be(expected);
    }

    [Fact]
    public void Load_DisableKeepDamagedFilesAbsent_DefaultsToFalse()
    {
        GroupPolicyService.Load(new FakeRegistryReader()).DisableKeepDamagedFiles.Should().BeFalse();
    }

    // T-F603: only 1 makes every created archive tested; absent or anything else leaves it to the user.
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public void Load_TestCreatedArchivesPresent_MapsToExpectedBool(int dwordValue, bool expected)
    {
        FakeRegistryReader reader = new FakeRegistryReader().WithDword(PolicyKeyPath, "TestCreatedArchives", dwordValue);

        GroupPolicyService.Load(reader).TestCreatedArchives.Should().Be(expected);
    }

    [Fact]
    public void Load_TestCreatedArchivesAbsent_DefaultsToFalse()
    {
        GroupPolicyService.Load(new FakeRegistryReader()).TestCreatedArchives.Should().BeFalse();
    }

    // T-F176 (test-coverage audit): GroupPolicyService.Load's only input seam is IRegistryReader,
    // whose contract (int?/string[]?) already makes a wrong RegistryValueKind unrepresentable at
    // this boundary — Win32RegistryReader's own GetDword/GetMultiString pattern-match
    // (`value is int i`, `value as string[]`) is exhaustive-safe by inspection: any CLR type
    // RegistryKey.GetValue can return other than exactly int/string[] already falls through to
    // null, and ReadValue's try/catch already treats any registry failure the same way. Testing
    // that path live would need a real HKLM write, which needs elevation Win32RegistryReader
    // hardcodes no seam to avoid — so these two cases exercise the boundary this seam CAN reach:
    // a pathologically oversized string and a malformed multi-string, both via FakeRegistryReader.
    [Fact]
    public void Load_PathologicallyLargeStringValue_DoesNotThrow()
    {
        string oversized = new('a', 5_000_000);
        FakeRegistryReader reader = new FakeRegistryReader()
            .WithMultiString(PolicyKeyPath, "AllowedFormats", oversized);

        Action act = () => GroupPolicyService.Load(reader);

        act.Should().NotThrow();
        GroupPolicyService.Load(reader).AllowedFormats.Should().BeEquivalentTo([oversized]);
    }

    [Fact]
    public void Load_MalformedMultiStringWithEmbeddedNulls_DoesNotThrow()
    {
        FakeRegistryReader reader = new FakeRegistryReader()
            .WithMultiString(PolicyKeyPath, "BlockedFormats", "zip\0tar", "\0\0\0", string.Empty);

        Action act = () => GroupPolicyService.Load(reader);

        act.Should().NotThrow();
    }
}
