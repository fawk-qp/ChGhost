using ChGhost.Core.Chess;
using ChGhost.Core.Diagnostics;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;
using ChGhost.Core.Vision;

namespace ChGhost.Tests;

public sealed class ScanHintRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredInvalidFrameRestoresDisplayOnSamePosition(bool playAsBlack)
    {
        var clock = new ScanClock();
        var guard = new ScanStabilityGuard(clock);
        var tracker = new GameStateTracker(clock);
        var start = StartFrame();
        tracker.Update(start, true, playAsBlack);
        guard.ReportValidPosition();
        bool needsCalculation = false;
        string bestMove = playAsBlack ? "" : "e2e4";
        Assert.True(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);
        clock.Advance(701);
        Assert.False(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);
        MainWindow.InvalidateDisplayedPosition(new BoardFrameChangeDetector(), ref needsCalculation, () => bestMove = "");

        TrackingUpdate returned = tracker.Update(start, false, playAsBlack);
        Assert.True(returned.IsUnchanged);
        Assert.Equal(playAsBlack ? MainWindow.UnchangedFrameAction.RestoreWaitingStatus : MainWindow.UnchangedFrameAction.Recalculate,
            MainWindow.ResolveUnchangedFrame(false, needsCalculation, returned.IsWaitingForOpponent, bestMove));
        Assert.False(MainWindow.ShouldSkipStaticConfirmedFrame(BoardFrameCheckOutcome.SkipStaticConfirmed, start.RawFen, needsCalculation));
    }

    [Fact]
    public void MissingKingClearsHintAtGraceBoundaryWithoutCommittingHistory()
    {
        var clock = new ScanClock();
        var guard = new ScanStabilityGuard(clock);
        var tracker = new GameStateTracker(clock);
        var history = new GameHistorySession();
        var start = StartFrame();
        const bool playAsBlack = true;
        history.Update(MainWindow.BuildFullFen(tracker.Update(start, true, playAsBlack), playAsBlack));
        var moved = After("e2e4");
        var confirmed = Confirm(tracker, moved, playAsBlack);
        Assert.True(confirmed.ShouldCalculateMove);
        history.Update(MainWindow.BuildFullFen(confirmed, playAsBlack));
        string positionCommand = history.BuildPositionCommand(history.Current!.ToFen());
        int generation = history.Generation;
        guard.ReportValidPosition();

        var grid = (char[,])moved.RawGrid.Clone();
        grid[0, 4] = '1';
        var missing = Frame(grid);
        string hint = "e7e5";
        bool dirty = false;
        var detector = new BoardFrameChangeDetector();
        void ScanMissingKing()
        {
            TrackingUpdate update = tracker.Update(missing, false, playAsBlack);
            Assert.True(MainWindow.IsInvalidKingFrame(update, MainWindow.HasValidKingCount(missing.RawGrid)));
            if (!guard.EvaluateInvalidPositionGrace().ShouldSuppressError)
                MainWindow.InvalidateDisplayedPosition(detector, ref dirty, () => hint = "");
        }

        ScanMissingKing();
        clock.Advance(699);
        ScanMissingKing();
        Assert.Equal("e7e5", hint);
        clock.Advance(1);
        ScanMissingKing();
        Assert.Empty(hint);
        Assert.True(Confirm(tracker, moved, playAsBlack).IsUnchanged);
        history.Update(MainWindow.BuildFullFen(Confirm(tracker, After("e2e4", "e7e5"), playAsBlack), playAsBlack));
        Assert.Equal(generation, history.Generation);
        Assert.Equal(positionCommand + " e7e5", history.BuildPositionCommand(history.Current!.ToFen()));
    }

    [Fact]
    public async Task TwoPliesDiscardPreviousFinalBeforeSearchAndAllowRetryAfterFailure()
    {
        var tracker = new GameStateTracker();
        var start = StartFrame();
        string? displayedFen = MainWindow.BuildFullFen(tracker.Update(start, true, false), false);
        string bestMove = "e2e4";
        var afterReply = After("e2e4", "e7e5");
        var update = Confirm(tracker, afterReply);
        Assert.True(update.ShouldCalculateMove);
        string newFen = MainWindow.BuildFullFen(update, false);
        Assert.NotEqual(displayedFen, newFen);
        MainWindow.AcceptDisplayedPosition(newFen, ref displayedFen, () => bestMove = "");
        Assert.Empty(bestMove);
        Assert.Equal(newFen, displayedFen);

        bool needsCalculation = true;
        var directory = Directory.CreateTempSubdirectory("chghost-retry-");
        try
        {
            string path = Path.Combine(directory.FullName, "invalid-engine.exe");
            File.WriteAllBytes(path, []);
            await using var engine = new StockfishEngine(path, AppSettings.CreateDefaults(), new FileAppLogger(directory.FullName));
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => engine.SearchOrAdoptPonderAsync(newFen, 80, 1));
            MainWindow.HandleSearchFailure(new BoardFrameChangeDetector(), File.Exists(path), ref needsCalculation);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
        var retry = tracker.Update(afterReply, false, false);
        Assert.True(retry.IsUnchanged);
        Assert.Equal(MainWindow.UnchangedFrameAction.Recalculate,
            MainWindow.ResolveUnchangedFrame(false, needsCalculation, retry.IsWaitingForOpponent, bestMove));
    }

    private static TrackingUpdate Confirm(GameStateTracker tracker, BoardRecognitionResult frame, bool playAsBlack = false)
    {
        TrackingUpdate result = tracker.Update(frame, false, playAsBlack);
        for (int i = 1; i < tracker.RequiredStableFrames; i++)
            result = tracker.Update(frame, false, playAsBlack);
        Assert.False(result.IsDebounced);
        return result;
    }

    private static BoardRecognitionResult StartFrame() => After();

    private static BoardRecognitionResult After(params string[] moves)
    {
        Assert.True(ChessPosition.TryParse(ChessPosition.StandardStartFen, out var position));
        foreach (string move in moves)
            Assert.True(ChessRules.TryApplyMove(position!, move, out position));
        return Frame(position!.Grid);
    }

    private static BoardRecognitionResult Frame(char[,] grid) =>
        new(grid, new double[8, 8, 13], new double[8, 8], GameStateTracker.GridToFen(grid));

    private sealed class ScanClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int milliseconds) => _now = _now.AddMilliseconds(milliseconds);
    }
}
