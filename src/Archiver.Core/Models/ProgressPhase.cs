namespace Archiver.Core.Models;

/// <summary>What an operation is doing when it sends a <see cref="ProgressReport"/> (T-F307).</summary>
public enum ProgressPhase
{
    /// <summary>Reading or writing data; <see cref="ProgressReport.Percent"/> and the byte counts move.</summary>
    Transferring = 0,

    /// <summary>
    /// Checking the archive before anything is written (tar-family pre-scan: whole-archive
    /// listing passes) or, for a Test, before its first byte is read (T-F632: a ZIP's directory).
    /// The percent does not move; a frontend shows a status instead.
    /// </summary>
    CheckingArchive,

    /// <summary>
    /// T-F275: writing PAR2 recovery data for the finished archives. The percent moves; the byte
    /// counts are zero, since they no longer count the sources.
    /// </summary>
    CreatingRecoveryData,

    /// <summary>
    /// T-F275: checking a tested archive against its PAR2 set. The percent moves; the byte counts
    /// are zero, since the archive's bytes were already counted by the test.
    /// </summary>
    VerifyingRecoveryData,

    /// <summary>
    /// T-F275 step 4: rebuilding a damaged archive from its PAR2 set into a new file. The percent
    /// moves; the byte counts are zero.
    /// </summary>
    RepairingArchive,

    /// <summary>
    /// T-F603: testing a written archive before it is put in place. The percent moves; the byte
    /// counts are zero, since they count the sources.
    /// </summary>
    TestingArchive,
}
