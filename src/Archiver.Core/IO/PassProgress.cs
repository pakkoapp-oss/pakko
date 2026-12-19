namespace Archiver.Core.IO;

/// <summary>
/// T-F634: told after each block of a pass that reads a whole file or entry without giving anything
/// out yet: <paramref name="done"/> of <paramref name="total"/> units of its work. May wait (a pause) and
/// may throw (a cancel), which ends the pass.
/// </summary>
internal delegate void PassProgress(long done, long total);
