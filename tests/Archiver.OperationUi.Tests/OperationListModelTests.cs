using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: one window, a row per Shell connection.
public sealed class OperationListModelTests
{
    private static readonly int[] BothRows = [1, 2];

    private static Hello Hello() => new(FrameCodec.ProtocolVersion, "uk-UA", RightToLeft: false,
        new Dictionary<string, string> { [WindowStrings.Cancelling] = "Скасовується", [WindowStrings.Close] = "Закрити" });

    private static OperationListModel ListWith(params int[] rows)
    {
        var list = new OperationListModel();
        foreach (int row in rows)
        {
            list.Connect(row);
            list.Receive(row, Hello());
        }
        return list;
    }

    private static void Run(OperationListModel list, int row, ProgressKind kind = ProgressKind.Bytes)
    {
        list.Receive(row, new Begin($"op {row}", kind));
        list.ShowDelayElapsed(row);
    }

    private static IEnumerable<ProtocolMessage> To(ListUpdate update, int row) =>
        update.Send.Where(o => o.Row == row).Select(o => o.Message);

    // --- Happy path ---

    [Fact]
    public void Connect_AnswersReadyWithTheProtocol()
    {
        var list = new OperationListModel();

        ListUpdate update = list.Connect(1);

        To(update, 1).Should().Equal(new HelperReady(FrameCodec.ProtocolVersion));
        update.EndConnections.Should().BeEmpty();
    }

    [Fact]
    public void ARowShowsOnlyOnceItsOwnDelayPassed()
    {
        OperationListModel list = ListWith(1);
        list.Receive(1, new Begin("Видобування", ProgressKind.Bytes));
        list.VisibleRows().Should().BeEmpty();

        ListUpdate update = list.ShowDelayElapsed(1);

        update.Command.Should().Be(ListCommand.Show);
        list.VisibleRows().Select(r => r.Id).Should().Equal(1);
    }

    [Fact]
    public void FiveRowsOfDifferentKinds_ShowInConnectionOrder()
    {
        OperationListModel list = ListWith(1, 2, 3, 4, 5);
        foreach (int row in new[] { 3, 1, 5, 2, 4 })
            Run(list, row, row % 2 == 0 ? ProgressKind.Percent : ProgressKind.Bytes);

        list.VisibleRows().Select(r => r.Id).Should().Equal(1, 2, 3, 4, 5);
        list.VisibleRows().Select(r => r.Model.Kind).Should().Equal(
            ProgressKind.Bytes, ProgressKind.Percent, ProgressKind.Bytes, ProgressKind.Percent, ProgressKind.Bytes);
        list.IsStacked.Should().BeTrue();
    }

