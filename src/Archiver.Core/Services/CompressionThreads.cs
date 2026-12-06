namespace Archiver.Core.Services;

/// <summary>
/// T-F565: how many threads libarchive compresses xz and zstd with, and the option that says so. The
/// least of the cores, <see cref="Models.ArchiveOptions.MaxThreads"/> where given, and the memory
/// budget divided by what one thread costs at the level (measured, docs/DECISIONS.md "v1.12.0 batch 3,
/// step 0"); never fewer than one. Codecs without threads (gzip, bzip2, lzma) always get one.
/// </summary>
internal static class CompressionThreads
{
    private const long MiB = 1024L * 1024;

    /// <summary>What bounds the count on a machine.</summary>
    internal readonly record struct Limit(int MaxThreads, int ProcessorCount, long MemoryBudgetBytes)
    {
        /// <summary>Exactly one thread: the arguments tar.exe was given before T-F565.</summary>
        internal static Limit OneThread { get; } = new(1, 1, 0);

        /// <summary>
        /// T-F576: the archive helper compresses in a Job Object whose memory limit is
        /// <paramref name="jobLimitBytes"/>; its threads get three quarters of it, the rest is the
        /// process's own (xz 9 on four threads of 1 GiB failed a 4 GiB job at once, measured).
        /// </summary>
        internal static Limit InSandbox(int maxThreads, int processorCount, long jobLimitBytes) =>
            new(maxThreads, processorCount, jobLimitBytes / 4 * 3);

        /// <summary>This machine, with <paramref name="maxThreads"/> from -mmt (0 or less: no cap).</summary>
        internal static Limit ForThisMachine(int maxThreads) =>
            new(maxThreads, Environment.ProcessorCount, BudgetFor(Environment.Is64BitProcess, MemoryBudget.ThisMachine));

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
        long cost = CostPerThread(codec, level);
        if (cost == 0)
            return 1;

        long count = Math.Min(Math.Max(1, limit.ProcessorCount), Math.Max(1, limit.MemoryBudgetBytes / cost));
        if (limit.MaxThreads > 0)
            count = Math.Min(count, limit.MaxThreads);
        return (int)count;
    }

    /// <summary>
    /// T-F579: how many chunks <see cref="IO.ChunkedCompressionStream"/> compresses at once: the same
    /// bound, over what one .NET worker costs (its chunk, its output and its coder, measured at the
    /// levels Pakko asks, docs/DECISIONS.md "T-F579 - the plan").
    /// </summary>
    internal static int ForChunks(IO.ChunkCodec codec, int level, Limit limit)
    {
        long cost = codec switch
        {
            IO.ChunkCodec.Gzip => 16 * MiB,
            IO.ChunkCodec.Zstandard => level switch
            {
                <= 2 => 64 * MiB,
                <= 9 => 80 * MiB,
                _ => 160 * MiB,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, null),
        };
        long count = Math.Min(Math.Max(1, limit.ProcessorCount), Math.Max(1, limit.MemoryBudgetBytes / cost));
        if (limit.MaxThreads > 0)
            count = Math.Min(count, limit.MaxThreads);
        return (int)count;
    }

    /// <summary>libarchive's option naming <paramref name="threads"/> for <paramref name="module"/>.</summary>
    internal static string Option(string module, int threads) => $"{module}:threads={threads}";

    // At two and four threads, the larger of the peak working set and the peak commit divided by the
    // count, rounded up, so the whole stays within the budget; a level between two
    // measured ones costs what the higher one does. zstd's level 0 (NoCompression) is libzstd's
    // default, 3, so it costs what 9 does. 0: the codec has no threads.
    private static long CostPerThread(string codec, int level) => codec switch
    {
        "xz" => level switch
        {
            <= 0 => 16 * MiB,
            1 => 32 * MiB,
            <= 4 => 96 * MiB,
            _ => 1024 * MiB,
        },
        "zstd" => level switch
        {
            1 => 16 * MiB,
            <= 9 => 96 * MiB,
            _ => 256 * MiB,
        },
        _ => 0,
    };
}
