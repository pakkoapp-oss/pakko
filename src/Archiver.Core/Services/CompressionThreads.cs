namespace Archiver.Core.Services;

/// <summary>
/// T-F565: how many threads libarchive compresses xz and zstd with, and the option that says so. The
/// least of the cores, <see cref="Models.ArchiveOptions.MaxThreads"/> where given, and the most the
/// memory budget holds: T-F618, the encoder's measured base and cost per thread at the level
/// (docs/DECISIONS.md, "T-F618"), beside <see cref="Margin"/>; never fewer than one. Codecs without
/// threads (gzip, bzip2, lzma) always get one. T-F623: every writer's workers by one equation
/// (<see cref="Fit"/>): a base, a cost per worker and the margin within the budget where they run -
/// libarchive's threads in the helper's job (<see cref="For"/>), .NET's chunks (<see cref="ForChunks"/>)
/// and ZIP's workers (<see cref="ForZip"/>) in Pakko's process, whose share is their base.
/// </summary>
internal static class CompressionThreads
{
    private const long MiB = 1024L * 1024;

    /// <summary>T-F618: what the count keeps free of the budget for the estimate's error.</summary>
    internal const long Margin = 128 * MiB;

    /// <summary>What bounds the count on a machine.</summary>
    internal readonly record struct Limit(int MaxThreads, int ProcessorCount, long MemoryBudgetBytes)
    {
        /// <summary>Exactly one thread: the arguments tar.exe was given before T-F565.</summary>
        internal static Limit OneThread { get; } = new(1, 1, 0);

        /// <summary>
        /// T-F576: the archive helper compresses in a Job Object whose memory limit is
        /// <paramref name="jobLimitBytes"/>. T-F618: the estimate is the whole process's peak, so the
        /// threads get the job's limit, less <see cref="Margin"/>.
        /// </summary>
        internal static Limit InSandbox(int maxThreads, long jobLimitBytes) =>
            new(maxThreads, Environment.ProcessorCount, jobLimitBytes);

        /// <summary>This machine's cores, <paramref name="maxThreads"/> from -mmt (0 or less: no cap), and
        /// <paramref name="budgetBytes"/>, a creation's (<see cref="MemoryBudget.Creation"/>).</summary>
        internal static Limit ForCreation(int maxThreads, long budgetBytes) =>
            new(maxThreads, Environment.ProcessorCount, BudgetFor(Environment.Is64BitProcess, budgetBytes));

        /// <summary>
        /// The budget a tar.exe started from this process may use: a 32-bit process starts the 32-bit
        /// tar.exe (WOW64 redirects System32), whose address space failed xz 9 on two threads and zstd 19
        /// on twelve (measured, 3.8.9), so it gets at most 1 GiB.
        /// </summary>
        internal static long BudgetFor(bool is64BitProcess, long machineBudget) =>
            is64BitProcess ? machineBudget : Math.Min(machineBudget, 1024 * MiB);
    }

    /// <summary>The thread count for <paramref name="codec"/> ("xz", "zstd") at <paramref name="level"/>.</summary>
    internal static int For(string codec, int level, Limit limit)
    {
        return Cost(codec, level) is { } cost ? Fit(cost.Base, cost.PerThread, limit) : 1;
    }

    /// <summary>
    /// T-F579: how many chunks <see cref="IO.ChunkedCompressionStream"/> compresses at once, in Pakko's
    /// process: T-F623, Pakko's share is the base (a creation's whole budget is <paramref name="limit"/>'s).
    /// </summary>
    internal static int ForChunks(IO.ChunkCodec codec, int level, Limit limit) =>
        Fit(MemoryBudget.PakkoShare, ChunkWorkerBytes(codec, level), limit);

