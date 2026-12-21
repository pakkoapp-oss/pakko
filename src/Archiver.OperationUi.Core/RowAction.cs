using System.Text;
using Archiver.OperationUi.Protocol;

namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642: what a person did in one operation's view. The view only reports it; its host carries it out on the own
/// window's model (<see cref="ApplyTo"/>) or on one row of the shared window (<see cref="OperationListModel.Act"/>).
/// </summary>
public abstract record RowAction
{
    public sealed record TogglePause : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.TogglePause();
    }

    /// <summary>The row's Cancel or Close button.</summary>
    public sealed record Close : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.UserClosed();
    }

    public sealed record Conflict(ConflictChoice Choice, bool ApplyToAll) : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.AnswerConflict(Choice, ApplyToAll);
    }

    public sealed record Password(string Value, bool ApplyToRemaining) : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.SubmitPassword(Value, ApplyToRemaining);

        // A record's generated ToString prints every member; a password must never reach a log that way.
        protected override bool PrintMembers(StringBuilder builder)
        {
            builder.Append($"Value = ***, ApplyToRemaining = {ApplyToRemaining}");
            return true;
        }
    }

    public sealed record DeclinePassword : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.DeclinePassword();
    }

    public sealed record Confirm(bool Yes) : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.AnswerConfirm(Yes);
    }

    public sealed record Escape(bool ApplyToAllChecked) : RowAction
    {
        public override WindowUpdate ApplyTo(OperationWindowModel model) => model.Escape(ApplyToAllChecked);
    }

    /// <summary>The own window (T-F268): one model, Esc without a prompt cancels as it always did.</summary>
    public abstract WindowUpdate ApplyTo(OperationWindowModel model);
}
