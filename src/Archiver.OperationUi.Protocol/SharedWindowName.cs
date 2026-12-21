using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Archiver.OperationUi.Protocol;

/// <summary>
/// T-F642: the names of the one operation window's pipe and of the mutex that lets one Shell start it. A window is
/// shared only by Shells of the same protocol, language, integrity level, session and user, so an old window during an
/// update, a window in another language and an elevated Explorer's operations never meet.
/// </summary>
public static class SharedWindowName
{
    /// <summary>The most operations one window shows; the next is <see cref="RefusalReason.Full"/>.</summary>
    public const int MostRows = 64;

    private const string Prefix = "Pakko.OperationWindow";

    public static string Pipe(string culture, int integrityLevel, int sessionId, string userSid)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        ArgumentOutOfRangeException.ThrowIfNegative(sessionId);
        if (culture.AsSpan().ContainsAny('\\', '/', '.'))
            throw new ArgumentException("A culture name has no separators.", nameof(culture));

        // The SID only as a hash: the name is visible to every process of the session.
        string user = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userSid)), 0, 8);
        string language = culture.Length == 0 ? "inv" : culture;
        return string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}.{FrameCodec.ProtocolVersion}.{language}.{integrityLevel:X}.{sessionId}.{user}");
    }

    public static string StartMutex(string culture, int integrityLevel, int sessionId, string userSid) =>
        @"Local\" + Pipe(culture, integrityLevel, sessionId, userSid) + ".Start";
}
