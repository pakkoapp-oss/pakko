namespace Archiver.Core.Services;

/// <summary>
/// The memory one operation may take: the sandbox's job limit for reading (<see cref="ThisMachine"/>),
/// and for a creation (T-F618) <see cref="Creation"/>, Pakko's process and its writer together. Each
/// operation has its own.
/// </summary>
public static class MemoryBudget
{
    private const long GiB = 1024L * 1024 * 1024;

    // Before ThisMachine: static initializers run in the order they are written.
    private static long PhysicalMemory { get; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>This machine's budget.</summary>
    internal static long ThisMachine { get; } = For(PhysicalMemory);

    /// <summary>Half of <paramref name="physicalMemoryBytes"/>, never below 1 GiB nor above 4 GiB.</summary>
    internal static long For(long physicalMemoryBytes) => Math.Clamp(physicalMemoryBytes / 2, GiB, 4 * GiB);

    /// <summary>T-F618, the user's choice (2026-12-17): what one creation takes unless the user lifts it.</summary>
    public const long DefaultCreation = GiB;

    /// <summary>The least a creation may be held to: the writer's job keeps 256 MiB beside Pakko's share.</summary>
    internal const long MinimumCreation = 512L * 1024 * 1024;

    /// <summary>What Pakko's own process keeps of a creation's budget while a writer beside it runs.</summary>
    internal const long PakkoShare = 256L * 1024 * 1024;

    /// <summary>A creation's budget: <see cref="Models.ArchiveOptions.MemoryLimitBytes"/>, or the default.</summary>
    internal static long Creation(Models.ArchiveOptions options) => CreationFor(options.MemoryLimitBytes, ThisMachine);

    /// <summary>
    /// <see cref="DefaultCreation"/> when <paramref name="requestedBytes"/> is 0 or less, else what was
    /// asked, never below <see cref="MinimumCreation"/> nor above <paramref name="machineBytes"/>.
    /// </summary>
    internal static long CreationFor(long requestedBytes, long machineBytes) => requestedBytes <= 0
        ? Math.Min(DefaultCreation, machineBytes)
        : Math.Clamp(requestedBytes, MinimumCreation, Math.Max(MinimumCreation, machineBytes));

    /// <summary>A writer's share of <paramref name="creationBytes"/>: the helper's job limit, and the
    /// threads tar.exe or the helper compress on.</summary>
    internal static long Writer(long creationBytes) => creationBytes - PakkoShare;

    /// <summary>
    /// T-F618: what a creation asking <paramref name="requestedBytes"/> is held to on this machine (0 or
    /// less: the default); a frontend warns when it is above <see cref="DefaultCreation"/>.
    /// </summary>
    public static long CreationLimit(long requestedBytes) => CreationFor(requestedBytes, ThisMachine);

    /// <summary>T-F618: <paramref name="percent"/> of this machine's memory, as 7-Zip's -mmemuse=pN reads it.</summary>
    public static long PercentOfMemory(int percent) =>
        (long)Math.Min(long.MaxValue, PhysicalMemory / 100.0 * Math.Max(0, percent));

    /// <summary>The writer's share of <paramref name="options"/>' creation.</summary>
    internal static long Writer(Models.ArchiveOptions options) => Writer(Creation(options));
}
