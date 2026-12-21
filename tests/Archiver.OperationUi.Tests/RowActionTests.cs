using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: what a person does in one operation's view, carried out on the own window's model or on one row of the
// shared window, each the same as the model's own input.
public sealed class RowActionTests
{
    private static Hello Hello() => new(FrameCodec.ProtocolVersion, "uk-UA", RightToLeft: false, new Dictionary<string, string>());

    private static OperationListModel ListWith(params int[] rows)
    {
        var list = new OperationListModel();
        foreach (int row in rows)
        {
            list.Connect(row);
            list.Receive(row, Hello());
            list.Receive(row, new Begin($"op {row}", ProgressKind.Bytes));
            list.ShowDelayElapsed(row);
        }
        return list;
    }

    private static IEnumerable<ProtocolMessage> To(ListUpdate update, int row) =>
        update.Send.Where(o => o.Row == row).Select(o => o.Message);

    // --- Happy path ---

    [Fact]
    public void Close_OnARunningRow_CancelsOnlyThatRow()
    {
        OperationListModel list = ListWith(1, 2);

        ListUpdate update = list.Act(2, new RowAction.Close());

        To(update, 2).Should().Equal(new CancelRequested());
        To(update, 1).Should().BeEmpty();
    }

    [Fact]
    public void TogglePause_GoesToItsOwnRow()
    {
        OperationListModel list = ListWith(1, 2);
        list.Receive(1, new PauseState(Available: true, Paused: false));

        ListUpdate update = list.Act(1, new RowAction.TogglePause());

        To(update, 1).Should().Equal(new PauseRequested(true));
    }

    [Fact]
    public void Conflict_AnswersThePromptOfItsRow()
    {
        OperationListModel list = ListWith(1, 2);
        list.Receive(2, new AskConflict(7, "a.txt", null, null, false));

        ListUpdate update = list.Act(2, new RowAction.Conflict(ConflictChoice.Rename, ApplyToAll: true));

        To(update, 2).Should().Equal(new ConflictAnswer(7, ConflictChoice.Rename, true));
    }

    [Fact]
    public void Password_AndDecline_AnswerThePasswordPrompt()
    {
        OperationListModel list = ListWith(1);
        list.Receive(1, new AskPassword(3, "a.7z", 1, false, CanApplyToRemaining: true));

        ListUpdate update = list.Act(1, new RowAction.Password("секрет", ApplyToRemaining: true));

        To(update, 1).Should().Equal(new PasswordAnswer(3, "секрет", true));

        list.Receive(1, new AskPassword(4, "b.7z", 1, false, CanApplyToRemaining: false));
        To(list.Act(1, new RowAction.DeclinePassword()), 1).Should().Equal(new PasswordAnswer(4, null, false));
    }

    [Fact]
    public void Confirm_AnswersTheQuestion()
    {
        OperationListModel list = ListWith(1);
        list.Receive(1, new AskConfirm(5, "?", "?", "Так", "Ні"));

        To(list.Act(1, new RowAction.Confirm(Yes: true)), 1).Should().Equal(new ConfirmAnswer(5, true));
    }

    [Fact]
    public void OwnWindow_AppliesEachActionToItsModel()
    {
        var model = new OperationWindowModel();
        model.Receive(Hello());
        model.Receive(new Begin("op", ProgressKind.Bytes));
        model.Receive(new AskConfirm(5, "?", "?", "Так", "Ні"));

        new RowAction.Confirm(Yes: false).ApplyTo(model).Send.Should().Equal(new ConfirmAnswer(5, false));
        new RowAction.Close().ApplyTo(model).Send.Should().Equal(new CancelRequested());
    }

    // --- Security & boundary ---

    [Fact]
    public void Password_NeverPrintsTheTypedPassword()
    {
        var action = new RowAction.Password("секрет-123", ApplyToRemaining: false);

        action.ToString().Should().NotContain("секрет-123");
    }

    [Fact]
    public void Escape_OnTheList_WithoutAPrompt_DoesNothing()
    {
        OperationListModel list = ListWith(1);

        list.Act(1, new RowAction.Escape(ApplyToAllChecked: false)).Should().Be(ListUpdate.Nothing);
    }

    [Fact]
    public void Escape_OnTheOwnWindow_WithoutAPrompt_StillCancels()
    {
        var model = new OperationWindowModel();
        model.Receive(Hello());
        model.Receive(new Begin("op", ProgressKind.Bytes));

        new RowAction.Escape(ApplyToAllChecked: false).ApplyTo(model).Send.Should().Equal(new CancelRequested());
    }

    // --- Misuse ---

    [Fact]
    public void AnActionForAnUnknownRow_ChangesNothing()
    {
        OperationListModel list = ListWith(1);

        list.Act(9, new RowAction.Close()).Should().Be(ListUpdate.Nothing);
    }
}