    [Fact]
    public void ASecondVisibleRow_RefreshesTheShownWindow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("b", ProgressKind.Bytes));

        list.ShowDelayElapsed(2).Command.Should().Be(ListCommand.Refresh);
    }

    [Fact]
    public void ProgressOfOneRow_LeavesTheOthersAsTheyWere()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Progress(10, "a.txt", "1"));

        list.Receive(2, new Progress(70, "b.txt", "2"));

        list.Row(1)!.Percent.Should().Be(10);
        list.Row(1)!.CurrentFile.Should().Be("a.txt");
        list.Row(2)!.Percent.Should().Be(70);
    }

    [Fact]
    public void ACleanEnd_RemovesOnlyItsRowAndEndsItsConnection()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        ListUpdate update = list.Receive(1, new Complete(null));

        To(update, 1).Should().Equal(new WindowClosed());
        update.EndConnections.Should().Equal(1);
        update.Command.Should().Be(ListCommand.Refresh);
        list.VisibleRows().Select(r => r.Id).Should().Equal(2);
    }

    [Fact]
    public void TheLastRowGoing_ClosesTheWindow()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        list.Receive(1, new Complete(null)).Command.Should().Be(ListCommand.Close);
    }

    [Fact]
    public void AResult_StaysUntilItsCloseButton()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "SHA-256", "00FF", Preformatted: true)));
        list.Receive(2, new Complete(null));

        list.VisibleRows().Select(r => r.Id).Should().Equal(1);

        ListUpdate update = list.CloseRow(1);

        To(update, 1).Should().Equal(new WindowClosed());
        update.Command.Should().Be(ListCommand.Close);
    }

    [Fact]
    public void AStackStaysCompact_AfterItShrinksToOneRow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        list.Receive(1, new Complete(null));

        list.IsStacked.Should().BeTrue();
    }

    [Fact]
    public void OneRow_IsNotAStack()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        list.IsStacked.Should().BeFalse();
    }

    // --- Boundary ---

    [Fact]
    public void The65thConnection_IsRefusedAsFull()
    {
        var list = new OperationListModel();
        for (int row = 1; row <= SharedWindowName.MostRows; row++)
            To(list.Connect(row), row).Should().Equal(new HelperReady(FrameCodec.ProtocolVersion));

        ListUpdate update = list.Connect(SharedWindowName.MostRows + 1);

        To(update, SharedWindowName.MostRows + 1).Should().Equal(new Refused(RefusalReason.Full));
        update.EndConnections.Should().Equal(SharedWindowName.MostRows + 1);
    }

    [Fact]
    public void AFreedRow_TakesANewConnectionAgain()
    {
        var list = new OperationListModel();
        for (int row = 1; row <= SharedWindowName.MostRows; row++)
            list.Connect(row);
        list.Disconnected(5);

        To(list.Connect(100), 100).Should().Equal(new HelperReady(FrameCodec.ProtocolVersion));
    }

    [Fact]
    public void AConnectionWhileExiting_IsRefusedAsClosing()
    {
        var list = new OperationListModel();
        list.BeginExit().Should().BeTrue();

        To(list.Connect(1), 1).Should().Equal(new Refused(RefusalReason.Closing));
    }

    [Fact]
    public void BeginExit_WithARowConnected_DoesNotExit()
    {
        OperationListModel list = ListWith(1);

        list.BeginExit().Should().BeFalse();
        To(list.Connect(2), 2).Should().Equal(new HelperReady(FrameCodec.ProtocolVersion));
    }

    [Fact]
    public void ARowWithoutBegin_IsNeverShown()
    {
        OperationListModel list = ListWith(1);

        list.ShowDelayElapsed(1).Command.Should().Be(ListCommand.None);
        list.VisibleRows().Should().BeEmpty();
    }

    [Fact]
    public void AnEndBeforeTheRowShowed_LeavesNoRow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("fast", ProgressKind.Bytes));

        ListUpdate update = list.Receive(2, new Complete(null));

        update.Command.Should().Be(ListCommand.None);
        list.VisibleRows().Select(r => r.Id).Should().Equal(1);
    }

    // --- Prompts, keys, pause ---

    [Fact]
    public void TwoPasswordPrompts_AnswerIntoTheirOwnConnections()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new AskPassword(7, "a.zip", 1, false, false));
        list.Receive(2, new AskPassword(7, "b.zip", 1, false, false));

        ListUpdate second = list.SubmitPassword(2, "two", applyToRemaining: false);
        ListUpdate first = list.SubmitPassword(1, "one", applyToRemaining: false);

        second.Send.Should().ContainSingle().Which.Should().Be(new Outgoing(2, new PasswordAnswer(7, "two", false)));
        first.Send.Should().ContainSingle().Which.Should().Be(new Outgoing(1, new PasswordAnswer(7, "one", false)));
    }

    [Fact]
    public void APromptInAShownWindow_Activates()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        list.Receive(2, new AskConflict(1, @"D:\a.txt", null, null, false)).Command.Should().Be(ListCommand.Activate);
    }

    [Fact]
    public void Escape_AnswersOnlyTheFocusedRowsPrompt()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new AskConfirm(3, "t", "m", "Так", "Ні"));

        ListUpdate update = list.Escape(1, applyToAllChecked: false);

        update.Send.Should().Equal(new Outgoing(1, new ConfirmAnswer(3, false)));
        list.Row(2)!.Phase.Should().Be(WindowPhase.Running);
    }

    [Fact]
    public void Escape_WithoutAPrompt_DoesNothing()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        ListUpdate update = list.Escape(1, applyToAllChecked: false);

        update.Send.Should().BeEmpty();
        list.Row(1)!.Phase.Should().Be(WindowPhase.Running);
    }

    [Fact]
    public void PausingOneRow_AsksOnlyItsShell()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new PauseState(Available: true, Paused: false));
        list.Receive(2, new PauseState(Available: true, Paused: false));

        list.TogglePause(2).Send.Should().Equal(new Outgoing(2, new PauseRequested(true)));
    }

    [Fact]
    public void CancellingOneRow_LeavesTheOthersRunning()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        ListUpdate update = list.CloseRow(1);

        update.Send.Should().Equal(new Outgoing(1, new CancelRequested()));
        list.Row(1)!.Phase.Should().Be(WindowPhase.Cancelling);
        list.Row(2)!.Phase.Should().Be(WindowPhase.Running);
    }

    // Its Begin and its question come together, before its show delay: the window is up already, behind Explorer.
    [Fact]
    public void APromptOfARowNotShownYet_ActivatesTheShownWindow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("b", ProgressKind.Bytes));

        ListUpdate update = list.Receive(2, new AskPassword(1, "b.zip", 1, false, false));

        update.Command.Should().Be(ListCommand.Activate);
        update.AskingRow.Should().Be(2);
    }

    [Fact]
    public void TheNextPromptOfARow_ActivatesNamingThatRow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new AskConfirm(1, "t", "m", "y", "n"));
        list.Receive(2, new AskConfirm(1, "t", "m", "y", "n"));
        list.Receive(2, new AskConfirm(2, "t", "m", "y", "n"));

        ListUpdate update = list.AnswerConfirm(2, true);

        update.Command.Should().Be(ListCommand.Activate);
        update.AskingRow.Should().Be(2);
    }

    [Fact]
    public void Escape_ClosesALoneOperationsResult_AsItsOwnWindowDid()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));

        list.Escape(1, applyToAllChecked: false).Command.Should().Be(ListCommand.Close);
    }

    [Fact]
    public void Escape_InTheStack_DismissesNoResult()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));

        list.Escape(1, applyToAllChecked: false).Should().Be(ListUpdate.Nothing);
    }

    // --- Keyboard focus: a key press aimed at one row never answers another ---

    [Fact]
    public void Focus_GoesToTheRowThatAsks_NotToTheFirstAsking()
    {
        OperationListModel list = ListWith(1, 2, 3);
        Run(list, 1);
        Run(list, 2);
        Run(list, 3);
        list.Receive(1, new AskConfirm(1, "t", "m", "y", "n"));
        list.Receive(2, new AskConfirm(1, "t", "m", "y", "n"));

        list.FocusTarget(focused: 3, asking: 2, changed: []).Should().Be(2);
        list.FocusTarget(focused: null, asking: 2, changed: []).Should().Be(2);
    }

    [Fact]
    public void Focus_StaysInARowWithAQuestionOpen_WhenAnotherRowAsks()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(2, new AskPassword(1, "b.zip", 1, false, false));
        list.Receive(1, new AskPassword(1, "a.zip", 1, false, false));

        list.FocusTarget(focused: 2, asking: 1, changed: []).Should().BeNull();
    }

    [Fact]
    public void Focus_InTheRowThatAsksAgain_GoesToItsNewQuestion()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(2, new AskConflict(2, @"D:\b", null, null, false));

        list.FocusTarget(focused: 2, asking: 2, changed: []).Should().Be(2);
    }

    [Fact]
    public void Focus_IsNotTakenByAnotherRowsResult()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));

        list.FocusTarget(focused: 2, asking: null, changed: [1]).Should().BeNull();
        list.FocusTarget(focused: 1, asking: null, changed: [1]).Should().Be(1);
        list.FocusTarget(focused: 2, asking: null, changed: [1, 2]).Should().Be(2);
        list.FocusTarget(focused: null, asking: null, changed: [1]).Should().Be(1);
        list.FocusTarget(focused: null, asking: null, changed: []).Should().BeNull();
    }

    // --- A window with nothing to show is hidden ---

    [Fact]
    public void TheLastVisibleRowGoing_WithAnotherNotShownYet_HidesTheWindow_AndTheOtherShowsIt()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("b", ProgressKind.Bytes));

        list.Receive(1, new Complete(null)).Command.Should().Be(ListCommand.Hide);
        list.ShowDelayElapsed(2).Command.Should().Be(ListCommand.Show);
    }

    [Fact]
    public void CloseAll_LeavingOnlyARowNeverShown_HidesTheWindow_UntilItEnds()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));
        list.Receive(2, new Begin("hidden", ProgressKind.Bytes));

        list.ConfirmCloseAll().Command.Should().Be(ListCommand.Hide);
        list.Receive(2, new Complete(null)).Command.Should().Be(ListCommand.Close);
    }

    // --- Taskbar ---

    [Fact]
    public void Indicator_IsTheMeanOfTheRunningRows()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Progress(20, null, null));
        list.Receive(2, new Progress(60, null, null));

        list.IndicatorState.Should().Be(TaskbarProgressState.Normal);
        list.IndicatorPercent.Should().Be(40);
    }

    [Fact]
    public void Indicator_IsYellowWhileAnyRowWaits()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(2, new AskPassword(1, "a.zip", 1, false, false));

        list.IndicatorState.Should().Be(TaskbarProgressState.Paused);
    }

    [Fact]
    public void Indicator_IsRedUntilAnErrorRowIsClosed()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Error, "t", "bad")));
        list.IndicatorState.Should().Be(TaskbarProgressState.Error);

        list.CloseRow(1);

        list.IndicatorState.Should().Be(TaskbarProgressState.Normal);
    }

    // --- Closing the whole window (decision 9) ---

    [Fact]
    public void CloseAll_WithOnlyResults_ClosesWithoutAsking()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));
        list.Receive(2, new Complete(new ResultText(ResultSeverity.Warning, "t", "w")));

        ListUpdate update = list.CloseAll();

        update.Command.Should().Be(ListCommand.Close);
        update.Send.Should().BeEquivalentTo(new[] { new Outgoing(1, new WindowClosed()), new Outgoing(2, new WindowClosed()) });
    }

    [Fact]
    public void CloseAll_WithARunningRow_AsksFirst()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        ListUpdate update = list.CloseAll();

        update.Command.Should().Be(ListCommand.AskCloseAll);
        update.Send.Should().BeEmpty();
        list.UnfinishedCount.Should().Be(1);
    }

    [Fact]
    public void TheQuestion_ChangesNothingUntilAnswered()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        list.CloseAll();

        list.Row(1)!.Phase.Should().Be(WindowPhase.Running);
        list.IsClosingAll.Should().BeFalse();
    }

    [Fact]
    public void ConfirmCloseAll_ARowNotShownYet_IsCancelledAndNeverShows()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("hidden", ProgressKind.Bytes));

        ListUpdate update = list.ConfirmCloseAll();

        To(update, 2).Should().Equal(new CancelRequested());
        list.ShowDelayElapsed(2);
        list.VisibleRows().Select(r => r.Id).Should().NotContain(2);
    }

    [Fact]
    public void ConfirmCloseAll_ARunningRow_IsCancelledAndGoesOnItsComplete()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        ListUpdate update = list.ConfirmCloseAll();

        To(update, 1).Should().Equal(new CancelRequested());
        update.Command.Should().NotBe(ListCommand.Close);
        list.Row(1)!.Status.Should().Be("Скасовується");

        list.Receive(1, new Complete(null)).Command.Should().Be(ListCommand.Close);
    }

    [Fact]
    public void ConfirmCloseAll_APausedRow_IsCancelled()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.Receive(1, new PauseState(Available: true, Paused: true));

        To(list.ConfirmCloseAll(), 1).Should().Equal(new CancelRequested());
        list.Row(1)!.IsPaused.Should().BeFalse();
    }

    [Fact]
    public void ConfirmCloseAll_ARowWithAPrompt_DropsThePromptAndCancels()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.Receive(1, new AskPassword(4, "a.zip", 1, false, false));

        To(list.ConfirmCloseAll(), 1).Should().Equal(new CancelRequested());
        list.Row(1)!.Prompt.Should().BeNull();
    }

    [Fact]
    public void ConfirmCloseAll_ARowAlreadyCancelling_GetsNothingMore()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.CloseRow(1);

        To(list.ConfirmCloseAll(), 1).Should().BeEmpty();
    }

    [Fact]
    public void ConfirmCloseAll_AResult_IsRemoved()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));

        ListUpdate update = list.ConfirmCloseAll();

        To(update, 1).Should().Equal(new WindowClosed());
        list.VisibleRows().Select(r => r.Id).Should().Equal(2);
    }

    [Fact]
    public void ConfirmCloseAll_AllSixStatesAtOnce_EndWhenTheLastCompletes()
    {
        OperationListModel list = ListWith(1, 2, 3, 4, 5, 6);
        list.Receive(1, new Begin("hidden", ProgressKind.Bytes));
        Run(list, 2);
        Run(list, 3);
        list.Receive(3, new PauseState(true, true));
        Run(list, 4);
        list.Receive(4, new AskConflict(1, @"D:\x", null, null, false));
        Run(list, 5);
        list.CloseRow(5);
        Run(list, 6);
        list.Receive(6, new Complete(new ResultText(ResultSeverity.Error, "t", "bad")));

        ListUpdate update = list.ConfirmCloseAll();

        update.Send.Should().BeEquivalentTo(new[]
        {
            new Outgoing(1, new CancelRequested()), new Outgoing(2, new CancelRequested()),
            new Outgoing(3, new CancelRequested()), new Outgoing(4, new CancelRequested()),
            new Outgoing(6, new WindowClosed()),
        });
        list.IsClosingAll.Should().BeTrue();
        foreach (int row in new[] { 1, 2, 3, 4 })
            list.Receive(row, new Complete(null)).Command.Should().NotBe(ListCommand.Close);
        list.Receive(5, new Complete(null)).Command.Should().Be(ListCommand.Close);
    }

    [Fact]
    public void WhileClosingAll_ANewConnectionIsRefused()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.ConfirmCloseAll();

        To(list.Connect(2), 2).Should().Equal(new Refused(RefusalReason.Closing));
    }

    [Fact]
    public void ASecondCloseAll_ClosesAtOnce()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.ConfirmCloseAll();

        ListUpdate update = list.CloseAll();

        update.Command.Should().Be(ListCommand.Close);
        update.Send.Should().BeEquivalentTo(new[] { new Outgoing(1, new WindowClosed()), new Outgoing(2, new WindowClosed()) });
        update.EndConnections.Should().BeEquivalentTo(BothRows);
    }

    // Between its HelperReady and its Begin a Shell takes WindowClosed alone for a window gone, and works on unseen.
    [Fact]
    public void ConfirmCloseAll_ARowWithoutBegin_IsCancelledBeforeItsWindowCloses()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);

        ListUpdate update = list.ConfirmCloseAll();

        To(update, 2).Should().Equal(new CancelRequested(), new WindowClosed());
        update.EndConnections.Should().Equal(2);
    }

    [Fact]
    public void CloseAll_WithOnlyCancellingRowsLeft_ClosesAtOnce()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.CloseRow(1);
        list.CloseRow(2);

        ListUpdate update = list.CloseAll();

        update.Command.Should().Be(ListCommand.Close);
        update.EndConnections.Should().BeEquivalentTo(BothRows);
    }

    [Fact]
    public void ClosingAll_IsOverOnceOnlyResultsAreLeft_AndANewCommandIsTaken()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.ConfirmCloseAll();
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Error, "t", "bad")));

        list.IsClosingAll.Should().BeFalse();
        To(list.Connect(2), 2).Should().Equal(new HelperReady(FrameCodec.ProtocolVersion));
        list.IsClosingAll.Should().BeFalse("the new command is not part of what was cancelled");
        list.Receive(2, new Begin("b", ProgressKind.Bytes));
        list.ShowDelayElapsed(2);
        list.VisibleRows().Select(r => r.Id).Should().Equal(1, 2);
    }

    // --- A Shell gone (decision 8) ---

    [Fact]
    public void AShownRunningRowsShellGone_StaysAsEndedUnexpectedly()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);

        ListUpdate update = list.Disconnected(1);

        update.Command.Should().Be(ListCommand.Refresh);
        list.VisibleRows().Single(r => r.Id == 1).EndedUnexpectedly.Should().BeTrue();
        list.IndicatorState.Should().Be(TaskbarProgressState.Error);
        list.CloseRow(1).Command.Should().Be(ListCommand.Refresh);
        list.VisibleRows().Select(r => r.Id).Should().Equal(2);
    }

    [Fact]
    public void ACancellingRowsShellGone_JustGoes()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.CloseRow(1);

        list.Disconnected(1);

        list.VisibleRows().Select(r => r.Id).Should().Equal(2);
    }

    [Fact]
    public void AHiddenRowsShellGone_LeavesNoTrace()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        list.Receive(2, new Begin("hidden", ProgressKind.Bytes));

        list.Disconnected(2).Command.Should().Be(ListCommand.None);
        list.VisibleRows().Select(r => r.Id).Should().Equal(1);
    }

    [Fact]
    public void AResultRowsShellGone_KeepsTheResult()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);
        list.Receive(1, new Complete(new ResultText(ResultSeverity.Information, "t", "ok")));

        list.Disconnected(1);

        list.Row(1)!.Phase.Should().Be(WindowPhase.Result);
    }

    // --- Misuse ---

    [Fact]
    public void AMessageForAnUnknownRow_ChangesNothing()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        list.Receive(9, new Complete(null)).Should().Be(ListUpdate.Nothing);
        list.CloseRow(9).Should().Be(ListUpdate.Nothing);
        list.VisibleRows().Select(r => r.Id).Should().Equal(1);
    }

    [Fact]
    public void ASecondConnectWithTheSameId_IsRejected()
    {
        var list = new OperationListModel();
        list.Connect(1);

        Action act = () => list.Connect(1);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void CompleteTwiceAndProgressAfterIt_TouchNoOtherRow()
    {
        OperationListModel list = ListWith(1, 2);
        Run(list, 1);
        Run(list, 2);
        list.Receive(1, new Complete(null));

        list.Receive(1, new Complete(null)).Should().Be(ListUpdate.Nothing);
        list.Receive(1, new Progress(50, null, null)).Should().Be(ListUpdate.Nothing);
        list.Row(2)!.Phase.Should().Be(WindowPhase.Running);
    }

    [Fact]
    public void AnAnswerWithNoPromptOpen_SendsNothing()
    {
        OperationListModel list = ListWith(1);
        Run(list, 1);

        list.SubmitPassword(1, "x", false).Send.Should().BeEmpty();
        list.AnswerConflict(1, ConflictChoice.Overwrite, false).Send.Should().BeEmpty();
        list.AnswerConfirm(1, true).Send.Should().BeEmpty();
    }
}
