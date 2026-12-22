using System.Text;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F576: the gate's proof that the archive helper's writer keeps a name: one tar with a name outside
/// every ANSI code page, written by the helper in its sandbox and listed back by Pakko's own helper
/// reader. The export table and a set_format call say only that a writer exists.
/// </summary>
internal static class HelperWriterProbe
{
    private static readonly byte[] Content = "pakko\n"u8.ToArray();

    /// <summary>A Latin, a Greek and a Georgian letter, a combining mark and a character beyond the BMP.</summary>
    internal static string ProbeName { get; } =
        string.Concat((char)0x00DC, (char)0x0397, (char)0x10E6, "e", (char)0x0301, char.ConvertFromUtf32(0x1F600), ".txt");

    /// <summary>True when the name and the size came back as written (<see cref="NameCameBack"/>).</summary>
    public static async Task<bool> RoundTripAsync(HelperSetup helper, CancellationToken cancellationToken)
    {
        ArchiveintGate.SweepStaleProbes(Path.GetTempPath());
        string archive = ArchiveintGate.NewProbePath(Path.GetTempPath());
        try
        {
            if (await HelperWriter.CreateAsync(helper.HelperPath, ["--format", HelperWriter.TarWriterName], (archive, null),
                MemoryBudget.Writer(MemoryBudget.DefaultCreation), FeedAsync, cancellationToken)
                    .ConfigureAwait(false) is not null)
                return false;

            using ISandboxedArchiveReader reader = await HelperReader.OpenAsync(archive, needsOutputDir: false, null, helper, cancellationToken)
                .ConfigureAwait(false);
            var entries = new List<ArchiveEntryInfo>();
            ArchiveListSummary listed = await reader.ListAsync(entries.Add, cancellationToken).ConfigureAwait(false);
            return reader is HelperReader
                && listed.Success
                && entries is [{ } entry]
                && NameCameBack(entry.Path)
                && entry.Size == Content.Length;
        }
        finally
        {
            try
            {
                File.Delete(archive);
            }
            catch (IOException)
            {
                /* best-effort: a small file in the temp folder, swept by the next probe */
            }
        }
    }

    /// <summary>
    /// The listed name is the probe's, as written or composed: libarchive composes a name it reads from
    /// UTF-8 into NFC (T-F466, measured on 3.5.2 and 3.8.9), and a build that does not still kept it.
    /// </summary>
    internal static bool NameCameBack(string listed) =>
        listed == ProbeName || listed == ProbeName.Normalize(NormalizationForm.FormC);

    private static async Task FeedAsync(Stream pipe, CancellationToken cancellationToken)
    {
        await pipe.WriteAsync(HelperWriter.Header(ProbeName, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), Content.Length), cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(Content, cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(HelperWriter.End, cancellationToken).ConfigureAwait(false);
    }
}
