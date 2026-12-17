namespace Archiver.Core.Services;

/// <summary>
/// T-F420: how an archive entry's name lands on disk - the one place both engines, and the App's
/// browser, ask. Each part on its own, as 7-Zip's <c>Correct_FsPath</c> (ExtractingFilePath.cpp)
/// and libarchive's <c>cleanup_pathname</c> both do it: a character Windows refuses in a name
/// (<c>* ? " &lt; &gt; |</c>, from <see cref="Path.GetInvalidFileNameChars"/>) becomes '_'; empty and
/// "." parts are dropped. Then the trailing dots and spaces: Windows drops them from every part
/// Pakko writes; tar.exe creates a folder through <c>GetFullPathNameW</c>, which drops them, but
/// opens a file through the <c>\\?\</c> prefix, which keeps them (measured on build 26300). A part
/// left empty becomes '_' (7-Zip's <c>k_EmptyReplaceName</c>). ':' and control characters never
/// get here: the entry is refused first (T-F38/T-F39). Names use '/' between parts.
/// </summary>
public static class EntryDiskName
{
    private static readonly char[] Separators = ['/', '\\'];

    // What Path.GetInvalidFileNameChars() holds but a name check refuses (':', control
    // characters) or a path splits on ('/', '\').
    private static readonly HashSet<char> Replaced =
        [.. Path.GetInvalidFileNameChars().Where(c => c >= 0x20 && c != ':' && c != '/' && c != '\\')];

    /// <summary>The name as Pakko writes it.</summary>
    public static string AsPakkoWrites(string name) => Written(name, trimFileName: true);

    /// <summary>The name as tar.exe writes it inside the quarantine: the file name keeps its
    /// trailing dots and spaces, a folder keeps its trailing spaces.</summary>
    public static string AsTarExeWrites(string name) => Written(name, trimFileName: false);

    /// <summary>T-F511: one name Pakko writes on its own (a folder named after an archive, a bare
    /// gzip's output): never a path, so a separator, ':' or a control character is a character like
    /// any refused one, and "." or ".." is no step - each becomes '_', as an empty name does. T-F512:
    /// a device name gets '_' in front ("nul.zip" extracts into "_nul"), as 7-Zip's
    /// <c>Get_Correct_FsFile_Name</c> does (ExtractingFilePath.cpp, <c>CorrectUnsupportedName</c>).</summary>
    public static string SingleName(string name)
    {
        string part = string.Concat(name.Select(c => Replaced.Contains(c) || c is '/' or '\\' or ':' || c < 0x20 ? '_' : c)).TrimEnd(' ', '.');
        if (part.Length == 0)
            return "_";
        return ArchiveEntrySecurity.HasReservedName(part) ? "_" + part : part;
    }

    /// <summary>The ending <see cref="Damaged"/> adds.</summary>
    public const string DamagedSuffix = ".damaged";

    /// <summary>NTFS's limit for one name, in UTF-16 units.</summary>
    internal const int MaxNameLength = 255;

    /// <summary>T-F496: the name a damaged entry's kept bytes get, from the name its file would have
    /// had (one part, as Pakko writes it): <see cref="DamagedSuffix"/> after the whole name
    /// ("a.txt" as "a.txt.damaged"), so no program opens it by the extension it had and an ".exe"
    /// does not run. A name that would pass NTFS's 255 units loses the end of its own part first.</summary>
    public static string Damaged(string fileName) =>
        Prefix(fileName, MaxNameLength - DamagedSuffix.Length) + DamagedSuffix;

