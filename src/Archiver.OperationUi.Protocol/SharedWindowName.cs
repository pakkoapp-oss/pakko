using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Archiver.OperationUi.Protocol;

/// <summary>
/// T-F642: the names of the one operation window's pipe and of the mutex that lets one Shell start it. A window is
/// shared only by Shells of the same protocol, language, integrity level, session and user, so an old window during an
/// update, a window in another language and an elevated Explorer's operations never meet.
/// </summary>
public static partial class SharedWindowName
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

    /// <summary>The pipe this process shares a window on: its own integrity level, session and user.</summary>
    [SupportedOSPlatform("windows")]
    public static string ForThisProcess(string culture)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("This process's token names no user.");
        using var self = Process.GetCurrentProcess();
        return Pipe(culture, ThisProcessIntegrityLevel(), self.SessionId, sid);
    }

    /// <summary>The start mutex that goes with <see cref="ForThisProcess"/>.</summary>
    [SupportedOSPlatform("windows")]
    public static string StartMutexForThisProcess(string culture) => @"Local\" + ForThisProcess(culture) + ".Start";

    /// <summary>The mandatory label's level of this process's token (0x2000 medium, 0x3000 high).</summary>
    public static int ThisProcessIntegrityLevel()
    {
        // GetCurrentProcessToken(): a pseudo-handle, nothing to close.
        nint token = -4;
        // Not a managed array: the label points at its SID inside this same buffer, which must not move.
        nint buffer = Marshal.AllocHGlobal(TokenLabelBytes);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, TokenLabelBytes, out _))
                throw new InvalidOperationException($"The token's integrity level could not be read (error {Marshal.GetLastPInvokeError()}).");
            nint sid = Marshal.ReadIntPtr(buffer);
            byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int TokenIntegrityLevel = 25;

    // TOKEN_MANDATORY_LABEL with its SID inline; a label SID is 12 bytes, this leaves room.
    private const int TokenLabelBytes = 64;

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int informationClass, nint information, int length, out int returnLength);

    [LibraryImport("advapi32.dll")]
    private static partial nint GetSidSubAuthorityCount(nint sid);

    [LibraryImport("advapi32.dll")]
    private static partial nint GetSidSubAuthority(nint sid, uint index);
}
