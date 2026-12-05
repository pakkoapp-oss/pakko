namespace Archiver.Core.Models;

/// <summary>
/// Progress snapshot reported during archive/extract operations.
/// </summary>
public sealed class ProgressReport
{
    /// <summary>0–100. Byte-accurate percentage.</summary>
    public int Percent { get; init; }

    /// <summary>Total bytes transferred so far across all files.</summary>
    public long BytesTransferred { get; init; }

    /// <summary>Total bytes expected for the entire operation.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Name of the file currently being read/written, if known.</summary>
    public string? CurrentFile { get; init; }

    /// <summary>What the operation is doing; <see cref="ProgressPhase.Transferring"/> unless stated.</summary>
    public ProgressPhase Phase { get; init; }

    /// <summary>
    /// T-F578: the run's <see cref="PauseGate"/> stops the work this report describes; false where
    /// the bytes move in a process Pakko does not pause (tar.exe, the archive helper) or the work
    /// does not await the gate.
    /// </summary>
    public bool CanPause { get; init; }

    /// <summary>
    /// <see cref="Percent"/> with the fraction the bytes give, for a time-left estimate: on a 409 GB
    /// source one percent is 4 GB. A bar that is not the bytes' share (a later phase, a ceiling)
    /// gives <see cref="Percent"/>.
    /// </summary>
    public double ExactPercent
    {
        get
        {
            if (TotalBytes <= 0)
                return Percent;
            double exact = BytesTransferred * 100.0 / TotalBytes;
            return exact >= Percent && exact < Percent + 1 ? exact : Percent;
        }
    }
}
