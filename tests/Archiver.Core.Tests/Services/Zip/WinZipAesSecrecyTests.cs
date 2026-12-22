using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Archiver.Core.Services.Zip;
using Archiver.Core.Services.Zip.Decryption;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Zip;

// T-F649: faults that leave every archive readable and every round trip green, yet give a password-protected entry
// away. Each was planted (2026-12-22) and no test saw it: a salt random in part or from System.Random, a tag compared
// up to its first wrong byte, key material left in memory.
public sealed partial class WinZipAesSecrecyTests
{
    private const int SaltBytes = 16;
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");

    // Every AES entry's counter starts at 1, so its salt alone keeps its keystream apart from another entry's.
    [Fact]
    public void Salt_EveryByteOfItIsRandom()
    {
        byte[][] salts = [.. Enumerable.Range(0, 64).Select(_ => NewSalt())];

        for (int position = 0; position < SaltBytes; position++)
        {
            // 64 random bytes hold about 57 values; fewer than 20 is out of reach by chance.
            salts.Select(s => s[position]).Distinct().Should().HaveCountGreaterThan(20, $"byte {position} of the salt is random");
        }
    }

    // A salt from System.Random looks as random to the test above and can be worked out.
    [Fact]
    public void SystemRandom_IsUsedNowhere()
    {
        SourceFiles().Where(f => SystemRandom().IsMatch(Code(f))).Select(f => Path.GetRelativePath(SrcRoot, f))
            .Should().BeEmpty("a salt or a key comes from RandomNumberGenerator, and nothing else here needs chance");
    }

    [Fact]
    public void Tag_AnyWrongByteOfIt_IsRefused()
    {
        byte[] key = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
        byte[] ciphertext = [1, 2, 3, 4, 5];
#pragma warning disable CA5350 // the WinZip AE format fixes HMAC-SHA1
        byte[] tag = HMACSHA1.HashData(key, ciphertext)[..WinZipAesReader.AuthenticationCodeLength];
#pragma warning restore CA5350

        WinZipAesReader.Authenticate(new MemoryStream(ciphertext), key, tag).Should().BeTrue();
        for (int i = 0; i < tag.Length; i++)
        {
            byte[] wrong = [.. tag];
            wrong[i] ^= 1;
            WinZipAesReader.Authenticate(new MemoryStream(ciphertext), key, wrong).Should().BeFalse($"byte {i} of the tag is wrong");
        }
    }

    // The time a comparison takes must not say how much of a forged tag was right; no test can time that reliably.
    [Fact]
    public void Tag_IsComparedInConstantTime()
    {
        string reader = Code(Path.Combine(SrcRoot, "Archiver.Core", "Services", "Zip", "Decryption", "WinZipAesReader.cs"));

        reader.Should().Contain("return CryptographicOperations.FixedTimeEquals(");
        reader.Should().NotContain("SequenceEqual");
    }

    [Fact]
    public void Keystream_IsWipedOnDispose()
    {
        var keystream = new AesCtrKeystream(new byte[32], 64);
        keystream.Apply(new byte[40], new byte[40]);
        byte[][] buffers = [Buffer(keystream, "_keystream"), Buffer(keystream, "_counterBatch")];
        buffers.Should().OnlyContain(b => b.Any(x => x != 0), "both were in use");

        keystream.Dispose();

        buffers.Should().OnlyContain(b => b.All(x => x == 0));
    }

    // Local arrays cannot be looked at from outside, so the wipes are counted; a new secret adds to its file's number.
    [Theory]
    [InlineData("WinZipAesEncryptStream.cs", "encryptionKey", "authenticationKey")]
    [InlineData("Decryption/WinZipAesReader.cs", "passwordBytes", "derived")]
    [InlineData("Decryption/EncryptedZipEntryReader.cs", "passwordBytes", "encryptionKey", "authenticationKey")]
    public void KeysAndPasswords_AreWiped(string file, params string[] secrets)
    {
        string code = Code(Path.Combine(SrcRoot, "Archiver.Core", "Services", "Zip", file));

        foreach (string secret in secrets)
            code.Should().MatchRegex($@"\n\s*CryptographicOperations\.ZeroMemory\({secret}\);", $"{secret} does not outlive its use");
    }

    private static byte[] NewSalt()
    {
        var output = new MemoryStream();
        using (new WinZipAesEncryptStream(output, "password", 0))
        {
            return output.ToArray()[..SaltBytes];
        }
    }

    private static byte[] Buffer(AesCtrKeystream keystream, string field) =>
        (byte[])typeof(AesCtrKeystream).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(keystream)!;

    private static IEnumerable<string> SourceFiles() => Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(file).Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    [GeneratedRegex(@"\bnew (System\.)?Random\(|\bRandom\.Shared\b|\bRandom \w+ = new")]
    private static partial Regex SystemRandom();

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "windows-archiver-wrapper.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Repository root not found.");
    }
}
