using System.Globalization;

namespace Archiver.OperationUi.Core;

/// <summary>
/// Archiver.OperationUi.exe's command line, the only two forms Shell ever writes: <c>--in &lt;handle&gt; --out
/// &lt;handle&gt;</c>, one operation's own window over two anonymous pipes (T-F268), or <c>--serve --culture
/// &lt;name&gt;</c>, the shared window (T-F642), whose pipe name the process works out itself from the culture and its
/// own token.
/// </summary>
public abstract record WindowArguments
{
    public sealed record OwnWindow(string InHandle, string OutHandle) : WindowArguments;

    public sealed record SharedWindow(string Culture) : WindowArguments;

    /// <summary>Null for anything else.</summary>
    public static WindowArguments? Parse(string[] args)
    {
        if (args is ["--in", var inHandle, "--out", var outHandle]
            && long.TryParse(inHandle, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && long.TryParse(outHandle, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return new OwnWindow(inHandle, outHandle);

        if (args is ["--serve", "--culture", var culture] && IsKnownCulture(culture))
            return new SharedWindow(culture);

        return null;
    }

    private static bool IsKnownCulture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name, predefinedOnly: true).Name == name;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }
}
