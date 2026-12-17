using System.Text;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F470: the helper is treated as compromisable, so its stdout is read against the protocol
// (docs/ARCHITECTURE.md, "Archive helper") and anything else fails the run.
public sealed class ArchiveHelperOutputTests
{
    private const string V = "V 6C696261726368697665";
    private const string Plain = "E 0 32768 5 1700000000 0 0 0 0061 -";
    private const string Big = "E 0 32768 3000000 1700000000 0 0 0 0061 -";

    // --- Happy path ---

    [Fact]
    public void List_ReadsEveryField_AndNamesExactly()
    {
        // "файл" + U+1F600 as a surrogate pair; a symlink to "a"; a name libarchive could not convert.
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.List,
            V,
            "E 0 32768 12 1700000000 500 0 0 044404300439043B" + "D83DDE00 -",
            "E 1 40960 0 - 0 - 0 0073 0061",
            "W 2 42 4E6F74205554462D38",
            "E 2 32768 - -5 0 1 3 - -",
            "D");

        run.Version.Should().Be("libarchive");
        run.Done.Should().BeTrue();
        run.Warned.Should().Equal(2);
        run.Entries.Should().Equal(
            new ArchiveHelperEntry(0, 0x8000, 12, 1700000000, 500, false, 0, "файл\U0001F600", null),
            new ArchiveHelperEntry(1, 0xA000, 0, null, 0, null, 0, "s", "a"),
            new ArchiveHelperEntry(2, 0x8000, null, -5, 0, true, 3, null, null));
        run.Finish(0).Should().Be(ArchiveHelperExit.Done);
    }

    [Fact]
    public void Extract_ReportsEachReadAsItArrives()
    {
        var seen = new List<(long, long)>();
        var run = new ArchiveHelperOutput(ArchiveHelperMode.Extract, (i, b) => seen.Add((i, b)));
        Feed(run, V, Plain, "E 1 32768 7 - 0 0 0 0062 -", "K 0 5", "K 1 7", "D");

        seen.Should().Equal((0L, 5L), (1L, 7L));
        run.Read.Should().Equal((0L, 5L), (1L, 7L));
    }

    // T-F479: Test reports how far into an entry the read got, so one large entry moves the bar.
    [Fact]
    public void Test_ReportsProgressWithinAnEntry_ThenItsRead()
    {
        var reading = new List<(long, long)>();
        var read = new List<(long, long)>();
        var run = new ArchiveHelperOutput(ArchiveHelperMode.Test, (i, b) => read.Add((i, b)), (i, b) => reading.Add((i, b)));
        Feed(run, V, Big, "E 1 32768 7 - 0 0 0 0062 -", "P 0 1048576", "P 0 2097152", "K 0 3000000", "K 1 7", "D");

        reading.Should().Equal((0L, 1048576L), (0L, 2097152L));
        read.Should().Equal((0L, 3000000L), (1L, 7L));
        run.Finish(0).Should().Be(ArchiveHelperExit.Done);
    }

    // T-F576: the reader's support calls, then the writer's formats and filters.
    private static readonly string[] ProbeNames =
    [
        "tar", "cpio", "7zip", "rar", "rar5", "cab", "iso9660", "ar", "raw", "gzip", "bzip2", "compress", "xz", "lzma", "lzip", "zstd",
        "w-pax_restricted", "w-7zip", "w-raw", "w-gzip", "w-bzip2", "w-xz", "w-lzma", "w-zstd",
    ];

    // T-F576: a create run says only that it finished, or how it failed.
    [Fact]
    public void Create_TakesDoneOrAFailure()
    {
        Parse(ArchiveHelperMode.Create, V, "D").Finish(0).Should().Be(ArchiveHelperExit.Done);
        ArchiveHelperOutput failed = Parse(ArchiveHelperMode.Create, V, "F -9 .");
        failed.Failure!.Code.Should().Be(-9);
        failed.Finish(1).Should().Be(ArchiveHelperExit.Archive);
        Parse(ArchiveHelperMode.Create, V, "F 0 .").Finish(7).Should().Be(ArchiveHelperExit.Capability);
    }

    // T-F576 stage C: the start of a stream, for Pakko to judge what it holds.
    [Fact]
    public void Head_ReadsTheStreamsStart()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Head, V, "H 0102FF 0", "D");

        run.Head.Should().Equal(0x01, 0x02, 0xFF);
        run.HeadEnded.Should().BeFalse();
        run.Finish(0).Should().Be(ArchiveHelperExit.Done);
        ArchiveHelperOutput ended = Parse(ArchiveHelperMode.Head, V, "H . 1", "D");
        ended.Head.Should().BeEmpty();
        ended.HeadEnded.Should().BeTrue();
    }

    // raw's one entry: its length comes as "K" in the list, the only list that may carry one.
    [Fact]
    public void List_OfAStreamWhole_TakesItsLength()
    {
        var run = new ArchiveHelperOutput(ArchiveHelperMode.List, readsLengths: true);
        Feed(run, V, "E 0 32768 - - 0 0 0 0064006100740061 -", "K 0 300000", "D");

        run.Read.Should().Equal((0L, 300000L));
        run.Finish(0).Should().Be(ArchiveHelperExit.Done);
    }

    [Fact]
    public void Probe_ReadsEverySupportCall_AndTheMissingExports()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Probe,
            [V, .. ProbeNames.Select((n, i) => i == 10 ? $"C {n} -20" : i == 15 || i == 17 ? $"C {n} -" : $"C {n} 0"), "D"]);

        run.Capabilities["tar"].Should().Be(0);
        run.Capabilities["raw"].Should().Be(0);
        run.Capabilities["bzip2"].Should().Be(-20);
        run.Capabilities["zstd"].Should().BeNull();
        run.Capabilities["w-pax_restricted"].Should().Be(0);
        run.Capabilities["w-7zip"].Should().BeNull();
        run.Finish(0).Should().Be(ArchiveHelperExit.Done);

        ArchiveHelperOutput missing = Parse(ArchiveHelperMode.List, V, "X archive_read_open", "X archive_entry_size");
        missing.MissingExports.Should().Equal("archive_read_open", "archive_entry_size");
        missing.Finish(4).Should().Be(ArchiveHelperExit.Export);
    }

    [Fact]
    public void EmptyNameAndNullVersion_AreRead()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.List, "V -", "E 0 16384 0 - 0 0 0 . -", "D");

        run.Version.Should().BeNull();
        run.Entries.Single().Name.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, "F -3 .")]
    [InlineData(1, "F -30 5472756E6361746564")]
    [InlineData(5, "F -6 .")]
    [InlineData(7, "F 0 .")]
    public void AFailedRun_AgreesWithItsExitCode(int exitCode, string failure)
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Extract, V, Plain, failure);

        run.Finish(exitCode).Should().Be((ArchiveHelperExit)exitCode);
        run.Failure.Should().NotBeNull();
        run.Done.Should().BeFalse();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void UsageAndLoadFailures_PrintNothing(int exitCode)
        => new ArchiveHelperOutput(ArchiveHelperMode.List).Finish(exitCode).Should().Be((ArchiveHelperExit)exitCode);

    // --- Security & boundary ---

    public static TheoryData<string> BrokenEntryLines =>
    [
        "E 0 32768 5 1700000000 0 0 0 0061 - x",          // a field too many
        "E 0 32768 5 1700000000 0 0 0 0061",              // a field too few
        "E 1 32768 5 1700000000 0 0 0 0061 -",            // skips index 0
        "E 00 32768 5 1700000000 0 0 0 0061 -",           // leading zero
        "E 0 65536 5 1700000000 0 0 0 0061 -",            // file type past unsigned short
        "E 0 32768 -5 1700000000 0 0 0 0061 -",           // negative size
        "E 0 32768 99999999999999999999 1 0 0 0 0061 -",  // size past long
        "E 0 32768 5 -0 0 0 0 0061 -",                    // minus zero
        "E 0 32768 5 1700000000 1000000000 0 0 0061 -",   // nanoseconds past a second
        "E 0 32768 5 - 7 0 0 0061 -",                     // nanoseconds without a time
        "E 0 32768 5 1700000000 0 2 0 0061 -",            // encrypted neither 0, 1 nor -
        "E 0 32768 5 1700000000 0 0 -1 0061 -",           // negative sparse count
        "E 0 32768 5 1700000000 0 0 0 0061a -",           // name hex not a whole code unit
        "E 0 32768 5 1700000000 0 0 0 006a -",            // lowercase hex
        "E 0 32768 5 1700000000 0 0 0 00G1 -",            // not hex
        "E 0 32768 5 1700000000 0 0 0 +061 -",            // a sign in hex
        "E 0 32768 +5 1700000000 0 0 0 0061 -",           // a plus sign
        "E 0 32768 5 17000000000000000000 0 0 0 0061 -",  // time past long
        "E 0  32768 5 1700000000 0 0 0 0061 -",           // two spaces
    ];

    [Theory]
    [MemberData(nameof(BrokenEntryLines))]
    public void AMalformedEntry_BreaksTheProtocol(string line)
        => Breaks(ArchiveHelperMode.List, V, line);

    // Review of T-F470: a size is bounded so that the sum over every entry a run may list fits a
    // long; two forged sizes near 2^62 made the reader's sum throw OverflowException out of Core.
    [Fact]
    public void ASizePastTheEntryLimit_BreaksTheProtocol()
    {
        Breaks(ArchiveHelperMode.List, V, $"E 0 32768 {ArchiveHelperOutput.MaxEntrySize + 1} - 0 0 0 0061 -");
        Breaks(ArchiveHelperMode.Extract, V, Plain, $"K 0 {ArchiveHelperOutput.MaxEntrySize + 1}");
        Breaks(ArchiveHelperMode.Test, V, Plain, $"P 0 {ArchiveHelperOutput.MaxEntrySize + 1}");
        Parse(ArchiveHelperMode.Test, V, Plain, $"P 0 {ArchiveHelperOutput.MaxEntrySize}", $"K 0 {ArchiveHelperOutput.MaxEntrySize}")
            .Read.Should().Equal((0L, ArchiveHelperOutput.MaxEntrySize));

        Parse(ArchiveHelperMode.List, V, $"E 0 32768 {ArchiveHelperOutput.MaxEntrySize} - 0 0 0 0061 -")
            .Entries.Single().Size.Should().Be(ArchiveHelperOutput.MaxEntrySize);
        ((System.Numerics.BigInteger)ArchiveHelperOutput.MaxEntrySize * ArchiveHelperOutput.MaxEntries)
            .Should().BeLessThanOrEqualTo(long.MaxValue);
    }

    [Fact]
    public void ANameLongerThanAnyWindowsPath_BreaksTheProtocol()
    {
        string name = string.Concat(Enumerable.Repeat("0061", ArchiveHelperOutput.MaxNameUnits + 1));
        Breaks(ArchiveHelperMode.List, V, $"E 0 32768 5 - 0 0 0 {name} -");

        string longest = string.Concat(Enumerable.Repeat("0061", ArchiveHelperOutput.MaxNameUnits));
        Parse(ArchiveHelperMode.List, V, $"E 0 32768 5 - 0 0 0 {longest} {longest}").Entries.Single().Name.Should().HaveLength(ArchiveHelperOutput.MaxNameUnits);
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x09)]
    [InlineData(0x0D)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public void AByteOutsidePrintableAscii_BreaksTheProtocol(byte b)
    {
        var run = new ArchiveHelperOutput(ArchiveHelperMode.List);
        run.Feed(Encoding.ASCII.GetBytes(V));
        byte[] line = [.. Encoding.ASCII.GetBytes("E 0 32768 5 - 0 0 0 0061 -"), b];

        FluentActions.Invoking(() => run.Feed(line)).Should().Throw<ArchiveHelperProtocolException>();
    }

    [Fact]
    public void TheIndexBound_IsTheEntryLimit()
        => Breaks(ArchiveHelperMode.Extract, V, Plain, $"K {ArchiveHelperOutput.MaxEntries} 1");

    // --- Misuse (lines out of place) ---

    public static TheoryData<string, string[]> OutOfPlace => new()
    {
        { "List", [Plain] },                                     // no version first
        { "List", [V, V] },                                      // two versions
        { "List", [V, Plain, "X archive_read_open"] },           // a missing export after an entry
        { "List", [V, "X Archive_Read"] },                       // not an export name
        { "List", [V, "C tar 0"] },                              // a probe line outside probe
        { "Probe", [V, Plain] },                                 // an entry in probe
        { "Probe", [V, "C cpio 0"] },                            // support calls out of order
        { "Probe", [V, "C tar 0", "D"] },                        // a probe missing calls
        { "Probe", [V, .. ProbeNames.Take(16).Select(n => $"C {n} 0"), "D"] }, // T-F576: a probe without the writer
        { "Create", [V, Plain] },                                // T-F576: an entry in create
        { "Create", [V, "K 0 5"] },                              // a read in create
        { "Create", [V, "C tar 0"] },                            // a probe line in create
        { "List", [V, Plain, "K 0 5"] },
        { "Head", [V, Plain] },                                  // T-F576 stage C: an entry in head
        { "Head", [V, "D"] },                                    // head done without its bytes
        { "Head", [V, "H 01 1", "H 01 1"] },                     // two heads
        { "Head", [V, "H 0 1"] },                                // half a byte
        { "Head", [V, "H 0g 1"] },                               // not hex
        { "Head", [V, "H " + new string('0', 2 * 65536 + 2) + " 0"] }, // more than the head's bytes
        { "Head", [V, "H 01 1", "K 0 5"] },                      // a read in head
        { "Head", [V, "H 01"] },                                 // no end flag
        { "Head", [V, "H 01 2"] },                               // an end flag that is no flag
        { "List", [V, "H 01 1"] },                               // a head in list
        { "Extract", [V, "H 01 1"] },                            // a head in extract                         // a read in list
        { "Extract", [V, Plain, "K 1 5"] },                      // a read of an entry not listed
        { "Extract", [V, Plain, "E 1 32768 5 - 0 0 0 0062 -", "K 1 5", "K 0 5"] }, // reads out of order
        { "Extract", [V, Plain, "K 0 5", "K 0 5"] },             // a read twice
        { "List", [V, "W 1 42 ."] },                             // a warning not for the next entry
        { "List", [V, "W 0 42 .", "W 0 42 ."] },                 // two warnings for one entry
        { "List", [V, "W 0 42 41"+ "4"] },                       // half a hex byte
        { "List", [V, Plain, "P 0 5"] },                         // T-F479: progress in list
        { "Extract", [V, Plain, "P 0 5"] },                      // progress in extract
        { "Probe", [V, "P 0 5"] },                               // progress in probe
        { "Test", [V, Plain, "P 1 5"] },                         // progress of an entry not listed
        { "Test", [V, Plain, "K 0 5", "P 0 6"] },                // progress of an entry already read
        { "Test", [V, Plain, "P 0 6", "P 0 5"] },                // progress going back
        { "Test", [V, Plain, "P 0 6", "P 0 6"] },                // progress standing still
        { "Test", [V, Plain, "P 0 0"] },                         // progress of nothing
        { "Test", [V, Plain, "E 1 32768 5 - 0 0 0 0062 -", "P 0 6", "P 1 6"] }, // another entry's progress mid-read
        { "Test", [V, Plain, "E 1 32768 5 - 0 0 0 0062 -", "P 0 6", "K 1 6"] }, // another entry's read mid-read
        { "Test", [V, Plain, "P 0 6", "K 0 5"] },                // a read shorter than its progress
        { "Test", [V, Plain, "P 00 6"] },                        // leading zero
        { "Test", [V, Plain, "P 0 6 1"] },                       // a field too many
        { "Test", [V, Plain, "P 0"] },                           // a field too few
        { "Test", [V, Plain, "P 0 6", "D"] },                    // done with a read under way
        { "Test", [V, Plain, "D", "P 0 6"] },                    // progress after done
        { "List", [V, "D", Plain] },                             // a line after done
        { "List", [V, "F -30 .", "D"] },                         // done after a failure
        { "List", [V, "Q 1"] },                                  // a line the protocol does not have
        { "List", [V, ""] },                                     // an empty line
        { "List", [V, "D "] },                                   // a trailing space
    };

    [Theory]
    [MemberData(nameof(OutOfPlace))]
    public void ALineOutOfPlace_BreaksTheProtocol(string mode, string[] lines)
        => Breaks(Enum.Parse<ArchiveHelperMode>(mode), lines);

    // --- Error path (an exit code that disagrees with the output) ---

    public static TheoryData<int, string[]> Disagreeing => new()
    {
        { 0, [V, Plain] },              // success without "D"
        { 1, [V, Plain, "D"] },         // a failure that printed "D"
        { 1, [V, Plain] },              // a failure without "F"
        { 1, [V, "F 0 ."] },            // an archive failure with the capability code
        { 7, [V, "F -3 ."] },           // a capability failure with another code
        { 5, [V, "F -3 ."] },           // a selection failure with another code
        { 2, [V] },                     // usage after output
        { 6, [V, Plain, "D"] },         // a write failure that printed "D"
        { 8, [V, "D"] },                // no such exit code
        { -1, [V, "D"] },
    };

    [Theory]
    [MemberData(nameof(Disagreeing))]
    public void AnExitCodeAgainstTheOutput_BreaksTheProtocol(int exitCode, string[] lines)
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Extract, lines);

        FluentActions.Invoking(() => run.Finish(exitCode)).Should().Throw<ArchiveHelperProtocolException>();
    }

    // --- Harness ---

    // T-F470 review: an unpaired surrogate is no name Windows or a reader of it can rely on; the
    // parser keeps it (it reads, it does not judge), the scan refuses the archive.
    // Built from code units: xUnit carries a lone surrogate in InlineData as U+FFFD.
    [Theory]
    [InlineData("a", 0xD800, "b")]
    [InlineData("a", 0xDC00, "")]
    [InlineData("", 0xDC00, "x")]
    [InlineData("d/", 0xD83D, "")]
    public void TheScan_RefusesANameWithALoneSurrogate(string before, int unit, string after)
    {
        string name = before + (char)unit + after;
        IndexedCatalog.IsUnsafeName(name).Should().BeTrue();
        IndexedCatalog.IsUnsafeName("ok.txt").Should().BeFalse();
    }

    [Fact]
    public void TheScan_RefusesAPairInTheWrongOrder()
    {
        string name = "" + (char)0xDC00 + (char)0xD800;
        IndexedCatalog.IsUnsafeName(name).Should().BeTrue();
        IndexedCatalog.IsUnsafeName("ok.txt").Should().BeFalse();
    }

    [Fact]
    public void TheScan_TakesASurrogatePair()
        => IndexedCatalog.IsUnsafeName("\U0001F600.txt").Should().BeFalse();

    // T-F542: a run given onEntry passes each entry on and keeps none; its count and digest are the
    // ones a run that keeps them has, and the digest follows the entries' order.
    [Fact]
    public void OnEntry_PassesEntriesOn_KeepsNone_SameCountAndDigest()
    {
        string[] lines = ["V 6C", "E 0 32768 1 - 0 0 0 0061 -", "E 1 32768 2 - 0 0 0 0062 -", "D"];
        var passed = new List<ArchiveHelperEntry>();
        var streamed = new ArchiveHelperOutput(ArchiveHelperMode.List, onEntry: passed.Add);
        Feed(streamed, lines);
        ArchiveHelperOutput kept = Parse(ArchiveHelperMode.List, lines);
        ArchiveHelperOutput swapped = Parse(ArchiveHelperMode.List,
            "V 6C", "E 0 32768 2 - 0 0 0 0062 -", "E 1 32768 1 - 0 0 0 0061 -", "D");

        passed.Should().Equal(kept.Entries);
        streamed.Entries.Should().BeEmpty();
        streamed.EntryCount.Should().Be(2);
        streamed.ListingDigest.ToArray().Should().Equal(kept.ListingDigest.ToArray());
        swapped.ListingDigest.ToArray().Should().NotEqual(kept.ListingDigest.ToArray());
    }

    // --- T-F622: decompress ---

    private const string Data = "E 0 32768 - - 0 0 0 0064006100740061 -";

    [Fact]
    public void Decompress_TheWholeStream_IsWhole()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Decompress, V, Data, "K 0 300000", "D");

        ArchiveHelperExit exit = run.Finish(0);

        HelperDecompression.Verdict((exit, string.Empty), run, 300000).Should().BeNull();
    }

    [Theory]
    [InlineData(299999)]
    [InlineData(300001)]
    public void Decompress_ACountThatIsNotTheBytesRead_IsNotWhole(long read)
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Decompress, V, Data, "K 0 300000", "D");

        ArchiveHelperExit exit = run.Finish(0);

        HelperDecompression.Verdict((exit, string.Empty), run, read).Should().NotBeNull();
    }

    [Fact]
    public void Decompress_AFailedExit_IsNotWhole_WhateverItCounted()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Decompress, V, Data, "K 0 5", "F -3 .");

        ArchiveHelperExit exit = run.Finish(1);

        HelperDecompression.Verdict((exit, string.Empty), run, 5)!.English.Should().Contain("exit 1", "an own failure has no words of its own");
    }

    [Fact]
    public void Decompress_ALimitHit_IsTheReason()
    {
        ArchiveHelperOutput run = Parse(ArchiveHelperMode.Decompress, V, Data);

        HelperDecompression.Verdict((ArchiveHelperExit.Archive, "the sandbox's memory limit"), run, 0)!.English.Should().Contain("memory limit");
    }

    [Fact]
    public void Decompress_NoEntry_IsNotWhole() =>
        HelperDecompression.Verdict((ArchiveHelperExit.Done, string.Empty), Parse(ArchiveHelperMode.Decompress, V), 0).Should().NotBeNull();

    [Fact]
    public void Decompress_ACountForNoEntry_Breaks() => Breaks(ArchiveHelperMode.Decompress, V, "K 0 5");

    [Fact]
    public void Decompress_AHead_Breaks() => Breaks(ArchiveHelperMode.Decompress, V, "H 00 1");

    private static ArchiveHelperOutput Parse(ArchiveHelperMode mode, params string[] lines)
    {
        var run = new ArchiveHelperOutput(mode);
        Feed(run, lines);
        return run;
    }

    private static void Feed(ArchiveHelperOutput run, params string[] lines)
    {
        foreach (string line in lines)
            run.Feed(Encoding.ASCII.GetBytes(line));
    }

    private static void Breaks(ArchiveHelperMode mode, params string[] lines)
        => FluentActions.Invoking(() => Parse(mode, lines)).Should().Throw<ArchiveHelperProtocolException>();
}