    /// <summary>
    /// What one .NET chunk worker costs: its chunk, its output and its coder, measured at the levels
    /// Pakko asks (docs/DECISIONS.md, "T-F579 - the plan"; T-F623, with the stream's own buffers: zstd 19
    /// rose about 117 MiB a worker, zstd 1 about 32, gzip about 9).
    /// </summary>
    internal static long ChunkWorkerBytes(IO.ChunkCodec codec, int level) => codec switch
    {
        IO.ChunkCodec.Gzip => 16 * MiB,
        IO.ChunkCodec.Zstandard => level switch
        {
            <= 2 => 64 * MiB,
            <= 9 => 80 * MiB,
            _ => 128 * MiB,
        },
        // T-F624: the chunk and its bound in Pakko, and the helper run's job, which compresses it.
        IO.ChunkCodec.Bzip2 => IO.ChunkedCompressionStream.ChunkBytes(codec)
            + IO.ChunkedCompressionStream.OutputBound(codec, IO.ChunkedCompressionStream.ChunkBytes(codec)) + Bzip2HelperRunBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
    };

    /// <summary>T-F624: the job limit of one helper run that compresses a bzip2 chunk. libbzip2 takes
    /// 400 KB and 8 times its block, 7.6 MB at 9, by its manual; a run of 16 MiB at 9 passed a 10 MiB
    /// limit and failed 8 (at 1, 4 passed), so 24 MiB keeps more than twice that.</summary>
    internal const long Bzip2HelperRunBytes = 24 * MiB;

    /// <summary>T-F623: what one ZIP worker costs: a 4 MiB chunk, its deflated bound and a deflater, or a
    /// file of at most 1 MiB compressed in memory, with room to spare.</summary>
    internal const long ZipWorkerBytes = 16 * MiB;

    /// <summary>T-F623: how many ZIP workers compress at once, in Pakko's process.</summary>
    internal static int ForZip(Limit limit) => Fit(MemoryBudget.PakkoShare, ZipWorkerBytes, limit);

    /// <summary>
    /// T-F623: the one equation. The most workers whose base, cost each and <see cref="Margin"/> fit
    /// <paramref name="limit"/>'s budget, at most the cores and -mmt, never fewer than one.
    /// </summary>
    private static int Fit(long baseBytes, long perWorker, Limit limit)
    {
        long fits = (limit.MemoryBudgetBytes - Margin - baseBytes) / perWorker;
        long count = Math.Min(Math.Max(1, limit.ProcessorCount), Math.Max(1, fits));
        if (limit.MaxThreads > 0)
            count = Math.Min(count, limit.MaxThreads);
        return (int)count;
    }

    /// <summary>libarchive's option naming <paramref name="threads"/> for <paramref name="module"/>.</summary>
    internal static string Option(string module, int threads) => $"{module}:threads={threads}";

    /// <summary>T-F618: the peak commit the helper is estimated at on <paramref name="threads"/> threads.</summary>
    internal static long Estimate(string codec, int level, int threads) =>
        Cost(codec, level) is { } cost ? cost.Base + cost.PerThread * threads : 0;

    // T-F618: the helper's peak commit on 1 to 12 threads, fitted as a base and a cost per thread and
    // rounded up (docs/DECISIONS.md, "T-F618"); a level between two measured ones costs what the higher
    // one does, so xz 2-5 cost what 6 does. xz 6 and 9 were measured on 1.3 GB: liblzma's threaded
    // encoder holds each thread's block and output buffers beside its coder, so a small sample reads
    // low. One thread of xz 9 is the plain encoder (676 MiB), under this estimate. Null: no threads.
    private static (long Base, long PerThread)? Cost(string codec, int level) => codec switch
    {
        "xz" => level switch
        {
            <= 1 => (16 * MiB, 24 * MiB),
            <= 6 => (112 * MiB, 160 * MiB),
            _ => (448 * MiB, 1088 * MiB),
        },
        "zstd" => level switch
        {
            1 => (16 * MiB, 8 * MiB),
            <= 3 => (40 * MiB, 24 * MiB),
            <= 9 => (64 * MiB, 48 * MiB),
            <= 15 => (64 * MiB, 104 * MiB),
            <= 17 => (128 * MiB, 128 * MiB),
            _ => (128 * MiB, 160 * MiB),
        },
        _ => null,
    };
}
