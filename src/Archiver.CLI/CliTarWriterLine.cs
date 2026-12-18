namespace Archiver.CLI;

/// <summary>What <c>pakko i</c> says creates tar-family archives (T-F576, T-F625, T-F624).</summary>
internal static class CliTarWriterLine
{
    /// <summary>The writer: the helper wherever its round trip passed, else tar.exe; .NET writes tar, tar.gz
    /// and tar.zst ahead of both, and a tar.bz2 around the helper's bzip2 where the helper writes bzip2.</summary>
    internal static string Describe(bool helper, bool helperWritesBzip2)
    {
        if (!helper)
            return "tar.exe (tar, tar.gz and tar.zst: .NET)";
        return helperWritesBzip2
            ? "archive helper (tar, tar.gz and tar.zst: .NET; tar.bz2: .NET, its bzip2 in helper chunks)"
            : "archive helper (tar, tar.gz and tar.zst: .NET)";
    }
}
