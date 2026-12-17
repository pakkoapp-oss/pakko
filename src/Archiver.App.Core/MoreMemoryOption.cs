using Archiver.Core.Models;

namespace Archiver.App.Core;

/// <summary>
/// T-F618: the "New archive" card's option to let one archive take more memory than Pakko's default
/// (1 GiB, the user's choice of 2026-12-17). Off on every start; ticked, the creation may take this
/// machine's whole budget, which Core still holds it to.
/// </summary>
public static class MoreMemoryOption
{
    /// <summary>What <see cref="ArchiveOptions.MemoryLimitBytes"/> gets: 0 is the default.</summary>
    public static long LimitBytes(bool userChecked) => userChecked ? long.MaxValue : 0;
}
