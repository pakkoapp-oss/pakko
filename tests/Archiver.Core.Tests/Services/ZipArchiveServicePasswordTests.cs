using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using Archiver.Core.Services.Zip;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// End-to-end T-F189 coverage — the public API/pipeline wiring on top of T-F188's decryption
/// engine (see ZipArchiveServiceExtractTests/ZipArchiveServiceTestAsyncTests' own
/// PasswordProtectedZip characterization tests for the no-resolver-wired baseline this extends).
/// </summary>
public sealed class ZipArchiveServicePasswordTests : IDisposable
{
    private const string RealPassword = "testpassword";
    private readonly ZipArchiveService _sut = new(new GroupPolicyOptions());
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static Func<PasswordPromptInfo, Task<PasswordDecision>> FixedPassword(string password, bool applyToRemaining = false) =>
        _ => Task.FromResult(new PasswordDecision { Password = password, ApplyToRemaining = applyToRemaining });

    // ── Happy path ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("encrypted_aes256.zip")]
    [InlineData("encrypted_aes128.zip")]
    [InlineData("encrypted_zipcrypto_real.zip")]
    [InlineData("encrypted_aes256_ae1.zip")]
    public async Task ExtractAsync_EncryptedFixtureWithResolver_ExtractsByteExactContent(string fixtureName)
    {
        string expected = File.ReadAllText(Path.Combine(FixtureHelper.FilesDir, "compressible.txt"));
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive(fixtureName)],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeTrue();
        string extracted = Directory.GetFiles(destDir, "compressible.txt", SearchOption.AllDirectories)
            .Should().ContainSingle().Subject;
        File.ReadAllText(extracted).Should().Be(expected);
    }

    [Fact]
    public async Task ExtractAsync_CyrillicEntryNameFixture_ExtractsUnderRealDecodedName()
    {
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_cyrillic_name.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeTrue();
        string extracted = Directory.GetFiles(destDir, "unicode_filename_привіт.txt", SearchOption.AllDirectories)
            .Should().ContainSingle().Subject;
        File.Exists(extracted).Should().BeTrue();
    }

    [Fact]
    public async Task ExtractAsync_MixedArchive_ExtractsBothEntriesAndPromptsExactlyOnce()
    {
        int promptCount = 0;
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("mixed_encrypted_and_plain.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = info =>
            {
                promptCount++;
                return Task.FromResult(new PasswordDecision { Password = RealPassword });
            },
        });

        result.Success.Should().BeTrue();
        Directory.GetFiles(destDir, "compressible.txt", SearchOption.AllDirectories).Should().ContainSingle();
        Directory.GetFiles(destDir, "readme.txt", SearchOption.AllDirectories).Should().ContainSingle();
        promptCount.Should().Be(1);
    }

    [Fact]
    public async Task ExtractAsync_ApplyToRemaining_PromptsOnlyOnceAcrossTwoArchives()
    {
        // Both archives declare the same single entry name ("compressible.txt") — a single-file
        // archive under SeparateFolders mode lands directly in the shared DestinationFolder, not
        // a per-archive subfolder (T-F154's deliberate "no redundant wrapper" behavior), so the
        // second archive's entry collides with the first's unless a conflict resolution is wired.
        int promptCount = 0;
        string archiveA = Path.Combine(_temp.Path, "a.zip");
        string archiveB = Path.Combine(_temp.Path, "b.zip");
        File.Copy(FixtureHelper.Archive("encrypted_aes256.zip"), archiveA);
        File.Copy(FixtureHelper.Archive("encrypted_aes256.zip"), archiveB);
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archiveA, archiveB],
            DestinationFolder = destDir,
            Mode = ExtractMode.SeparateFolders,
            OnConflict = ConflictBehavior.Rename,
            ResolvePasswordAsync = info =>
            {
                promptCount++;
                return Task.FromResult(new PasswordDecision { Password = RealPassword, ApplyToRemaining = true });
            },
        });

        result.Success.Should().BeTrue();
        promptCount.Should().Be(1);
        Directory.GetFiles(destDir, "compressible*.txt", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    // ── Security & Boundary ──────────────────────────────────────────────────

    [Fact]
    public async Task ExtractAsync_WrongPasswordAllAttempts_RejectsWithUnchangedMessageAndLeavesNoPartialFiles()
    {
        int promptCount = 0;
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = destDir,
            ResolvePasswordAsync = _ =>
            {
                promptCount++;
                return Task.FromResult(new PasswordDecision { Password = "definitely-wrong" });
            },
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be extracted.");
        promptCount.Should().Be(3); // PasswordResolver's maxAttempts for the Decrypt direction
        // T-F230: a run that produced nothing removes the destination folder it created, and no
        // staging leftover survives a rejected archive.
        Directory.Exists(destDir).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(_temp.Path).Should().NotContain(p => Path.GetFileName(p).StartsWith(".pakko-"));
    }

    // T-F301: a password remembered from an earlier archive ("apply to remaining") that does not
    // fit this one is said as such, once, without asking again (no re-prompt: user decision).
    [Fact]
    public async Task ExtractAsync_RememberedPasswordDoesNotFit_SaysSoAndDoesNotRetry()
    {
        int promptCount = 0;
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = destDir,
            ResolvePasswordAsync = _ =>
            {
                promptCount++;
                return Task.FromResult(new PasswordDecision { Password = "from-another-archive", ApplyToRemaining = true, Remembered = true });
            },
        });

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.RememberedPasswordDoesNotFit);
        promptCount.Should().Be(1);
        Directory.Exists(destDir).Should().BeFalse();
    }

    [Fact]
    public async Task ExtractAsync_RememberedPasswordFits_Extracts()
    {
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = RealPassword, ApplyToRemaining = true, Remembered = true }),
        });

        result.Errors.Should().BeEmpty();
        result.Success.Should().BeTrue();
    }
    [Fact]
    public async Task ExtractAsync_UserCancelsPasswordPrompt_RejectsWithUnchangedMessage()
    {
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = destDir,
            ResolvePasswordAsync = FixedPassword(null!),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be extracted.");
        Directory.Exists(destDir).Should().BeFalse("T-F230: nothing was produced, so the folder the run created is removed");
    }

    [Fact]
    public async Task ExtractAsync_TamperedAesFixtureCorrectPassword_HmacRejectsAndWritesNothing()
    {
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_tampered.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("authentication failed"));
        if (Directory.Exists(destDir))
            Directory.EnumerateFileSystemEntries(destDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractAsync_EncryptedEntryWithTraversalName_StillRejectedBeforeDecryption()
    {
        // Hard invariant (T-F189 design): decryption plugs in only at entry.Open()'s replacement —
        // every other extraction safety check (here, the path-traversal guard) is provably
        // unmodified. Fixture is a REAL decryptable AES-256 entry (byte-patched name only), so a
        // rejection here can only come from the traversal check, not from failed password verification.
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_with_traversal_entry.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        // Traversal escapes the whole temp destination -> InvalidDataException -> whole-archive
        // failure (same as any other traversal fixture in this suite), not a per-entry skip.
        result.Success.Should().BeFalse();
        File.Exists(Path.Combine(_temp.Path, "evil_trav.txt")).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(_temp.Path).Should().NotContain(p => Path.GetFileName(p).StartsWith(".pakko-"));
    }

    [Fact]
    public async Task ExtractAsync_EncryptedEntryMotwPropagatesToDecryptedOutput()
    {
        string zipPath = Path.Combine(_temp.Path, "encrypted.zip");
        File.Copy(FixtureHelper.Archive("encrypted_aes256.zip"), zipPath);

        byte[] zoneBytes = System.Text.Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
        try
        {
            using var adsStream = new FileStream(
                zipPath + ":Zone.Identifier", FileMode.Create, FileAccess.Write, FileShare.None);
            adsStream.Write(zoneBytes);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException)
        {
            return; // ADS not supported on this volume (non-NTFS, network, etc.) — skip gracefully
        }

        string destDir = Path.Combine(_temp.Path, "out");
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zipPath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeTrue();
        string extracted = Directory.GetFiles(destDir, "compressible.txt", SearchOption.AllDirectories)
            .Should().ContainSingle().Subject;
        File.ReadAllBytes(extracted + ":Zone.Identifier").Should().Equal(zoneBytes);
    }

    private sealed class InOrderProgress(List<ProgressReport> reports) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => reports.Add(value);
    }

    [Fact]
    public async Task ExtractAsync_EncryptedEntry_ReportsRealByteAccurateFinalProgress()
    {
        // T-F189's streaming design point (docs/DECISIONS.md): the decrypted+decompressed stream
        // is wrapped by ProgressStream exactly like entry.Open() — proves it by checking the FINAL
        // report's byte total, not report count (a single ~40 KB entry against an 80 KB copy
        // buffer can legitimately produce just one report).
        // In order: Progress<T> hands its reports to the pool, where two may swap (T-F634: the HMAC's comes first).
        var reports = new List<ProgressReport>();
        var progress = new InOrderProgress(reports);
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        }, progress);

        result.Success.Should().BeTrue();
        reports.Should().NotBeEmpty();
        reports[^1].BytesTransferred.Should().Be(40803); // compressible.txt's real uncompressed size
    }

    // ── TestAsync ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("encrypted_aes256.zip")]        // AE-2 — HMAC alone, no header CRC to check
    [InlineData("encrypted_aes256_ae1.zip")]    // AE-1 — real header CRC, TrailerCrcCheckStream drain
    [InlineData("encrypted_zipcrypto_real.zip")] // ZipCrypto — TrailerCrcCheckStream drain
    public async Task TestAsync_EncryptedFixtureWithResolver_PassesCleanly(string fixtureName)
    {
        ArchiveResult result = await _sut.TestAsync(
            [FixtureHelper.Archive(fixtureName)],
            resolvePasswordAsync: FixedPassword(RealPassword));

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task TestAsync_TamperedAesFixtureCorrectPassword_FailsOnHmac()
    {
        ArchiveResult result = await _sut.TestAsync(
            [FixtureHelper.Archive("encrypted_aes256_tampered.zip")],
            resolvePasswordAsync: FixedPassword(RealPassword));

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("authentication failed"));
    }

    // The AES extra's "real method" is outside the HMAC, and AE-2 has no CRC-32: someone without the
    // password can turn deflate into stored, and the entry then decrypts to the deflate stream
    // itself — shorter than the declared size, which is the only thing left to catch it.
    private string AesFixtureWithRealMethodChangedToStored()
    {
        byte[] zip = File.ReadAllBytes(FixtureHelper.Archive("encrypted_aes256.zip"));
        byte[] aesExtraDeflate = [0x01, 0x99, 0x07, 0x00, 0x02, 0x00, (byte)'A', (byte)'E', 0x03, 0x08, 0x00];
        int patched = 0;
        for (int i = zip.AsSpan().IndexOf(aesExtraDeflate); i >= 0;)
        {
            zip[i + 9] = 0;
            patched++;
            int next = zip.AsSpan(i + 1).IndexOf(aesExtraDeflate);
            i = next < 0 ? -1 : i + 1 + next;
        }
        patched.Should().Be(2, "the local and the central header each carry the AES extra");

        string path = Path.Combine(_temp.Path, "real_method_stored.zip");
        File.WriteAllBytes(path, zip);
        return path;
    }

    private static bool HasCode(CoreText? text, MessageCode code) =>
        text is not null && (text.Code == code || text.Arguments.OfType<CoreText>().Any(nested => HasCode(nested, code)));

    [Fact]
    public async Task TestAsync_AesRealMethodChangedToStored_FailsOnDeclaredSize()
    {
        ArchiveResult result = await _sut.TestAsync(
            [AesFixtureWithRealMethodChangedToStored()],
            resolvePasswordAsync: FixedPassword(RealPassword));

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("smaller than its declared size"));
        result.Errors.Should().Contain(e => HasCode(e.Text, MessageCode.ContentSmallerThanDeclared), "Shell and App translate by code");
    }

    [Fact]
    public async Task ExtractAsync_AesRealMethodChangedToStored_FailsAndWritesNothing()
    {
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [AesFixtureWithRealMethodChangedToStored()],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("smaller than its declared size"));
        result.Errors.Should().Contain(e => HasCode(e.Text, MessageCode.ContentSmallerThanDeclared), "Shell and App translate by code");
        if (Directory.Exists(destDir))
            Directory.EnumerateFiles(destDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task TestAsync_WrongPassword_ReportsUnchangedRejectionMessage()
    {
        ArchiveResult result = await _sut.TestAsync(
            [FixtureHelper.Archive("encrypted_aes256.zip")],
            resolvePasswordAsync: FixedPassword("definitely-wrong"));

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be tested.");
    }

    [Fact]
    public async Task TestAsync_RememberedPasswordDoesNotFit_SaysSoAndDoesNotRetry()
    {
        int promptCount = 0;

        ArchiveResult result = await _sut.TestAsync(
            [FixtureHelper.Archive("encrypted_aes256.zip")],
            resolvePasswordAsync: _ =>
            {
                promptCount++;
                return Task.FromResult(new PasswordDecision { Password = "from-another-archive", Remembered = true });
            });

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.RememberedPasswordDoesNotFit);
        promptCount.Should().Be(1);
    }
    [Fact]
    public async Task TestAsync_NoResolverWired_MatchesPreT189Message()
    {
        ArchiveResult result = await _sut.TestAsync([FixtureHelper.Archive("encrypted_aes256.zip")]);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be tested.");
    }

    // ── Unsupported compression method under encryption (T-F194, advisor-caught) ──
    // encrypted_aes256_bzip2.zip: real 7za AES-256 over BZip2 (method 12). Before T-F194,
    // WrapDecompression threw NotSupportedException — inside ResolveArchivePasswordAsync's verify
    // callback, which none of its catch filters cover, so it escaped ExtractAsync/TestAsync
    // entirely, violating "Archiver.Core services never throw to callers."

    [Fact]
    public async Task ExtractAsync_Bzip2UnderAesCorrectPassword_ReportsUnsupportedMethodWithoutThrowing()
    {
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_bzip2.zip")],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message.Contains("unsupported compression method"));
    }

    [Fact]
    public async Task TestAsync_Bzip2UnderAesCorrectPassword_ReportsUnsupportedMethodWithoutThrowing()
    {
        ArchiveResult result = await _sut.TestAsync(
            [FixtureHelper.Archive("encrypted_aes256_bzip2.zip")],
            resolvePasswordAsync: FixedPassword(RealPassword));

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message.Contains("unsupported compression method"));
    }

    [Theory]
    [InlineData((ushort)200)]
    [InlineData((ushort)2)]
    public async Task ExtractAsync_MalformedAesExtraRecord_ReportsErrorWithoutThrowing(ushort declaredSize)
    {
        string path = MalformedAesExtraFixture.Create(_temp.Path, declaredSize);

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [path],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    // T-F520: RawZipEntryLocator's English texts never reach the user. Traced: extraction and a test
    // with a password call such an archive password-protected; a plain test reports the local header
    // mismatch (T-F280). This pins the plain test; docs/DECISIONS.md, "T-F520", has the trace.
    [Fact]
    public async Task TestAsync_LocalHeaderPastTheEnd_ShowsNoTextOfPakkosOwnReader()
    {
        string path = Path.Combine(_temp.Path, "damaged_local_header.zip");
        File.Copy(FixtureHelper.Archive("extract_single_root_file.zip"), path);
        byte[] bytes = await File.ReadAllBytesAsync(path);
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        const int LocalHeaderOffsetField = 42;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + LocalHeaderOffsetField), 0x7FFF_0000u);
        await File.WriteAllBytesAsync(path, bytes);

        ArchiveResult result = await _sut.TestAsync([path]);

        result.Errors.Should().NotBeEmpty()
            .And.Contain(e => e.Text!.Code == MessageCode.LocalHeaderMismatch)
            .And.NotContain(e => e.Message.Contains("past the end"));
    }

    // T-F521: the encrypted twin of T-F520's fixture. Pakko's reader failing on the structure was taken
    // as "cannot read the encryption", and the user was told to look for a password: no password
    // opens it, it is damaged. The password is never asked for.
    [Fact]
    public async Task ExtractAsync_EncryptedLocalHeaderPastTheEnd_ReportsDamagedNotPasswordProtected()
    {
        string path = EncryptedWithLocalHeaderPastTheEnd();
        int asked = 0;

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [path],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = _ => { asked++; return Task.FromResult(new PasswordDecision { Password = RealPassword }); },
        });

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.ZipCorrupted);
        result.Errors.Should().NotContain(e => e.Message.Contains("past the end"));
        asked.Should().Be(0);
    }

    [Fact]
    public async Task TestAsync_EncryptedLocalHeaderPastTheEnd_ReportsDamagedNotPasswordProtected()
    {
        string path = EncryptedWithLocalHeaderPastTheEnd();

        ArchiveResult result = await _sut.TestAsync([path], resolvePasswordAsync: FixedPassword(RealPassword));

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.ZipCorrupted);
        result.Errors.Should().NotContain(e => e.Message.Contains("past the end"));
    }

    // T-F543: the walk for the smallest encrypted entry looked at no token; a cancel asks for nothing.
    [Fact]
    public async Task ResolveArchivePassword_ACancel_StopsBeforeAskingForAPassword()
    {
        int asked = 0;
        var resolver = new PasswordResolver(_ => { asked++; return Task.FromResult(new PasswordDecision { Password = RealPassword }); }, 3);

        Func<Task> resolve = () => ZipArchiveService.ResolveArchivePasswordAsync(
            FixtureHelper.Archive("encrypted_aes256.zip"), resolver, ZipNameCodePages.Current(), cancellationToken: new CancellationToken(true));

        await resolve.Should().ThrowAsync<OperationCanceledException>();
        asked.Should().Be(0);
    }

    private string EncryptedWithLocalHeaderPastTheEnd()
    {
        string path = Path.Combine(_temp.Path, "damaged_encrypted.zip");
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("encrypted_aes256.zip"));
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        const int LocalHeaderOffsetField = 42;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + LocalHeaderOffsetField), 0x7FFF_0000u);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData((ushort)200)]
    [InlineData((ushort)2)]
    public async Task ListEntriesAsync_MalformedAesExtraRecord_DoesNotThrow(ushort declaredSize)
    {
        string path = MalformedAesExtraFixture.Create(_temp.Path, declaredSize);

        Func<Task> act = () => _sut.ListEntriesAsync(path);

        await act.Should().NotThrowAsync();
    }

    // ── Characterization (regression, not failing-first — see docs/DECISIONS.md's T-F189 entry) ──

    [Fact]
    public async Task ExtractAsync_NoResolverWired_FullyEncryptedArchiveMessageIsByteIdenticalToPreT189()
    {
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256.zip")],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be extracted.");
    }

    [Fact]
    public async Task ExtractAsync_NoResolverWired_MixedArchiveNowCorrectlyReportsPasswordProtectedNotCorrupted()
    {
        // T-F189 deliberately WIDENED IsEncryptedZip to scan the whole central directory, not just
        // the first entry — pre-T-F189, this exact fixture (plain entry first, encrypted entry
        // second) fell through to "File has ZIP signature but appears corrupted or incomplete."
        // That was the bug being fixed, not a byte-identical baseline to preserve — see
        // docs/DECISIONS.md's T-F189 entry.
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("mixed_encrypted_and_plain.zip")],
            DestinationFolder = Path.Combine(_temp.Path, "out"),
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message == "This archive is password-protected and cannot be extracted.");
    }

    // ── ListEntriesAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListEntriesAsync_Ae2Entry_ReportsNullCrc32NotZero()
    {
        ArchiveListResult result = await _sut.ListEntriesAsync(FixtureHelper.Archive("encrypted_aes256.zip"));

        result.Success.Should().BeTrue();
        result.Entries.Should().ContainSingle().Which.Crc32.Should().BeNull();
    }

    [Fact]
    public async Task ListEntriesAsync_ZipCryptoEntry_ReportsRealNonNullCrc32()
    {
        ArchiveListResult result = await _sut.ListEntriesAsync(FixtureHelper.Archive("encrypted_zipcrypto_real.zip"));

        result.Success.Should().BeTrue();
        result.Entries.Should().ContainSingle().Which.Crc32.Should().NotBeNull().And.NotBe(0u);
    }

    [Fact]
    public async Task ListEntriesAsync_Ae1Entry_ReportsRealNonNullCrc32()
    {
        ArchiveListResult result = await _sut.ListEntriesAsync(FixtureHelper.Archive("encrypted_aes256_ae1.zip"));

        result.Success.Should().BeTrue();
        result.Entries.Should().ContainSingle().Which.Crc32.Should().NotBeNull().And.NotBe(0u);
    }

    // T-F199: the browse view marks encrypted entries without asking for a password.
    [Theory]
    [InlineData("encrypted_aes256.zip", EntryEncryption.Aes256, 2)]
    [InlineData("encrypted_aes256_ae1.zip", EntryEncryption.Aes256, 1)]
    [InlineData("encrypted_aes128.zip", EntryEncryption.Aes128, 2)]
    [InlineData("encrypted_zipcrypto_real.zip", EntryEncryption.ZipCrypto, null)]
    [InlineData("valid_single_file.zip", EntryEncryption.None, null)]
    public async Task ListEntriesAsync_ReportsEachEntrysEncryption(string fixture, EntryEncryption expected, int? aesVersion)
    {
        ArchiveListResult result = await _sut.ListEntriesAsync(FixtureHelper.Archive(fixture));

        result.Success.Should().BeTrue();
        result.Entries.Where(e => !e.IsDirectory).Should().AllSatisfy(e =>
        {
            e.Encryption.Should().Be(expected);
            e.AesVersion.Should().Be(aesVersion);
        });
    }

    [Fact]
    public async Task ListEntriesAsync_MixedArchive_MarksOnlyTheEncryptedEntry()
    {
        ArchiveListResult result = await _sut.ListEntriesAsync(FixtureHelper.Archive("mixed_encrypted_and_plain.zip"));

        result.Success.Should().BeTrue();
        result.Entries.Single(e => e.Path == "readme.txt").Encryption.Should().Be(EntryEncryption.None);
        result.Entries.Single(e => e.Path == "compressible.txt").Encryption.Should().Be(EntryEncryption.Aes256);
    }

    [Fact]
    public async Task ListEntriesAsync_StrongEncryptionFlag_ReportsUnknownNotZipCrypto()
    {
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("encrypted_zipcrypto_real.zip"));
        bytes[6] |= 0x40; // first local header's general-purpose flag, bit 6 (PKWARE strong encryption)
        string path = Path.Combine(_temp.Path, "strong.zip");
        File.WriteAllBytes(path, bytes);

        ArchiveListResult result = await _sut.ListEntriesAsync(path);

        result.Entries.Should().ContainSingle().Which.Encryption.Should().Be(EntryEncryption.Unknown);
    }

    [Fact]
    public async Task ListEntriesAsync_Aes192StrengthCode_ReportsAes192()
    {
        byte[] bytes = File.ReadAllBytes(FixtureHelper.Archive("encrypted_aes256.zip"));
        int extraStart = 30 + BitConverter.ToUInt16(bytes, 26);
        int position = extraStart;
        while (BitConverter.ToUInt16(bytes, position) != 0x9901)
            position += 4 + BitConverter.ToUInt16(bytes, position + 2);
        bytes[position + 4 + 4] = 2; // version(2) + "AE"(2), then the strength code: 2 = AES-192
        string path = Path.Combine(_temp.Path, "aes192.zip");
        File.WriteAllBytes(path, bytes);

        ArchiveListResult result = await _sut.ListEntriesAsync(path);

        result.Entries.Should().ContainSingle().Which.Encryption.Should().Be(EntryEncryption.Aes192);
    }

    [Theory]
    [InlineData((ushort)200)]
    [InlineData((ushort)2)]
    public async Task ListEntriesAsync_MalformedAesExtraRecord_StillMarksEntryEncrypted(ushort declaredSize)
    {
        string path = MalformedAesExtraFixture.Create(_temp.Path, declaredSize);

        ArchiveListResult result = await _sut.ListEntriesAsync(path);

        result.Entries.Where(e => !e.IsDirectory).Should().NotBeEmpty()
            .And.AllSatisfy(e => e.Encryption.Should().Be(EntryEncryption.Unknown));
    }

    // ── T-F193 Phase 0: Zip64 layouts, end to end ─────────────────────────────

    [Fact]
    public async Task ExtractAsync_EncryptedArchiveWithFullZip64Directory_ExtractsByteExactContent()
    {
        string zip64 = Path.Combine(_temp.Path, "zip64.zip");
        Zip64DirectoryRewriter.Rewrite(FixtureHelper.Archive("encrypted_aes256.zip"), zip64);
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [zip64],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Directory.GetFiles(destDir, "compressible.txt", SearchOption.AllDirectories).Single())
            .Should().Be(File.ReadAllText(Path.Combine(FixtureHelper.FilesDir, "compressible.txt")));
    }

    [Fact]
    public async Task ExtractAsync_StdinArchiveWithZip64LocalHeader_ExtractsByteExactContent()
    {
        string destDir = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [FixtureHelper.Archive("encrypted_aes256_stdin_zip64local.zip")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
            ResolvePasswordAsync = FixedPassword(RealPassword),
        });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Directory.GetFiles(destDir, "compressible.txt", SearchOption.AllDirectories).Single())
            .Should().Be(File.ReadAllText(Path.Combine(FixtureHelper.FilesDir, "compressible.txt")));
    }
}