    /// <summary>At most <paramref name="length"/> units of <paramref name="text"/> from its start,
    /// never ending in half of a surrogate pair.</summary>
    internal static string Prefix(string text, int length)
    {
        int keep = Math.Clamp(length, 0, text.Length);
        if (keep < text.Length && keep > 0 && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return text[..keep];
    }

    /// <summary>T-F573: <see cref="Prefix"/> for the end of a name: without the trailing dots and
    /// spaces Windows would drop.</summary>
    internal static string EndingPrefix(string text, int length) => Prefix(text, length).TrimEnd('.', ' ');

    /// <summary>Whether Pakko writes <paramref name="name"/> under another name than its own parts
    /// ("a?b.txt" as "a_b.txt", "d./x.txt" as "d\x.txt"); a doubled separator or a "./" step is
    /// the same name.</summary>
    public static bool Renames(string name) => !string.Equals(AsPakkoWrites(name), string.Join('/', Steps(name)), StringComparison.Ordinal);

    /// <summary>Whether Windows drops a trailing dot or space from a part of <paramref name="name"/>:
    /// the file it lands on is then not the one it names (7-Zip writes "a.txt." as "a.txt_"), so it
    /// never replaces a file already there. A refused character turned into '_' is not this: 7-Zip
    /// writes that name too.</summary>
    public static bool Trims(string name) =>
        Steps(name).Any(part => part != ".." && part.TrimEnd(' ', '.').Length != part.Length);

    /// <summary>The first name with a part shaped as a Windows 8.3 alias ("LONGFI~1.TXT",
    /// "LO1A2B~1.TXT") beside another part of the same folder that starts as it does, or null.
    /// tar.exe would write that entry through the other's short name, over it.</summary>
    public static string? ShortNameAliasOfAnother(IReadOnlyList<string> names)
    {
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            string[] parts = AsTarExeWrites(StripLeadingDotSlash(name)).Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string folder = string.Join('/', parts[..i]);
                if (!children.TryGetValue(folder, out List<string>? list))
                    children[folder] = list = [];
                list.Add(parts[i]);
            }
        }
        return names.FirstOrDefault(name =>
        {
            string[] parts = AsTarExeWrites(StripLeadingDotSlash(name)).Split('/');
            return Enumerable.Range(0, parts.Length).Any(i => IsAliasOfSibling(parts[i], children[string.Join('/', parts[..i])]));
        });
    }

    // An alias-shaped part beside another part of its folder that starts as it does.
    private static bool IsAliasOfSibling(string part, List<string> siblings)
    {
        if (!IsAliasShaped(part))
            return false;
        string start = part[..Math.Min(2, part.IndexOf('~'))];
        return siblings.Exists(other =>
            !string.Equals(other, part, StringComparison.OrdinalIgnoreCase) && other.StartsWith(start, StringComparison.OrdinalIgnoreCase));
    }

    // An 8.3 name with "~" and digits ending its base: "LONGFI~1.TXT", "LO1A2B~12".
    private static bool IsAliasShaped(string part)
    {
        int dot = part.LastIndexOf('.');
        string stem = dot < 0 ? part : part[..dot];
        int tilde = stem.IndexOf('~');
        return stem.Length <= 8 && (dot < 0 || part.Length - dot - 1 <= 3)
            && tilde > 0 && tilde < stem.Length - 1 && stem[(tilde + 1)..].All(char.IsAsciiDigit);
    }

    /// <summary>T-F30's "the same name": equal but for case, a "./" step or a doubled separator - a
    /// later copy may replace an earlier one under Overwrite, as in 7-Zip. Two different names that
    /// only land on one path are twins, and are kept apart.</summary>
    public static bool SameName(string first, string second) =>
        string.Equals(string.Join('/', Steps(first)), string.Join('/', Steps(second)), StringComparison.OrdinalIgnoreCase);

    /// <summary>The names, as Pakko writes them, that two different entries share only because
    /// Pakko writes one of them under another name ("a.txt." and "a.txt", "a?b" and "a_b").</summary>
    public static IReadOnlyList<string> TrimmedTwins(IEnumerable<string> names) =>
        [.. names.GroupBy(AsPakkoWrites, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(Renames) && g.Select(n => string.Join('/', Steps(n))).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            .Select(g => g.Key)];

    /// <summary>T-F620: whether a name libarchive read may stand for a decomposed one ("\u00e9" for "e"
    /// + U+0301): it composes every name it reads from UTF-8 or UTF-16 to NFC (T-F466), so two entries
    /// that differ only in their Unicode form meet on one path. A singleton composing to a letter with
    /// no decomposition of its own (U+2126 to U+03A9) is not seen. The name must hold no lone surrogate
    /// (the reader's scan refuses one first), or <see cref="string.IsNormalized(System.Text.NormalizationForm)"/> throws.</summary>
    public static bool MayStandForADecomposedName(string name) => !name.IsNormalized(System.Text.NormalizationForm.FormD);

    /// <summary>T-F622: the one form two names are compared in (NFC), wherever a name typed or read in
    /// one Unicode form must meet the same name in the other ("e" + U+0301 and U+00E9). A name holding
    /// half a surrogate pair stays as it is: no form is defined for it, and Normalize would throw.</summary>
    public static string Composed(string name) =>
        InputPaths.HoldsHalfCharacter(name) ? name : name.Normalize(System.Text.NormalizationForm.FormC);

    /// <summary>T-F620: the names, as Pakko writes them, that two entries of one archive share after
    /// libarchive composed them: a repeated name that <see cref="MayStandForADecomposedName"/>. Its
    /// entries are kept apart, as <see cref="TrimmedTwins"/>'; a composed name that appears once
    /// follows the conflict rule as any other.</summary>
    public static IReadOnlyList<string> ComposedTwins(IEnumerable<string> names) =>
        [.. names.Select(Composed).Where(MayStandForADecomposedName).GroupBy(AsPakkoWrites, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Skip(1).Any())
            .Select(g => g.Key)];

    /// <summary>The name without its leading "./" steps, as tar writes them.</summary>
    public static string StripLeadingDotSlash(string name)
    {
        while (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        return name;
    }

    private static IEnumerable<string> Steps(string name) =>
        name.Split(Separators).Where(part => part.Length > 0 && part != ".");

    // A folder entry ("d./") ends with a separator: every part of it is a folder.
    private static string Written(string name, bool trimFileName)
    {
        string[] parts = [.. Steps(name)];
        bool folder = name.Length > 0 && Array.IndexOf(Separators, name[^1]) >= 0;
        for (int i = 0; i < parts.Length; i++)
        {
            // ".." is a step, not a name: the engines refuse it before (T-F49, T-F228); here it
            // stays one, so a containment check after this still sees it.
            if (parts[i] == "..")
                continue;
            string part = string.Concat(parts[i].Select(c => Replaced.Contains(c) ? '_' : c));
            if (trimFileName)
                part = part.TrimEnd(' ', '.');
            // T-F454: tar.exe drops a folder's trailing dots in a path it writes, not its spaces
            // (measured on 3.8.9 and 3.5.2, docs/DECISIONS.md "T-F460 and T-F454").
            else if (folder || i < parts.Length - 1)
                part = part.TrimEnd('.');
            parts[i] = part.Length == 0 ? "_" : part;
        }
        return string.Join('/', parts);
    }
}
