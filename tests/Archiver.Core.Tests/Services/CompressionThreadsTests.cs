using System.Text.RegularExpressions;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F565 (v1.12.0 batch 3): libarchive compresses xz and zstd on threads, bounded by the cores,
// -mmt, and the memory a thread costs at its level (docs/DECISIONS.md, "batch 3, step 0").
public sealed partial class CompressionThreadsTests
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024 * MiB;

    private static CompressionThreads.Limit Machine(int cores, long budget, int maxThreads = 0) => new(maxThreads, cores, budget);

    // --- Happy path ---

    [Theory]
    [InlineData("xz", 0)]
    [InlineData("xz", 1)]
    [InlineData("zstd", 1)]
    [InlineData("zstd", 9)]
    public void For_CheapLevels_TakeEveryCore(string codec, int level) =>
        CompressionThreads.For(codec, level, Machine(cores: 12, budget: 2 * GiB)).Should().Be(12);

    // T-F618: xz 9 costs a base and about a GiB a thread, beside the margin the count keeps for the estimate's error.
    [Theory]
    [InlineData(1L, 1)]
    [InlineData(2L, 1)]
    [InlineData(4L, 3)]
    public void For_Xz9_AGiBEachThread_BesideTheMargin(long budgetGiB, int expected) =>
        CompressionThreads.For("xz", 9, Machine(cores: 12, budget: budgetGiB * GiB)).Should().Be(expected);

    // T-F576: the archive helper compresses inside a job whose memory limit is the whole budget: xz 9 on
    // four threads of 1 GiB hit a 4 GiB job at once (measured). T-F618: the margin keeps it at three.
    [Theory]
    [InlineData(1L, 1)]
    [InlineData(2L, 1)]
    [InlineData(4L, 3)]
    public void InSandbox_Xz9_LeavesTheJobRoomBesideItsThreads(long jobLimitGiB, int expected) =>
        CompressionThreads.For("xz", 9, Machine(cores: 12, budget: jobLimitGiB * GiB)).Should().Be(expected);

    // T-F623: the sandbox's limit counts this machine's cores itself, as a creation's does.
    [Fact]
    public void InSandbox_TakesThisMachinesCores_AndMaxThreads() =>
        CompressionThreads.Limit.InSandbox(2, 4 * GiB).Should().Be(new CompressionThreads.Limit(2, Environment.ProcessorCount, 4 * GiB));

    // T-F618, measured: zstd 19 takes 275 MiB on one thread and about 150 more on each other.
    [Theory]
    [InlineData(1L, 4)]
    [InlineData(4L, 24)]
    public void For_Zstd19_ABaseAndAboutAHundredAndSixtyMiBEachThread(long budgetGiB, int expected) =>
        CompressionThreads.For("zstd", 19, Machine(cores: 32, budget: budgetGiB * GiB)).Should().Be(expected);

    [Fact]
    public void For_FewerCoresThanTheBudgetAllows_TheCores() =>
        CompressionThreads.For("xz", 9, Machine(cores: 2, budget: 4 * GiB)).Should().Be(2);

    [Fact]
    public void For_MaxThreadsGiven_IsTheCap() =>
        CompressionThreads.For("zstd", 1, Machine(cores: 12, budget: 4 * GiB, maxThreads: 3)).Should().Be(3);

    [Fact]
    public void For_MaxThreadsAboveTheMemoryBound_TheMemoryBoundStays() =>
        CompressionThreads.For("xz", 9, Machine(cores: 12, budget: GiB, maxThreads: 8)).Should().Be(1);

    [Fact]
    public void Option_NamesTheModule() =>
        CompressionThreads.Option("xz", 4).Should().Be("xz:threads=4");

    // --- Security & Boundary ---

    [Theory]
    [InlineData(0, 4L * 1024 * 1024 * 1024)]
    [InlineData(-3, 4L * 1024 * 1024 * 1024)]
    [InlineData(12, 0L)]
    [InlineData(12, -1L)]
    public void For_NoCoresOrNoBudget_StillOneThread(int cores, long budget) =>
        CompressionThreads.For("xz", 9, Machine(cores, budget)).Should().Be(1);

    // NoCompression asks zstd for level 0, which libzstd takes as its default, level 3: it costs what
    // level 3 does (T-F618, measured), not level 1.
    [Fact]
    public void For_ZstdLevelZero_CostsLikeLibzstdsDefaultLevel() =>
        CompressionThreads.For("zstd", 0, Machine(cores: 64, budget: GiB)).Should().Be(
            CompressionThreads.For("zstd", 3, Machine(cores: 64, budget: GiB))).And.BeLessThan(
            CompressionThreads.For("zstd", 1, Machine(cores: 64, budget: GiB)));

    [Fact]
    public void For_LevelsBetweenTheMeasuredOnes_CostTheNextMeasuredLevel()
    {
        // A level between measured ones costs what the next measured one does (T-F618: xz 4 as xz 6).
        CompressionThreads.For("xz", 4, Machine(cores: 32, budget: GiB)).Should().Be(CompressionThreads.For("xz", 6, Machine(cores: 32, budget: GiB)));
        CompressionThreads.For("zstd", 12, Machine(cores: 32, budget: GiB)).Should().Be(CompressionThreads.For("zstd", 15, Machine(cores: 32, budget: GiB)));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("bzip2")]
    [InlineData("lzma")]
    [InlineData("nosuch")]
    public void For_ACodecWithoutThreads_IsOne(string codec) =>
        CompressionThreads.For(codec, 9, Machine(cores: 12, budget: 4 * GiB)).Should().Be(1);

    // An x86 Pakko starts the 32-bit tar.exe (WOW64 redirects System32): measured on 3.8.9, xz 9 on
    // two threads and zstd 19 on twelve fail for memory there, xz 9 on one and zstd 19 on four pass.
    [Theory]
    [InlineData(true, 4L, 4L)]
    [InlineData(false, 4L, 1L)]
    [InlineData(false, 1L, 1L)]
    public void BudgetFor_A32BitTarExe_IsAtMostOneGiB(bool is64BitProcess, long machineGiB, long expectedGiB) =>
        CompressionThreads.Limit.BudgetFor(is64BitProcess, machineGiB * GiB).Should().Be(expectedGiB * GiB);

    [Theory]
    [InlineData("xz", 9, 1)]
    [InlineData("zstd", 19, 4)]
    public void For_A32BitTarExe_TheCountsThatPassedThere(string codec, int level, int expected) =>
        CompressionThreads.For(codec, level, Machine(cores: 12, budget: CompressionThreads.Limit.BudgetFor(false, 4 * GiB)))
            .Should().Be(expected);

    [Fact]
    public void OneThread_IsOne() =>
        CompressionThreads.For("zstd", 1, CompressionThreads.Limit.OneThread).Should().Be(1);

    // --- The memory budget, shared with the sandbox's job limit ---

    // User request 2026-09-25: limits for today's archives - a decoder allocates the whole
    // dictionary (7-Zip up to 1.5 GB, zstd --long=31 2 GB, RAR5 up to 4 GB). Half the machine's
    // memory, never below 1 GB nor above 4 GB.
    [Theory]
    [InlineData(0L, 1L)]
    [InlineData(2L, 1L)]
    [InlineData(4L, 2L)]
    [InlineData(6L, 3L)]
    [InlineData(8L, 4L)]
    [InlineData(64L, 4L)]
    public void MemoryBudget_HalfOfPhysicalMemoryBetweenOneAndFourGiB(long physicalGiB, long expectedGiB) =>
        MemoryBudget.For(physicalGiB * GiB).Should().Be(expectedGiB * GiB);

    // --- T-F618: one creation within its bound, planned before the start ---

    // The user's choice, 2026-12-17: one creation takes at most 1 GiB, unless the user lifts it.
    [Theory]
    [InlineData(0L, 1L, 1024L)]
    [InlineData(0L, 4L, 1024L)]
    [InlineData(-5L, 4L, 1024L)]
    [InlineData(2048L, 4L, 2048L)]
    [InlineData(65536L, 4L, 4096L)]
    [InlineData(1L, 4L, 512L)]
    public void Creation_TheDefaultGiB_OrWhatTheUserAsked_WithinTheMachine(long requestedMiB, long machineGiB, long expectedMiB) =>
        MemoryBudget.CreationFor(requestedMiB * MiB, machineGiB * GiB).Should().Be(expectedMiB * MiB);

    // The machine's budget is read from its memory, never from a field not yet set (static order).
    [Fact]
    public void ThisMachine_IsHalfTheMachinesMemory() =>
        MemoryBudget.ThisMachine.Should().Be(MemoryBudget.For(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(100)]
    public void PercentOfMemory_IsThatShareOfTheMachinesMemory(int percent) =>
        MemoryBudget.PercentOfMemory(percent).Should().BeCloseTo(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 100 * percent, 100);

    [Fact]
    public void Writer_LeavesPakkosOwnShare()
    {
        MemoryBudget.Writer(GiB).Should().Be(GiB - MemoryBudget.PakkoShare);
        MemoryBudget.Writer(MemoryBudget.CreationFor(1, 4 * GiB)).Should().BeGreaterThanOrEqualTo(256L << 20, "the least bound still leaves the writer a job");
    }

    // Every peak commit measured of the helper with that many threads (docs/DECISIONS.md, "T-F618"):
    // zstd and xz 1 on 512-625 MB, xz 6 and 9 on 1.3 GB, enough blocks for every thread's buffers.
    // An estimate under one is a writer the job limit ends (7z -mx=9 -mmemuse=2432m, exit 2).
    [Theory]
    [InlineData("zstd", 1, 8, 46)]
    [InlineData("zstd", 3, 12, 250)]
    [InlineData("zstd", 9, 12, 610)]
    [InlineData("zstd", 15, 12, 1259)]
    [InlineData("zstd", 17, 12, 1550)]
    [InlineData("zstd", 19, 1, 275)]
    [InlineData("zstd", 19, 12, 1942)]
    [InlineData("xz", 1, 12, 204)]
    [InlineData("xz", 6, 8, 1325)]
    [InlineData("xz", 6, 12, 1939)]
    [InlineData("xz", 9, 1, 676)]
    [InlineData("xz", 9, 2, 2504)]
    [InlineData("xz", 9, 3, 3564)]
    public void Estimate_IsAtLeastTheMeasuredPeak(string codec, int level, int threads, long measuredMiB) =>
        CompressionThreads.Estimate(codec, level, threads).Should().BeGreaterThanOrEqualTo(measuredMiB << 20);

    // Measured on the user's 625 MB (docs/DECISIONS.md, "T-F618"): at the default bound the helper's
    // job is 768 MiB; the count is the largest whose estimate fits beside the margin.
    [Theory]
    [InlineData("zstd", 19, 3)]
    [InlineData("zstd", 3, 12)]
    [InlineData("xz", 6, 3)]
    [InlineData("xz", 9, 1)]
    [InlineData("xz", 1, 12)]
    public void For_AtTheDefaultBound_TheMeasuredCounts(string codec, int level, int expected)
    {
        long job = MemoryBudget.Writer(MemoryBudget.CreationFor(0, 4 * GiB));
        CompressionThreads.Limit limit = Machine(cores: 12, budget: job);

        int threads = CompressionThreads.For(codec, level, limit);

        threads.Should().Be(expected);
        if (threads > 1)
            (CompressionThreads.Estimate(codec, level, threads) + CompressionThreads.Margin).Should().BeLessThanOrEqualTo(job);
        if (threads < 12)
            (CompressionThreads.Estimate(codec, level, threads + 1) + CompressionThreads.Margin).Should().BeGreaterThan(job);
    }

    // What the helper is really asked: tar.zst at -mx=9 took 1.9 GB on twelve threads (T-F619); by
    // default it fits 1 GiB, and the user lifting the bound gives it more where the machine has more.
    [Fact]
    public void HelperArguments_Zstd19_ByDefaultWithinTheBound_AndMoreWhenLifted()
    {
        var asked = new ArchiveOptions { Format = ArchiveContainerFormat.TarZst, CompressionLevel = System.IO.Compression.CompressionLevel.SmallestSize };

        int byDefault = ThreadsIn(HelperWriter.Arguments(asked));
        int lifted = ThreadsIn(HelperWriter.Arguments(asked with { MemoryLimitBytes = 64 * GiB }));

        byDefault.Should().Be(Math.Min(Environment.ProcessorCount, 3));
        (CompressionThreads.Estimate("zstd", 19, byDefault) + MemoryBudget.PakkoShare).Should().BeLessThanOrEqualTo(MemoryBudget.DefaultCreation);
        lifted.Should().BeGreaterThanOrEqualTo(byDefault);
        if (MemoryBudget.ThisMachine >= 2 * GiB && Environment.ProcessorCount > 3)
            lifted.Should().BeGreaterThan(byDefault);
    }

    // T-F629 review: the 7z header's run has the data run's job. Its two threads fit there at xz 6 by
    // default; at -mmemuse=512m (a 256 MiB job, where xz 6 on two threads is priced at 432 MiB) the header
    // steps down to xz 1, as the data does, instead of failing after all the data was compressed.
    [Theory]
    [InlineData(0, 6)]
    [InlineData(512 * MiB, 1)]
    [InlineData(600 * MiB, 1)]
    [InlineData(816 * MiB, 6)]
    public void SevenZipHeader_FitsTheJob_OnTwoThreads(long requested, int expectedLevel)
    {
        long job = MemoryBudget.Writer(MemoryBudget.CreationFor(requested, 4 * GiB));

        int level = SevenZipStreamWriter.HeaderLevel(Machine(cores: 12, budget: job));

        level.Should().Be(expectedLevel);
        (CompressionThreads.Estimate("xz", level, 2) + CompressionThreads.Margin).Should().BeLessThanOrEqualTo(job);
    }

    private static int ThreadsIn(List<string> arguments) =>
        arguments.Select(a => ZstdThreads().Match(a)).FirstOrDefault(m => m.Success) is { } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;

    [GeneratedRegex(@"zstd:threads=(\d+)")]
    private static partial Regex ZstdThreads();

    // The bound is the deciding place: only MemoryBudget reads the machine's budget for a creation, and
    // the sandbox's read jobs keep theirs (TarSandboxScope).
    [Fact]
    public void ThisMachinesBudget_IsReadOnlyForReadsAndByItsOwner()
    {
        string[] offenders = [.. SourceFiles()
            .Where(file => file != BudgetOwner && file != "Archiver.Core/Services/Sandbox/TarSandboxScope.cs")
            .Where(file => Code(file).Contains("MemoryBudget.ThisMachine", StringComparison.Ordinal))];

        offenders.Should().BeEmpty("a creation's threads and job follow MemoryBudget.Creation (T-F618)");
    }

    // --- T-F623: one equation for every writer: base + n workers + margin within the budget ---

    // .NET's chunks run in Pakko's process: its share is their base, as it is beside the helper's job.
    [Theory]
    [InlineData("Gzip", 1)]
    [InlineData("Gzip", 9)]
    [InlineData("Zstandard", 1)]
    [InlineData("Zstandard", 3)]
    [InlineData("Zstandard", 19)]
    [InlineData("Bzip2", 1)]
    [InlineData("Bzip2", 9)]
    public void ForChunks_IsTheMostWorkersWhoseCostFitsBesidePakkosShareAndTheMargin(string codec, int level)
    {
        Archiver.Core.IO.ChunkCodec chunks = Enum.Parse<Archiver.Core.IO.ChunkCodec>(codec);
        long worker = CompressionThreads.ChunkWorkerBytes(chunks, level);
        foreach (long budgetMiB in new long[] { 512, 768, 1024, 1536, 2048, 4096 })
        {
            long budget = budgetMiB << 20;

            int n = CompressionThreads.ForChunks(chunks, level, Machine(cores: 64, budget: budget));

            if (n > 1)
                (MemoryBudget.PakkoShare + n * worker + CompressionThreads.Margin).Should().BeLessThanOrEqualTo(budget, $"{codec} {level} at {budgetMiB} MiB");
            if (n < 64)
                (MemoryBudget.PakkoShare + (n + 1) * worker + CompressionThreads.Margin).Should().BeGreaterThan(budget, $"{codec} {level} at {budgetMiB} MiB");
        }
    }

    // A ZIP worker (a chunk, its deflated bound, a deflater) beside Pakko's share and the margin.
    [Fact]
    public void ForZip_IsTheMostWorkersThatFit_AndNeverMoreThanTheCores()
    {
        foreach (long budgetMiB in new long[] { 512, 768, 1024, 4096 })
        {
            long budget = budgetMiB << 20;

            int n = CompressionThreads.ForZip(Machine(cores: 37, budget: budget));

            n.Should().BeLessThanOrEqualTo(37);
            if (n > 1)
                (MemoryBudget.PakkoShare + n * CompressionThreads.ZipWorkerBytes + CompressionThreads.Margin).Should().BeLessThanOrEqualTo(budget);
            if (n < 37)
                (MemoryBudget.PakkoShare + (n + 1) * CompressionThreads.ZipWorkerBytes + CompressionThreads.Margin).Should().BeGreaterThan(budget);
        }
    }

    [Fact]
    public void ForZip_AtTheLeastBound_OnManyCores_IsHeldByTheBudget() =>
        CompressionThreads.ForZip(Machine(cores: 37, budget: MemoryBudget.MinimumCreation)).Should().BeLessThan(37);

    [Fact]
    public void ForZip_MaxThreads_Caps() =>
        CompressionThreads.ForZip(Machine(cores: 37, budget: 4 * GiB, maxThreads: 3)).Should().Be(3);

    // The split between archives written at once and the workers in each never runs more than the
    // owner's count when that count is a limit (-mmt, or fewer than the cores by memory).
    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 0)]
    [InlineData(5, 1)]
    [InlineData(40, 2)]
    [InlineData(3, 3)]
    public void SeparateZips_UnderTheOwnersLimit_NeverRunMoreWorkersThanIt(int archives, int folders)
    {
        int n = CompressionThreads.ForZip(Machine(cores: 37, budget: MemoryBudget.MinimumCreation));

        (int written, int perFolder) = ZipArchiveService.HandRolledSeparateParallelism(n, archives, folders, budgetIsALimit: true);

        int foldersRunning = Math.Min(folders, written);
        (written - foldersRunning + foldersRunning * perFolder).Should().BeLessThanOrEqualTo(n);
    }

    // The opus review (2026-12-18): with no -mmt and as many workers as cores, the folders' archives
    // took the whole budget each beside the files' (2 x 16 + 30 on 32 cores, 40 fitting 1 GiB). Past
    // the memory's count the budget is a limit too.
    [Theory]
    [InlineData(12, 30, 1)]
    [InlineData(26, 30, 1)]
    [InlineData(32, 32, 2)]
    [InlineData(64, 100, 3)]
    public void SeparateZips_WithNoMmt_NeverRunMoreWorkersThanTheMemoryHolds(int cores, int archives, int folders)
    {
        CompressionThreads.Limit limit = Machine(cores, MemoryBudget.DefaultCreation);
        int n = CompressionThreads.ForZip(limit);
        int memoryHolds = CompressionThreads.ForZip(limit with { ProcessorCount = int.MaxValue });

        (int written, int perFolder) = ZipArchiveService.HandRolledSeparateParallelism(
            n, archives, folders, ZipArchiveService.SeparateBudgetIsALimit(maxThreads: 0, n, limit));

        int foldersRunning = Math.Min(folders, written);
        (written - foldersRunning + foldersRunning * perFolder).Should().BeLessThanOrEqualTo(memoryHolds);
    }

    [Theory]
    [InlineData(0, 4L * 1024)]
    [InlineData(12, 0L)]
    [InlineData(12, 300L)]
    public void Every_NoCoresOrABudgetBelowTheBase_StillOneWorker(int cores, long budgetMiB)
    {
        CompressionThreads.Limit limit = Machine(cores, budgetMiB << 20);

        CompressionThreads.ForChunks(Archiver.Core.IO.ChunkCodec.Zstandard, 19, limit).Should().Be(1);
        CompressionThreads.ForZip(limit).Should().Be(1);
        CompressionThreads.For("zstd", 19, limit).Should().Be(1);
    }

    [Fact]
    public void Every_OneThreadAsked_IsOne()
    {
        CompressionThreads.Limit limit = Machine(cores: 12, budget: 4 * GiB, maxThreads: 1);

        CompressionThreads.ForChunks(Archiver.Core.IO.ChunkCodec.Gzip, 1, limit).Should().Be(1);
        CompressionThreads.ForZip(limit).Should().Be(1);
        CompressionThreads.For("xz", 1, limit).Should().Be(1);
    }

    // PAR2's buffers are fixed and do not grow with the cores (its workers share them); the set is
    // written after the writer, so they fit the default bound beside Pakko's share and the margin.
    [Fact]
    public void Par2Buffers_FitTheDefaultBound() =>
        (MemoryBudget.PakkoShare + Archiver.Core.Recovery.Par2SliceCombiner.MostBufferBytes + CompressionThreads.Margin)
            .Should().BeLessThanOrEqualTo(MemoryBudget.DefaultCreation);

    [Theory]
    [InlineData(1L << 40, 1)]
    [InlineData(1L << 40, 32768)]
    [InlineData(4L, 1)]
    public void Par2Range_KeepsTheOutputsWithinTheirShare(long sliceSize, int outputs) =>
        ((long)Archiver.Core.Recovery.Par2SliceCombiner.RangeWidth(sliceSize, outputs) * outputs)
            .Should().BeLessThanOrEqualTo(Math.Max(256L << 20, 4L * outputs));

    // The cores are counted by the owner alone: a writer that counted them itself would run past the
    // budget. Reading keeps the machine's (docs/DECISIONS.md, "T-F623"), listed with why.
    private static readonly (string File, int Count, string Why)[] CoreCounters =
    [
        ("Archiver.Core/Services/FileHashService.cs", 4, "hashing what is read, not a creation"),
        ("Archiver.Core/Services/ZipArchiveService.cs", 1, "a ZIP Test's readers, not a creation"),
    ];

    [Fact]
    public void TheCores_AreCountedForACreationOnlyByTheOwner()
    {
        Dictionary<string, int> allowed = CoreCounters.ToDictionary(c => c.File, c => c.Count);
        string[] offenders = [.. SourceFiles()
            .Where(file => file.StartsWith("Archiver.Core/", StringComparison.Ordinal) && file != Owner)
            .Select(file => (file, count: CoreCount().Count(Code(file))))
            .Where(f => f.count != allowed.GetValueOrDefault(f.file))
            .Select(f => $"{f.file}: {f.count}")];

        offenders.Should().BeEmpty("a creation's workers are CompressionThreads' (T-F623); reading is listed with why");
    }

    [Fact]
    public void TheCoreScan_SeesTheOwner() =>
        CoreCount().IsMatch(Code(Owner)).Should().BeTrue("the scan above must not pass vacuously");

    [GeneratedRegex(@"Environment\.ProcessorCount")]
    private static partial Regex CoreCount();

    // --- One owner ---

    private static readonly string SrcDir = Path.Combine(FindRepoRoot(), "src");
    private const string Owner = "Archiver.Core/Services/CompressionThreads.cs";

    [Fact]
    public void ThreadsOption_IsWrittenOnlyByItsOwner()
    {
        string[] offenders = [.. SourceFiles()
            .Where(file => file != Owner)
            .Where(file => ThreadsOption().IsMatch(Code(file)))];

        offenders.Should().BeEmpty("libarchive's threads option is built only by CompressionThreads (T-F565)");
    }

    [Fact]
    public void ThreadsOption_ScanSeesTheOwner() =>
        ThreadsOption().IsMatch(Code(Owner)).Should().BeTrue("the scan above must not pass vacuously");

    // libarchive applies a key without "module:" to every module, so the scan sees that form too.
    [Theory]
    [InlineData("xz:threads=2", true)]
    [InlineData("7zip:compression=zstd,threads=4", true)]
    [InlineData("threads=4", true)]
    [InlineData("\"threads=\"", true)]
    [InlineData("maxthreads=4", false)]
    [InlineData("MaxThreads = 4", false)]
    public void ThreadsOption_SeesEveryFormOfTheKey(string code, bool matches) =>
        ThreadsOption().IsMatch(code).Should().Be(matches);

    [GeneratedRegex(@"(^|[,:""\s])threads=")]
    private static partial Regex ThreadsOption();

    private const string BudgetOwner = "Archiver.Core/Services/MemoryBudget.cs";

    [Fact]
    public void PhysicalMemory_IsReadOnlyByMemoryBudget()
    {
        string[] offenders = [.. SourceFiles()
            .Where(file => file != BudgetOwner)
            .Where(file => PhysicalMemoryQuery().IsMatch(Code(file)))];

        offenders.Should().BeEmpty("the machine's memory is read only by MemoryBudget (T-F565)");
        PhysicalMemoryQuery().IsMatch(Code(BudgetOwner)).Should().BeTrue("the scan must not pass vacuously");
    }

    [GeneratedRegex(@"GetGCMemoryInfo|TotalAvailableMemoryBytes|TotalPhysicalMemory|GlobalMemoryStatusEx")]
    private static partial Regex PhysicalMemoryQuery();

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SrcDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcDir, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal));

    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(SrcDir, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
