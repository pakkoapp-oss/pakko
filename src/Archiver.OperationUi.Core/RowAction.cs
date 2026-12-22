using System.Text;
using Archiver.OperationUi.Protocol;

namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642: what a person did in one operation's view. The view only reports it; its host carries it out on the own
/// window's model (<see cref="OperationWindowModel.Act"/>) or on one row of the shared window (<see cref="OperationListModel.Act"/>).
/// </summary>
public abstract record RowAction
{
    public sealed record TogglePause : RowAction;

    /// <summary>The row's Cancel or Close button.</summary>
    public sealed record Close : RowAction;

    public sealed record Conflict(ConflictChoice Choice, bool ApplyToAll) : RowAction;

    public sealed record Password(string Value, bool ApplyToRemaining) : RowAction
    {
        // A record's generated ToString prints every member; a password must never reach a log that way.
        protected override bool PrintMembers(StringBuilder builder)
        {
            builder.Append($"Value = ***, ApplyToRemaining = {ApplyToRemaining}");
            return true;
        }
    }

    public sealed record DeclinePassword : RowAction;

    public sealed record Confirm(bool Yes) : RowAction;

    public sealed record Escape(bool ApplyToAllChecked) : RowAction;
}
