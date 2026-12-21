using System.Text;
using System.Text.Json.Serialization;

namespace Archiver.OperationUi.Protocol;

/// <summary>
/// One message between Archiver.Shell and the operation window helper (T-F268 step 3). The helper
/// never touches files: Shell does the work and sends every text the window shows, already localized.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Begin), "begin")]
[JsonDerivedType(typeof(Item), "item")]
[JsonDerivedType(typeof(Progress), "progress")]
[JsonDerivedType(typeof(AskConflict), "askConflict")]
[JsonDerivedType(typeof(AskPassword), "askPassword")]
[JsonDerivedType(typeof(AskConfirm), "askConfirm")]
[JsonDerivedType(typeof(Complete), "complete")]
[JsonDerivedType(typeof(HelperReady), "ready")]
[JsonDerivedType(typeof(CancelRequested), "cancel")]
[JsonDerivedType(typeof(ConflictAnswer), "conflictAnswer")]
[JsonDerivedType(typeof(PasswordAnswer), "passwordAnswer")]
[JsonDerivedType(typeof(ConfirmAnswer), "confirmAnswer")]
[JsonDerivedType(typeof(WindowClosed), "closed")]
[JsonDerivedType(typeof(PauseState), "pauseState")]
[JsonDerivedType(typeof(PauseRequested), "pause")]
[JsonDerivedType(typeof(Refused), "refused")]
public abstract record ProtocolMessage;

/// <summary>How the progress line is read: bytes and speed, or a percentage only (the scan).</summary>
public enum ProgressKind
{
    Bytes,
    Percent,
}

/// <summary>Picks the result's icon.</summary>
public enum ResultSeverity
{
    Information,
    Warning,
    Error,
}

/// <summary>T-F642: why the shared window turned a connection away.</summary>
public enum RefusalReason
{
    /// <summary>It already shows <see cref="SharedWindowName.MostRows"/> operations.</summary>
    Full,

    /// <summary>It is closing; a new window has to be started.</summary>
    Closing,
}

/// <summary>The user's answer to a file conflict.</summary>
public enum ConflictChoice
{
    Skip,
    Overwrite,
    Rename,
}

// --- Shell -> helper ---

/// <summary>First message. <paramref name="Strings"/> holds every label the window draws.</summary>
public sealed record Hello(int ProtocolVersion, string Culture, bool RightToLeft, IReadOnlyDictionary<string, string> Strings) : ProtocolMessage;

/// <summary>
/// Starts the one window of an Explorer command. <paramref name="ElapsedMs"/>: how long the
/// operation had already run when the helper was started (T-F356).
/// </summary>
public sealed record Begin(string Title, ProgressKind Kind, int ElapsedMs = 0) : ProtocolMessage;

/// <summary>The archive now being processed, <paramref name="Index"/> of <paramref name="Count"/> (1-based).</summary>
public sealed record Item(string Name, int Index, int Count) : ProtocolMessage;

/// <summary><paramref name="Status"/> is formatted by Shell (bytes, speed, time left).</summary>
public sealed record Progress(int Percent, string? CurrentFile, string? Status) : ProtocolMessage;

/// <summary>
/// A file conflict. The details lines ("1.2 MB · modified 12.09.2026 14:03") are formatted by Shell
/// and null when unknown; <paramref name="IncomingIsNewer"/> adds the "newer" mark.
/// </summary>
public sealed record AskConflict(
    int RequestId,
    string ExistingPath,
    string? ExistingDetails,
    string? IncomingDetails,
    bool IncomingIsNewer) : ProtocolMessage;

public sealed record AskPassword(
    int RequestId,
    string ArchiveName,
    int AttemptNumber,
    bool PreviousAttemptWasWrong,
    bool CanApplyToRemaining) : ProtocolMessage;

/// <summary>
/// A yes/no question (T-F217: extract an archive whose compression ratio looks like a bomb).
/// Every text is Shell's, already localized; declining is the default (Enter, Esc, close).
/// </summary>
public sealed record AskConfirm(
    int RequestId,
    string Title,
    string Message,
    string ConfirmLabel,
    string DeclineLabel) : ProtocolMessage;

/// <summary>
/// A result to show, or null to close the window without one (a clean Extract/Archive).
/// Preformatted text (hash values) is shown in a monospace font, unwrapped, scrolling sideways.
/// </summary>
public sealed record ResultText(ResultSeverity Severity, string Title, string Text, bool Preformatted = false);

public sealed record Complete(ResultText? Result) : ProtocolMessage;

/// <summary>
/// T-F578: whether the Pause button shows and what it reads. Shell owns the state and sends it after
/// every change and after every <see cref="PauseRequested"/>; a paused run sends no progress, so the
/// window learns the state only from this.
/// </summary>
public sealed record PauseState(bool Available, bool Paused) : ProtocolMessage;

// --- helper -> Shell ---

/// <summary>The window exists (hidden until it has something to show).</summary>
public sealed record HelperReady(int ProtocolVersion) : ProtocolMessage;

/// <summary>Cancel or the window's close button while the operation runs.</summary>
public sealed record CancelRequested : ProtocolMessage;

/// <summary>
/// T-F578: Pause or Resume pressed. <paramref name="Pause"/> is the state asked for, not a flip, so a
/// second click before Shell's answer does not undo the first. Shell answers with <see cref="PauseState"/>.
/// </summary>
public sealed record PauseRequested(bool Pause) : ProtocolMessage;

public sealed record ConflictAnswer(int RequestId, ConflictChoice Choice, bool ApplyToAll) : ProtocolMessage;

public sealed record ConfirmAnswer(int RequestId, bool Confirmed) : ProtocolMessage;

/// <summary>A null <paramref name="Password"/> means the user declined.</summary>
public sealed record PasswordAnswer(int RequestId, string? Password, bool ApplyToRemaining) : ProtocolMessage
{
    // A record's generated ToString prints every member; a password must never reach a log that way.
    protected override bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"RequestId = {RequestId}, Password = {(Password is null ? "null" : "***")}, ApplyToRemaining = {ApplyToRemaining}");
        return true;
    }
}

/// <summary>
/// T-F642: the shared window will not show this operation, sent instead of <see cref="HelperReady"/>. The connection ends
/// after it; Shell goes on in a window of its own (or starts a new shared one when it was closing).
/// </summary>
public sealed record Refused(RefusalReason Reason) : ProtocolMessage;

/// <summary>The window closed. Sent before the helper exits; EOF without it means a crash.</summary>
public sealed record WindowClosed : ProtocolMessage;
