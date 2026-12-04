using ChGhost.Core.Models;
using ChGhost.Core.Tracking;
using ChGhost.Core.Vision;
using System.Drawing;

namespace ChGhost.Tests;

public class GameStateTrackerTests
{
    [Fact]
    public void SingleUnstableFrameIsIgnoredUntilThreeIdenticalFramesArrive()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (7, 0, 'R'));
        char[,] transient = Board((7, 4, 'K'), (0, 4, 'k'), (6, 0, 'R'));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        TrackingUpdate firstTransient = tracker.Update(Recognize(transient), forceCalculate: false, playAsBlack: false);
        TrackingUpdate firstStable = tracker.Update(Recognize(initial), forceCalculate: false, playAsBlack: false);
        TrackingUpdate secondStable = tracker.Update(Recognize(initial), forceCalculate: false, playAsBlack: false);
        TrackingUpdate thirdStable = tracker.Update(Recognize(initial), forceCalculate: false, playAsBlack: false);

        Assert.True(firstTransient.IsDebounced);
        Assert.True(firstStable.IsDebounced);
        Assert.True(secondStable.IsDebounced);
        Assert.True(thirdStable.IsUnchanged);
        Assert.Equal('R', thirdStable.Grid[7, 0]);
        Assert.Equal('1', thirdStable.Grid[6, 0]);
    }

    [Fact]
    public void OpponentMoveRequestsCalculationAndOwnMoveWaits()
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] opponentMove = Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'r'), (7, 0, 'R'));
        var opponentTracker = new GameStateTracker();
        opponentTracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        Assert.True(opponentTracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(opponentTracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate opponentUpdate = opponentTracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false);
        Assert.True(opponentUpdate.ShouldCalculateMove);

        char[,] ownMove = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (6, 0, 'R'));
        var ownTracker = new GameStateTracker();
        ownTracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        Assert.True(ownTracker.Update(Recognize(ownMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(ownTracker.Update(Recognize(ownMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate ownUpdate = ownTracker.Update(Recognize(ownMove), forceCalculate: false, playAsBlack: false);
        Assert.True(ownUpdate.IsWaitingForOpponent);
        Assert.False(ownUpdate.ShouldCalculateMove);
    }

    [Fact]
    public void CaptureKeepsMovingPiecesColorWhenRawRecognitionInvertsIt()
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'B'), (3, 4, 'p'));
        char[,] rawCapture = Board((7, 4, 'K'), (0, 4, 'k'), (3, 4, 'b'));
        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(rawCapture), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(rawCapture), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate update = tracker.Update(Recognize(rawCapture), forceCalculate: false, playAsBlack: false);

        Assert.False(update.IsDebounced);
        Assert.Equal('B', update.Grid[3, 4]);
        Assert.Equal('1', update.Grid[4, 3]);
    }

    [Theory]
    [InlineData(false, 6, 5, "KQkq", "kq")]
    [InlineData(true, 2, 3, "KQkq", "kq")]
    public void CastlingStabilizesKingAndRookAndUpdatesFenRights(
        bool longCastle, int kingColumn, int rookColumn, string initialRights, string resultingRights)
    {
        char[,] initial = Board((7, 4, 'K'), (7, 0, 'R'), (7, 7, 'R'), (0, 4, 'k'), (0, 0, 'r'), (0, 7, 'r'));
        var tracker = new GameStateTracker();
        TrackingUpdate initialUpdate = tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        Assert.Equal(initialRights, initialUpdate.CastlingRights);

        char[,] castled = longCastle
            ? Board((7, 2, 'R'), (7, 3, 'K'), (7, 7, 'R'), (0, 4, 'k'), (0, 0, 'r'), (0, 7, 'r'))
            : Board((7, 6, 'R'), (7, 5, 'K'), (7, 0, 'R'), (0, 4, 'k'), (0, 0, 'r'), (0, 7, 'r'));
        TrackingUpdate update = tracker.Update(Recognize(castled), forceCalculate: true, playAsBlack: false);

        Assert.Equal('K', update.Grid[7, kingColumn]);
        Assert.Equal('R', update.Grid[7, rookColumn]);
        Assert.Equal(resultingRights, update.CastlingRights);
        string fullFen = $"{update.StableFen} w {update.CastlingRights} - 0 1";
        Assert.EndsWith($" w {resultingRights} - 0 1", fullFen);
    }

    [Fact]
    public void CastlingRepairDoesNotRepaintOpposingArrivals()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new GameStateTracker(clock);
        tracker.Update(Recognize(Board((7, 4, 'K'), (7, 7, 'R'), (0, 4, 'k'))), true, false);
        char[,] oppositeArrival = Board((7, 6, 'K'), (7, 5, 'r'), (0, 4, 'k'));
        TrackingUpdate update = ConfirmAfterDwell(tracker, clock, oppositeArrival, false, frames: 6);
        Assert.Equal('r', update.Grid[7, 5]);
    }

    [Fact]
    public void KingMoveAndOpposingRookReplyOnCastlingFilesPreserveBothMoves()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new GameStateTracker(clock);
        var history = new GameHistorySession();
        char[,] initial = Board((6, 4, 'K'), (1, 0, 'r'), (0, 7, 'k'));
        TrackingUpdate first = tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        history.Update(MainWindow.BuildFullFen(first, playAsBlack: false));
        int generation = history.Generation;

        char[,] reply = MovePiece(MovePiece(initial, 6, 4, 5, 5), 1, 0, 1, 2);
        TrackingUpdate update = ConfirmAfterDwell(tracker, clock, reply, playAsBlack: false);
        Assert.Equal(GameStateTracker.GridToFen(reply), update.StableFen);
        Assert.True(update.IsValid);
        Assert.False(update.IsIllegalPosition);
        history.Update(MainWindow.BuildFullFen(update, playAsBlack: false));
        Assert.Equal(new[] { "e2f3", "a7c7" }, history.Moves);
        Assert.Equal(generation, history.Generation);
    }

    [Fact]
    public void ExactStartAfterAnEndgameResetsHistoryAndRestoresCastlingRights()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new GameStateTracker(clock);
        var history = new GameHistorySession();
        char[,] endgame = Board((7, 6, 'K'), (0, 6, 'k'), (2, 0, 'P'));
        TrackingUpdate first = tracker.Update(Recognize(endgame), forceCalculate: true, playAsBlack: true);
        history.Update(MainWindow.BuildFullFen(first, playAsBlack: true));
        int generation = history.Generation;

        TrackingUpdate restart = ConfirmAfterDwell(tracker, clock, StartBoard(), playAsBlack: true);
        Assert.True(restart.IsValid);
        Assert.False(restart.IsIllegalPosition);
        Assert.True(restart.IsWaitingForOpponent);
        Assert.Equal(ChGhost.Core.Chess.ChessPosition.StandardStartFen, MainWindow.BuildFullFen(restart, playAsBlack: true));
        history.Update(MainWindow.BuildFullFen(restart, playAsBlack: true));
        Assert.Equal(generation + 1, history.Generation);
        Assert.True(history.IsRootedAtStandardStart);
        Assert.Empty(history.Moves);

        char[,] e4 = MovePiece(StartBoard(), 6, 4, 4, 4);
        TrackingUpdate next = ConfirmAfterDwell(tracker, clock, e4, playAsBlack: true);
        Assert.True(next.ShouldCalculateMove);
        history.Update(MainWindow.BuildFullFen(next, playAsBlack: true));
        Assert.Equal(new[] { "e2e4" }, history.Moves);
    }

    [Fact]
    public void StaticSkipResumesAfterConfirmationButKeepsSamplingSuppressedArrivals()
    {
        var tracker = new GameStateTracker();
        var detector = new BoardFrameChangeDetector();
        using var bitmap = new Bitmap(128, 128);
        BoardFrameCheckOutcome Inspect() =>
            detector.Inspect(bitmap, playAsBlack: false, tracker.HasPendingTransition, forceRecognize: false).Outcome;
        var kings = Recognize(Board((7, 4, 'K'), (0, 4, 'k')));
        Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, Inspect());
        tracker.Update(kings, forceCalculate: true, playAsBlack: false);
        detector.CommitConfirmedFrame(kings, boardVisible: true);
        Assert.Equal(BoardFrameCheckOutcome.SkipStaticConfirmed, Inspect());

        using (Graphics graphics = Graphics.FromImage(bitmap))
            graphics.Clear(Color.White);
        var completed = Recognize(Board((7, 4, 'K'), (0, 4, 'k'), (7, 0, 'R')));
        Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, Inspect());
        Assert.True(tracker.Update(completed, forceCalculate: false, playAsBlack: false).IsDebounced);
        detector.CommitPendingFrame(completed, boardVisible: true);
        Assert.Equal(BoardFrameCheckOutcome.ReusePending, Inspect());
        Assert.True(tracker.Update(completed, forceCalculate: false, playAsBlack: false).IsDebounced);
        detector.ResetPending();
        for (int frame = 3; frame <= 4; frame++)
        {
            Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, Inspect());
            Assert.True(tracker.Update(completed, forceCalculate: false, playAsBlack: false).IsUnchanged);
            detector.CommitConfirmedFrame(completed, boardVisible: true);
        }
        Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, Inspect());
        TrackingUpdate settled = tracker.Update(completed, forceCalculate: false, playAsBlack: false);
        Assert.Equal('R', settled.Grid[7, 0]);
        detector.CommitConfirmedFrame(completed, boardVisible: true);
        Assert.Equal(BoardFrameCheckOutcome.SkipStaticConfirmed, Inspect());
        Assert.True(tracker.Update(completed, forceCalculate: false, playAsBlack: false).IsUnchanged);
        Assert.Equal(BoardFrameCheckOutcome.SkipStaticConfirmed, Inspect());
    }

    [Fact]
    public void ConfirmedMoveWithSuppressedSameColorCorrectionKeepsSamplingUntilCorrectionSettles()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new GameStateTracker(clock);
        char[,] initial = Board((7, 6, 'K'), (0, 6, 'k'), (5, 0, 'R'), (1, 4, 'p'));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        char[,] corrected = MovePiece(initial, 1, 4, 3, 4);
        corrected[5, 0] = 'P';

        TrackingUpdate move = ConfirmAfterDwell(tracker, clock, corrected, playAsBlack: false);
        Assert.True(move.ShouldCalculateMove);
        Assert.Equal('R', move.Grid[5, 0]);
        Assert.True(tracker.HasPendingTransition);
        TrackingUpdate fourth = tracker.Update(Recognize(corrected), false, false);
        Assert.True(fourth.IsUnchanged);
        Assert.True(tracker.HasPendingTransition);
        TrackingUpdate fifth = tracker.Update(Recognize(corrected), false, false);
        Assert.Equal('P', fifth.Grid[5, 0]);
        Assert.False(tracker.HasPendingTransition);
    }

    [Fact]
    public void EnPassantCaptureKeepsAttackingPawn()
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (3, 4, 'P'), (3, 3, 'p'));
        char[,] rawAfterCapture = Board((7, 4, 'K'), (0, 4, 'k'), (2, 3, 'P'));
        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        TrackingUpdate update = tracker.Update(Recognize(rawAfterCapture), forceCalculate: true, playAsBlack: false);

        Assert.Equal('P', update.Grid[2, 3]);
        Assert.Equal('1', update.Grid[3, 3]);
        Assert.Equal('1', update.Grid[3, 4]);
    }

    [Theory]
    [InlineData('P', 1, 0, 0, 0, 'Q')]
    [InlineData('p', 6, 7, 7, 7, 'q')]
    public void PromotionKeepsRecognizedPromotedPiece(char pawn, int fromRow, int fromCol, int toRow, int toCol, char promoted)
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (fromRow, fromCol, pawn));
        char[,] rawPromotion = Board((7, 4, 'K'), (0, 4, 'k'), (toRow, toCol, promoted));
        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        TrackingUpdate update = tracker.Update(Recognize(rawPromotion), forceCalculate: true, playAsBlack: false);

        Assert.Equal(promoted, update.Grid[toRow, toCol]);
        Assert.Equal('1', update.Grid[fromRow, fromCol]);
    }

    [Fact]
    public void KingAndPawnLimitsSelectBestRemainingClassScores()
    {
        char[,] raw = Board(
            (7, 4, 'K'), (6, 4, 'K'), (0, 4, 'k'),
            (1, 0, 'P'), (1, 1, 'P'), (1, 2, 'P'), (1, 3, 'P'), (1, 4, 'P'),
            (1, 5, 'P'), (1, 6, 'P'), (1, 7, 'P'), (2, 0, 'P'));
        BoardRecognitionResult result = Recognize(raw);
        result.ClassScores[6, 4, (int)PieceClass.WhiteKing] = 0.6;
        result.ClassScores[6, 4, (int)PieceClass.WhiteQueen] = 0.8;
        result.ClassScores[7, 4, (int)PieceClass.WhiteKing] = 0.95;
        result.ClassScores[7, 4, (int)PieceClass.WhiteQueen] = 0.2;
        result.ClassScores[2, 0, (int)PieceClass.WhitePawn] = 0.1;
        result.ClassScores[2, 0, (int)PieceClass.WhiteQueen] = 0.9;

        TrackingUpdate update = new GameStateTracker().Update(result, forceCalculate: true, playAsBlack: false);

        Assert.Equal('Q', update.Grid[6, 4]);
        Assert.Equal('K', update.Grid[7, 4]);
        Assert.Equal('Q', update.Grid[2, 0]);
        Assert.Equal(8, Count(update.Grid, 'P'));
        Assert.True(update.IsValid);
    }

    [Fact]
    public void OccupiedPieceIsNotRecoloredWhenNoPieceDeparted()
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'B'));
        char[,] inverted = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'b'));
        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(inverted), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(inverted), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate update = tracker.Update(Recognize(inverted), forceCalculate: false, playAsBlack: false);

        Assert.Equal('B', update.Grid[4, 3]);
        Assert.True(update.IsUnchanged);
    }

    [Fact]
    public void TwoFrameIntermediateAnimationDoesNotTriggerCalculationBeforeFinalMoveSettles()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);

        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 3, 'r'), (7, 0, 'R'));
        char[,] midAnimation = Board((7, 4, 'K'), (0, 4, 'k'), (1, 3, 'q'), (7, 0, 'R'));
        char[,] finalMove = Board((7, 4, 'K'), (0, 4, 'k'), (3, 3, 'r'), (7, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        // Two intermediate frames 120ms apart (Discord frame repeat / mid-slide) must stay debounced.
        Assert.True(tracker.Update(Recognize(midAnimation), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(Recognize(midAnimation), forceCalculate: false, playAsBlack: false).IsDebounced);

        // Final settled move confirms only after 3 frames and >= 220ms dwell.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(Recognize(finalMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(Recognize(finalMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate confirmed = tracker.Update(Recognize(finalMove), forceCalculate: false, playAsBlack: false);

        Assert.False(confirmed.IsDebounced);
        Assert.True(confirmed.ShouldCalculateMove);
        Assert.Equal('r', confirmed.Grid[3, 3]);
        Assert.Equal('1', confirmed.Grid[1, 3]);
    }

    [Fact]
    public void DwellTimeBlocksFastBurstEvenAfterThreeFramesWhileForceCalculateIsImmediate()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);

        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] opponentMove = Board((7, 4, 'K'), (0, 4, 'k'), (2, 0, 'r'), (7, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        // 4 rapid frames at 50ms intervals (150ms total < 220ms dwell) remain debounced.
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);

        // Advancing past 220ms confirms immediately on the next frame.
        clock.Advance(TimeSpan.FromMilliseconds(75));
        TrackingUpdate settled = tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false);
        Assert.False(settled.IsDebounced);
        Assert.True(settled.ShouldCalculateMove);

        // forceCalculate (Alt+3 / Alt+R) bypasses both frame streak and dwell immediately.
        char[,] instantPosition = Board((7, 4, 'K'), (0, 4, 'k'), (2, 0, 'r'), (5, 0, 'R'));
        TrackingUpdate forced = tracker.Update(Recognize(instantPosition), forceCalculate: true, playAsBlack: false);
        Assert.False(forced.IsDebounced);
        Assert.True(forced.ShouldCalculateMove);
        Assert.Equal('R', forced.Grid[5, 0]);
    }

    [Fact]
    public void DisappearingPieceWithoutArrivalIsDebouncedAndPreservesConfirmedGridAndCastling()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (7, 7, 'R'), (7, 6, 'N'), (0, 4, 'k'), (0, 0, 'r'));
        char[,] liftedPieces = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r')); // h1 rook & g1 knight hidden/lifted

        TrackingUpdate initUpdate = tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        Assert.Equal("Kq", initUpdate.CastlingRights);

        for (int i = 0; i < 5; i++)
        {
            TrackingUpdate update = tracker.Update(Recognize(liftedPieces), forceCalculate: false, playAsBlack: false);
            Assert.True(update.IsDebounced);
            Assert.False(update.ShouldCalculateMove);
        }

        // Restoring original position keeps castling rights intact without triggering false calculation.
        for (int i = 0; i < 2; i++)
            Assert.True(tracker.Update(Recognize(initial), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate restored = tracker.Update(Recognize(initial), forceCalculate: false, playAsBlack: false);
        Assert.True(restored.IsUnchanged);
        Assert.False(restored.ShouldCalculateMove);
        Assert.Equal("Kq", restored.CastlingRights);
    }

    [Fact]
    public void PhantomPieceOnEmptySquareWithoutDepartureIsSuppressed()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (7, 2, 'R'));
        char[,] phantom = Board((7, 4, 'K'), (0, 4, 'k'), (7, 2, 'R'), (7, 0, 'n'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(phantom), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(phantom), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate result = tracker.Update(Recognize(phantom), forceCalculate: false, playAsBlack: false);

        Assert.True(result.IsUnchanged);
        Assert.False(result.ShouldCalculateMove);
        Assert.Equal('1', result.Grid[7, 0]);
    }

    [Fact]
    public void IllegalTransitionDoesNotPoisonConfirmedStateOrNextLegalMove()
    {
        var tracker = new GameStateTracker();
        // White R at (1,3) checks black king (0,4) if moved to (0,3); black q at (0,0) moves to (1,0).
        // If both appear simultaneously (opponentMoved && iMoved -> whiteToMove=true), black king is in check -> illegal.
        char[,] start = Board((7, 4, 'K'), (0, 4, 'k'), (1, 3, 'R'), (0, 0, 'q'));
        char[,] illegalMove = Board((7, 4, 'K'), (0, 4, 'k'), (0, 3, 'R'), (1, 0, 'q'));

        tracker.Update(Recognize(start), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(illegalMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(illegalMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate rejected = tracker.Update(Recognize(illegalMove), forceCalculate: false, playAsBlack: false);

        Assert.True(rejected.IsIllegalPosition);
        Assert.False(rejected.ShouldCalculateMove);

        // Next valid opponent move recovers cleanly from original `start` without any poisoned R on d8.
        char[,] validReply = Board((7, 4, 'K'), (0, 4, 'k'), (1, 3, 'R'), (1, 0, 'q'));
        Assert.True(tracker.Update(Recognize(validReply), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(validReply), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate accepted = tracker.Update(Recognize(validReply), forceCalculate: false, playAsBlack: false);

        Assert.False(accepted.IsIllegalPosition);
        Assert.True(accepted.ShouldCalculateMove);
        Assert.Equal('R', accepted.Grid[1, 3]);
        Assert.Equal('1', accepted.Grid[0, 3]);
    }

    [Fact]
    public void OwnMoveGivingCheckIsAcceptedAsWaitingForOpponent()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (2, 0, 'R'), (0, 0, 'r'));
        char[,] whiteGivesCheck = Board((7, 4, 'K'), (0, 4, 'k'), (0, 2, 'R'), (0, 0, 'r'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(whiteGivesCheck), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(whiteGivesCheck), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate update = tracker.Update(Recognize(whiteGivesCheck), forceCalculate: false, playAsBlack: false);

        Assert.False(update.IsIllegalPosition);
        Assert.True(update.IsWaitingForOpponent);
        Assert.False(update.ShouldCalculateMove);
    }

    [Fact]
    public void UncertainMinConfidenceRequiresFourthConfirmationFrame()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] opponentMove = Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'r'), (7, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        BoardRecognitionResult blurryMove = Recognize(opponentMove, meanConfidence: 0.90, minConfidence: 0.42);

        Assert.True(tracker.Update(blurryMove, forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(blurryMove, forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(blurryMove, forceCalculate: false, playAsBlack: false).IsDebounced);

        TrackingUpdate fourth = tracker.Update(blurryMove, forceCalculate: false, playAsBlack: false);
        Assert.False(fourth.IsDebounced);
        Assert.True(fourth.ShouldCalculateMove);
    }

    [Fact]
    public void ResetPendingTransitionClearsStreakWithoutLosingConfirmedBoard()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] opponentMove = Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'r'), (7, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);

        // Interruption (e.g. low-confidence / drag / occluded frame) resets pending streak.
        tracker.ResetPendingTransition();

        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate confirmed = tracker.Update(Recognize(opponentMove), forceCalculate: false, playAsBlack: false);
        Assert.False(confirmed.IsDebounced);
        Assert.True(confirmed.ShouldCalculateMove);
    }

    [Fact]
    public void MissingOwnKingIsNotFabricatedFromOpponentPieces()
    {
        // FEN: 8/8/8/8/8/8/pppppppp/rnbkqbnr (no white pieces at all; high WhiteKing score on g2 = (6,6)).
        char[,] raw = Board(
            (6, 0, 'p'), (6, 1, 'p'), (6, 2, 'p'), (6, 3, 'p'), (6, 4, 'p'), (6, 5, 'p'), (6, 6, 'p'), (6, 7, 'p'),
            (7, 0, 'r'), (7, 1, 'n'), (7, 2, 'b'), (7, 3, 'k'), (7, 4, 'q'), (7, 5, 'b'), (7, 6, 'n'), (7, 7, 'r'));
        BoardRecognitionResult result = Recognize(raw);
        result.ClassScores[6, 6, (int)PieceClass.WhiteKing] = 0.99;

        TrackingUpdate update = new GameStateTracker().Update(result, forceCalculate: true, playAsBlack: false);

        Assert.False(update.IsValid);
        Assert.Equal(0, update.WhiteKings);
        Assert.Equal(1, update.BlackKings);
        Assert.Equal('p', update.Grid[6, 6]);
    }

    [Fact]
    public void ValidEndgamesWithoutExtraPiecesAreAccepted()
    {
        var kvskTracker = new GameStateTracker();
        char[,] kVsK = Board((7, 4, 'K'), (0, 4, 'k'));
        TrackingUpdate kVsKUpdate = kvskTracker.Update(Recognize(kVsK), forceCalculate: true, playAsBlack: false);
        Assert.True(kVsKUpdate.IsValid);
        Assert.False(kVsKUpdate.IsIllegalPosition);
        Assert.Equal(1, kVsKUpdate.WhiteKings);
        Assert.Equal(1, kVsKUpdate.BlackKings);
        Assert.Equal("4k3/8/8/8/8/8/8/4K3", kVsKUpdate.StableFen);

        var kVsKpTracker = new GameStateTracker();
        char[,] kVsKp = Board((7, 4, 'K'), (0, 4, 'k'), (2, 3, 'p'));
        TrackingUpdate kVsKpUpdate = kVsKpTracker.Update(Recognize(kVsKp), forceCalculate: true, playAsBlack: false);
        Assert.True(kVsKpUpdate.IsValid);
        Assert.False(kVsKpUpdate.IsIllegalPosition);
        Assert.Equal(1, kVsKpUpdate.WhiteKings);
        Assert.Equal(1, kVsKpUpdate.BlackKings);
        Assert.Equal("4k3/8/3p4/8/8/8/8/4K3", kVsKpUpdate.StableFen);
    }

    [Fact]
    public void MissingOwnKingRestoresFromSameColorPieceEvenIfEnemySquareHasHigherKingScore()
    {
        // White king on e1 misread as 'Q', black pawn on g2 has higher WhiteKing score.
        // Only same-color square (e1) may be promoted to WhiteKing.
        char[,] raw = Board((7, 4, 'Q'), (6, 6, 'p'), (0, 4, 'k'));
        BoardRecognitionResult result = Recognize(raw);
        result.ClassScores[7, 4, (int)PieceClass.WhiteKing] = 0.70;
        result.ClassScores[6, 6, (int)PieceClass.WhiteKing] = 0.99;

        TrackingUpdate update = new GameStateTracker().Update(result, forceCalculate: true, playAsBlack: false);

        Assert.True(update.IsValid);
        Assert.Equal('K', update.Grid[7, 4]);
        Assert.Equal('p', update.Grid[6, 6]);
    }

    [Fact]
    public void PureArrivalsAreSuppressedThroughFourthFrameAndAcceptedOnFifth()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);

        char[,] partialKingsOnly = Board((7, 4, 'K'), (0, 4, 'k'));
        char[,] completedBoard = Board((7, 4, 'K'), (7, 0, 'R'), (0, 4, 'k'), (0, 0, 'r'));

        tracker.Update(Recognize(partialKingsOnly), forceCalculate: true, playAsBlack: false);

        // Frames 1-2: debounced by streak (< 3).
        Assert.True(tracker.Update(Recognize(completedBoard), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(Recognize(completedBoard), forceCalculate: false, playAsBlack: false).IsDebounced);

        // Frames 3-4: pure arrivals still suppressed to prevent transient phantom pieces.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate third = tracker.Update(Recognize(completedBoard), forceCalculate: false, playAsBlack: false);
        Assert.True(third.IsUnchanged);
        Assert.Equal('1', third.Grid[7, 0]);
        Assert.Equal('1', third.Grid[0, 0]);

        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate fourth = tracker.Update(Recognize(completedBoard), forceCalculate: false, playAsBlack: false);
        Assert.True(fourth.IsUnchanged);
        Assert.Equal('1', fourth.Grid[7, 0]);
        Assert.Equal('1', fourth.Grid[0, 0]);

        // Frame 5 (_requiredStableFrames + 2): sustained board completion is accepted.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate fifth = tracker.Update(Recognize(completedBoard), forceCalculate: false, playAsBlack: false);
        Assert.False(fifth.IsDebounced);
        Assert.False(fifth.IsUnchanged);
        Assert.Equal('R', fifth.Grid[7, 0]);
        Assert.Equal('r', fifth.Grid[0, 0]);
    }

    [Fact]
    public void TwoHalfMovesInSingleTransitionPreserveTurnOwnership()
    {
        // Scenario 1: My turn -> my move + opponent reply in one interval -> calculate my next move.
        var clock1 = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var myTurnTracker = new GameStateTracker(
            clock1,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);
        char[,] start1 = Board((7, 4, 'K'), (0, 4, 'k'), (6, 4, 'P'), (1, 4, 'p'));
        char[,] afterE4E5 = Board((7, 4, 'K'), (0, 4, 'k'), (4, 4, 'P'), (3, 4, 'p'));

        TrackingUpdate init1 = myTurnTracker.Update(Recognize(start1), forceCalculate: true, playAsBlack: false);
        Assert.False(init1.IsWaitingForOpponent);

        TrackingUpdate turnAfterDouble = ConfirmAfterDwell(myTurnTracker, clock1, afterE4E5, playAsBlack: false);
        Assert.False(turnAfterDouble.IsWaitingForOpponent);
        Assert.True(turnAfterDouble.ShouldCalculateMove);

        // Scenario 2: Waiting for opponent -> opponent move + my premove in one interval -> keep waiting.
        var clock2 = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var waitingTracker = new GameStateTracker(
            clock2,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);
        char[,] start2 = Board((7, 4, 'K'), (0, 4, 'k'), (6, 4, 'P'), (6, 3, 'P'), (1, 4, 'p'));
        char[,] afterMyMove = Board((7, 4, 'K'), (0, 4, 'k'), (4, 4, 'P'), (6, 3, 'P'), (1, 4, 'p'));
        char[,] afterOpponentAndPremove = Board((7, 4, 'K'), (0, 4, 'k'), (4, 4, 'P'), (4, 3, 'P'), (3, 4, 'p'));

        waitingTracker.Update(Recognize(start2), forceCalculate: true, playAsBlack: false);
        TrackingUpdate waiting = ConfirmAfterDwell(waitingTracker, clock2, afterMyMove, playAsBlack: false);
        Assert.True(waiting.IsWaitingForOpponent);
        Assert.False(waiting.ShouldCalculateMove);

        TrackingUpdate afterPremove = ConfirmAfterDwell(waitingTracker, clock2, afterOpponentAndPremove, playAsBlack: false);
        Assert.True(afterPremove.IsWaitingForOpponent);
        Assert.False(afterPremove.ShouldCalculateMove);
    }

    [Fact]
    public void SpecialMovesConfirmThroughDebounceAndDwellWithoutForceCalculate()
    {
        // 1. Castling through non-forced debounce + dwell
        var castleClock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var castleTracker = new GameStateTracker(castleClock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] castleStart = Board((7, 4, 'K'), (7, 7, 'R'), (0, 4, 'k'), (0, 0, 'r'));
        char[,] castled = Board((7, 6, 'K'), (7, 5, 'R'), (0, 4, 'k'), (0, 0, 'r'));
        castleTracker.Update(Recognize(castleStart), forceCalculate: true, playAsBlack: false);
        TrackingUpdate castleUpdate = ConfirmAfterDwell(castleTracker, castleClock, castled, playAsBlack: false);
        Assert.False(castleUpdate.IsDebounced);
        Assert.True(castleUpdate.IsWaitingForOpponent);
        Assert.Equal("q", castleUpdate.CastlingRights);
        Assert.Equal('K', castleUpdate.Grid[7, 6]);
        Assert.Equal('R', castleUpdate.Grid[7, 5]);

        // 2. En passant from starting position through non-forced debounce + dwell
        var epClock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var epTracker = new GameStateTracker(epClock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] g = StartBoard();
        epTracker.Update(Recognize(g), forceCalculate: true, playAsBlack: false);
        g = MovePiece(g, 6, 4, 4, 4); // 1. e4
        Assert.True(ConfirmAfterDwell(epTracker, epClock, g, playAsBlack: false).IsWaitingForOpponent);
        g = MovePiece(g, 0, 6, 2, 5); // 1... Nf6
        Assert.True(ConfirmAfterDwell(epTracker, epClock, g, playAsBlack: false).ShouldCalculateMove);
        g = MovePiece(g, 4, 4, 3, 4); // 2. e5
        Assert.True(ConfirmAfterDwell(epTracker, epClock, g, playAsBlack: false).IsWaitingForOpponent);
        g = MovePiece(g, 1, 3, 3, 3); // 2... d5
        TrackingUpdate pushUpdate = ConfirmAfterDwell(epTracker, epClock, g, playAsBlack: false);
        Assert.True(pushUpdate.ShouldCalculateMove);
        Assert.Equal("d6", pushUpdate.EnPassantTarget);

        g = MovePiece(g, 3, 4, 2, 3);
        g[3, 3] = '1'; // 3. exd6 e.p.
        TrackingUpdate epUpdate = ConfirmAfterDwell(epTracker, epClock, g, playAsBlack: false);
        Assert.False(epUpdate.IsDebounced);
        Assert.True(epUpdate.IsWaitingForOpponent);
        Assert.Equal('P', epUpdate.Grid[2, 3]);
        Assert.Equal('1', epUpdate.Grid[3, 3]);
        Assert.Equal("-", epUpdate.EnPassantTarget);
        Assert.Equal(HistoryConfidence.Tracked, epUpdate.Confidence);

        // 3. Promotion through non-forced debounce + dwell
        var promoClock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var promoTracker = new GameStateTracker(promoClock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] promoStart = Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'P'));
        char[,] promoDone = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'Q'));
        promoTracker.Update(Recognize(promoStart), forceCalculate: true, playAsBlack: false);
        TrackingUpdate promoUpdate = ConfirmAfterDwell(promoTracker, promoClock, promoDone, playAsBlack: false);
        Assert.False(promoUpdate.IsDebounced);
        Assert.True(promoUpdate.IsWaitingForOpponent);
        Assert.Equal('Q', promoUpdate.Grid[0, 0]);
        Assert.Equal('1', promoUpdate.Grid[1, 0]);
    }

    [Fact]
    public void NewGameAsBlackWaitsForWhiteEvenWithForceCalculateWhileMidgameManualScanCalculates()
    {
        var tracker = new GameStateTracker();
        char[,] start = StartBoard();

        // New game as Black -> White moves first even if Alt+3/Alt+R forces scan.
        TrackingUpdate startAsBlack = tracker.Update(Recognize(start), forceCalculate: true, playAsBlack: true);
        Assert.True(startAsBlack.WhiteToMove);
        Assert.True(startAsBlack.IsWaitingForOpponent);
        Assert.False(startAsBlack.ShouldCalculateMove);

        // Subsequent unchanged frame as Black keeps waiting cleanly.
        TrackingUpdate steadyBlack = tracker.Update(Recognize(start), forceCalculate: false, playAsBlack: true);
        Assert.True(steadyBlack.IsUnchanged);
        Assert.True(steadyBlack.WhiteToMove);
        Assert.True(steadyBlack.IsWaitingForOpponent);
        Assert.False(steadyBlack.ShouldCalculateMove);

        // Midgame Alt+R reset -> Unknown turn -> forced calculation starts immediately.
        tracker.Reset();
        char[,] midgame = Board((7, 4, 'K'), (0, 4, 'k'), (4, 4, 'P'), (3, 4, 'p'));
        TrackingUpdate forcedMidgame = tracker.Update(Recognize(midgame), forceCalculate: true, playAsBlack: true);
        Assert.Null(forcedMidgame.WhiteToMove);
        Assert.False(forcedMidgame.IsWaitingForOpponent);
        Assert.True(forcedMidgame.ShouldCalculateMove);
    }

    [Fact]
    public void KnightReturnToStartPreservesSideToMoveQueue()
    {
        // 1. Nf3 Nf6 2. Ng1 Ng8 -> Black ends the shuttle, so it is White's turn (and Black waits).
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var blackTracker = new GameStateTracker(clock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] g = StartBoard();
        Assert.True(blackTracker.Update(Recognize(g), forceCalculate: true, playAsBlack: true).IsWaitingForOpponent);

        g = MovePiece(g, 7, 6, 5, 5); // 1. Nf3 -> Black calculates
        TrackingUpdate afterNf3 = ConfirmAfterDwell(blackTracker, clock, g, playAsBlack: true);
        Assert.False(afterNf3.IsWaitingForOpponent);
        Assert.True(afterNf3.ShouldCalculateMove);
        Assert.False(afterNf3.WhiteToMove);

        g = MovePiece(g, 0, 6, 2, 5); // 1... Nf6 -> Black waits
        TrackingUpdate afterNf6 = ConfirmAfterDwell(blackTracker, clock, g, playAsBlack: true);
        Assert.True(afterNf6.IsWaitingForOpponent);
        Assert.False(afterNf6.ShouldCalculateMove);
        Assert.True(afterNf6.WhiteToMove);

        g = MovePiece(g, 5, 5, 7, 6); // 2. Ng1 -> Black calculates
        TrackingUpdate afterNg1 = ConfirmAfterDwell(blackTracker, clock, g, playAsBlack: true);
        Assert.False(afterNg1.IsWaitingForOpponent);
        Assert.True(afterNg1.ShouldCalculateMove);
        Assert.False(afterNg1.WhiteToMove);

        g = MovePiece(g, 2, 5, 0, 6); // 2... Ng8 -> returns to start, still White's turn so Black waits
        TrackingUpdate returnedAsBlack = ConfirmAfterDwell(blackTracker, clock, g, playAsBlack: true);
        Assert.True(returnedAsBlack.WhiteToMove);
        Assert.True(returnedAsBlack.IsWaitingForOpponent);
        Assert.False(returnedAsBlack.ShouldCalculateMove);
        Assert.Equal(3, returnedAsBlack.FullmoveNumber);

        // And for White: returning Nf3->Ng1 directly keeps WhiteToMove=false (queue does not reset to White).
        var whiteClock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var whiteTracker = new GameStateTracker(whiteClock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] start = StartBoard();
        whiteTracker.Update(Recognize(start), forceCalculate: true, playAsBlack: false);
        char[,] nf3 = MovePiece(start, 7, 6, 5, 5);
        Assert.True(ConfirmAfterDwell(whiteTracker, whiteClock, nf3, playAsBlack: false).IsWaitingForOpponent);
        TrackingUpdate rollbackWhiteKnight = ConfirmAfterDwell(whiteTracker, whiteClock, start, playAsBlack: false);
        Assert.False(rollbackWhiteKnight.WhiteToMove);
        Assert.True(rollbackWhiteKnight.IsWaitingForOpponent);
        Assert.False(rollbackWhiteKnight.ShouldCalculateMove);
    }

    [Fact]
    public void ConfirmedRawFenTrackingPreventsExtraBlurFrameAfterCaptureRepair()
    {
        // White bishop captures black pawn, but raw ONNX misreads the settled bishop as 'b' (wrong color).
        // Tracker repairs 'b' -> 'B' in StableFen while storing raw 'b' in _lastConfirmedRawFen.
        // After ResetPendingTransition (e.g. click/drag cancel), 3 identical blurry raw frames must confirm without +1 penalty.
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(clock, GameStateTracker.DefaultRequiredStableFrames, GameStateTracker.DefaultMinTransitionDwell);
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'B'), (3, 4, 'p'));
        char[,] rawCaptureMiscolored = Board((7, 4, 'K'), (0, 4, 'k'), (3, 4, 'b'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        TrackingUpdate repaired = ConfirmAfterDwell(tracker, clock, rawCaptureMiscolored, playAsBlack: false);
        Assert.Equal('B', repaired.Grid[3, 4]);

        tracker.ResetPendingTransition();
        BoardRecognitionResult blurrySameRaw = Recognize(rawCaptureMiscolored, meanConfidence: 0.90, minConfidence: 0.45);
        Assert.True(tracker.Update(blurrySameRaw, forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(blurrySameRaw, forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate thirdFrame = tracker.Update(blurrySameRaw, forceCalculate: false, playAsBlack: false);

        Assert.False(thirdFrame.IsDebounced);
        Assert.True(thirdFrame.IsUnchanged);
        Assert.Equal('B', thirdFrame.Grid[3, 4]);
    }

    [Fact]
    public void RapidModeConfirmsInTwoFramesWithDwellWhileFastBurstStillWaits()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.GetRequiredStableFrames(isBlitzMode: false),
            GameStateTracker.DefaultMinTransitionDwell);
        Assert.Equal(2, tracker.RequiredStableFrames);

        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] burstMove = Board((7, 4, 'K'), (0, 4, 'k'), (2, 0, 'r'), (7, 0, 'R'));
        char[,] rapidMove = Board((7, 4, 'K'), (0, 4, 'k'), (2, 0, 'r'), (5, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        // Two frames only 100ms apart (< 220ms dwell) must stay debounced even in Rapid mode.
        Assert.True(tracker.Update(Recognize(burstMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(tracker.Update(Recognize(burstMove), forceCalculate: false, playAsBlack: false).IsDebounced);

        // After dwell completes (>= 220ms), it settles cleanly.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate burstSettled = tracker.Update(Recognize(burstMove), forceCalculate: false, playAsBlack: false);
        Assert.False(burstSettled.IsDebounced);
        Assert.True(burstSettled.ShouldCalculateMove);

        // Normal Rapid ticks 450ms apart confirm in exactly 2 frames!
        Assert.True(tracker.Update(Recognize(rapidMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(450));
        TrackingUpdate secondRapid = tracker.Update(Recognize(rapidMove), forceCalculate: false, playAsBlack: false);
        Assert.False(secondRapid.IsDebounced);
        Assert.True(secondRapid.IsWaitingForOpponent);

        // Switching back to Blitz requires 3 frames.
        tracker.SetRequiredStableFrames(GameStateTracker.GetRequiredStableFrames(isBlitzMode: true));
        Assert.Equal(3, tracker.RequiredStableFrames);
        char[,] blitzMove = Board((7, 4, 'K'), (0, 4, 'k'), (4, 0, 'r'), (5, 0, 'R'));
        Assert.True(tracker.Update(Recognize(blitzMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.True(tracker.Update(Recognize(blitzMove), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        TrackingUpdate thirdBlitz = tracker.Update(Recognize(blitzMove), forceCalculate: false, playAsBlack: false);
        Assert.False(thirdBlitz.IsDebounced);
        Assert.True(thirdBlitz.ShouldCalculateMove);
    }

    [Fact]
    public void BlitzMinTransitionDwellConfirmsThirdFrameAt35MsIntervalsWithoutFourthTick()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.GetRequiredStableFrames(isBlitzMode: true),
            GameStateTracker.GetMinTransitionDwell(isBlitzMode: true));

        Assert.Equal(TimeSpan.FromMilliseconds(65), GameStateTracker.BlitzMinTransitionDwell);
        Assert.Equal(TimeSpan.FromMilliseconds(65), tracker.MinTransitionDwell);

        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'r'), (7, 0, 'R'));
        char[,] slideMid = Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'r'), (7, 0, 'R'));
        char[,] settled = Board((7, 4, 'K'), (0, 4, 'k'), (3, 0, 'r'), (7, 0, 'R'));

        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        // Two intermediate animation frames 35ms apart remain debounced (streak < 3 and dwell < 65ms).
        Assert.True(tracker.Update(Recognize(slideMid), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(35));
        Assert.True(tracker.Update(Recognize(slideMid), forceCalculate: false, playAsBlack: false).IsDebounced);

        // Settled move confirms directly on frame 3 at t+70ms (>= 65ms dwell) without a 4th tick.
        clock.Advance(TimeSpan.FromMilliseconds(35));
        Assert.True(tracker.Update(Recognize(settled), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(35));
        Assert.True(tracker.Update(Recognize(settled), forceCalculate: false, playAsBlack: false).IsDebounced);
        clock.Advance(TimeSpan.FromMilliseconds(35));
        TrackingUpdate thirdFrame = tracker.Update(Recognize(settled), forceCalculate: false, playAsBlack: false);

        Assert.False(thirdFrame.IsDebounced);
        Assert.True(thirdFrame.ShouldCalculateMove);
        Assert.Equal('r', thirdFrame.Grid[3, 0]);
        Assert.Equal('1', thirdFrame.Grid[1, 0]);
    }

    [Fact]
    public void LoggedKnightMaterializationIsDebouncedUntilFifthFrame()
    {
        AssertImpossibleMaterialGrowthWaitsForFifthFrame(
            "4R1k1/p1nb1pp1/1ppq3p/3p4/3P3Q/2PB3P/PP1N1PP1/6K1",
            "4n1k1/p2bNpp1/1ppq3p/3p4/3P3Q/2PB3P/PP1N1PP1/6K1",
            (0, 4, 'n'), (1, 4, 'N'), (1, 2, '1'));
    }

    [Fact]
    public void LoggedRookAndKnightMaterializationIsDebouncedUntilFifthFrame()
    {
        AssertImpossibleMaterialGrowthWaitsForFifthFrame(
            "6k1/p4pp1/1p2bn1p/2pp4/3P4/PqP2BNP/1P1Q1PPK/8",
            "6k1/p4pp1/1p2bn1p/3p4/3n4/PqPR1BNP/1P1Q1PPK/8",
            (4, 3, 'n'), (5, 3, 'R'), (3, 2, '1'));
    }

    [Theory]
    [InlineData('P', 6, 4, 4, 4, 3)]
    [InlineData('p', 1, 4, 3, 4, 3)]
    public void PawnGrowthWithDepartureIsDebouncedUntilFifthFrame(
        char pawn, int fromRow, int fromCol, int toRow, int toCol, int extraPawnCol)
    {
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (fromRow, fromCol, pawn));
        char[,] grown = Board(
            (7, 4, 'K'), (0, 4, 'k'),
            (toRow, toCol, pawn), (fromRow, extraPawnCol, pawn));

        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        for (int frame = 1; frame <= 4; frame++)
            Assert.True(tracker.Update(Recognize(grown), forceCalculate: false, playAsBlack: false).IsDebounced);

        TrackingUpdate fifth = tracker.Update(Recognize(grown), forceCalculate: false, playAsBlack: false);
        Assert.False(fifth.IsDebounced);
        Assert.Equal(pawn, fifth.Grid[toRow, toCol]);
        Assert.Equal(pawn, fifth.Grid[fromRow, extraPawnCol]);
    }

    [Fact]
    public void ForceCalculateBypassesImpossibleMaterialGrowthDebounce()
    {
        char[,] initial = BoardFromFen("4R1k1/p1nb1pp1/1ppq3p/3p4/3P3Q/2PB3P/PP1N1PP1/6K1");
        char[,] grown = BoardFromFen("4n1k1/p2bNpp1/1ppq3p/3p4/3P3Q/2PB3P/PP1N1PP1/6K1");
        var tracker = new GameStateTracker();
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: true);

        TrackingUpdate forced = tracker.Update(Recognize(grown), forceCalculate: true, playAsBlack: true);

        Assert.False(forced.IsDebounced);
        Assert.Equal('N', forced.Grid[1, 4]);
    }

    [Theory]
    [InlineData(true, 'P', 1, 0, 0, 0, 'Q')]
    [InlineData(false, 'P', 1, 0, 0, 0, 'Q')]
    [InlineData(true, 'p', 6, 7, 7, 7, 'q')]
    [InlineData(false, 'p', 6, 7, 7, 7, 'q')]
    public void PromotionFromPrePromotionRankConfirmsAtNormalFrameThreshold(
        bool isBlitz, char pawn, int fromRow, int fromCol, int toRow, int toCol, char promoted)
    {
        var tracker = new GameStateTracker(
            requiredStableFrames: GameStateTracker.GetRequiredStableFrames(isBlitz));
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (fromRow, fromCol, pawn));
        char[,] rawPromotion = Board((7, 4, 'K'), (0, 4, 'k'), (toRow, toCol, promoted));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        TrackingUpdate update = null!;
        for (int frame = 1; frame <= tracker.RequiredStableFrames; frame++)
        {
            update = tracker.Update(Recognize(rawPromotion), forceCalculate: false, playAsBlack: false);
            Assert.Equal(frame < tracker.RequiredStableFrames, update.IsDebounced);
        }

        Assert.Equal(promoted, update.Grid[toRow, toCol]);
        Assert.Equal('1', update.Grid[fromRow, fromCol]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void TwoHalfMovePromotionWithPrePromotionPawnUsesNormalFrameThreshold(bool isBlitz, bool whitePromotes)
    {
        var tracker = new GameStateTracker(
            requiredStableFrames: GameStateTracker.GetRequiredStableFrames(isBlitz));
        char[,] initial = whitePromotes
            ? Board((7, 4, 'K'), (0, 4, 'k'), (1, 0, 'P'), (0, 7, 'r'))
            : Board((7, 4, 'K'), (0, 4, 'k'), (6, 0, 'p'), (7, 7, 'R'));
        char[,] promotedAndReply = whitePromotes
            ? Board((7, 4, 'K'), (0, 4, 'k'), (0, 0, 'N'), (1, 7, 'r'))
            : Board((7, 4, 'K'), (0, 4, 'k'), (7, 0, 'n'), (6, 7, 'R'));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        TrackingUpdate update = null!;
        for (int frame = 1; frame <= tracker.RequiredStableFrames; frame++)
        {
            update = tracker.Update(Recognize(promotedAndReply), forceCalculate: false, playAsBlack: false);
            Assert.Equal(frame < tracker.RequiredStableFrames, update.IsDebounced);
        }

        Assert.Equal(whitePromotes ? 'N' : 'n', update.Grid[whitePromotes ? 0 : 7, 0]);
        Assert.Equal(whitePromotes ? 'r' : 'R', update.Grid[whitePromotes ? 1 : 6, 7]);
    }

    [Fact]
    public void LegalOneDepartureTwoArrivalsTransitionIsNotBlocked()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (5, 5, 'N'), (4, 6, 'b'));
        char[,] afterNf3E5AndBg4F3 = Board((7, 4, 'K'), (0, 4, 'k'), (3, 4, 'N'), (5, 5, 'b'));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        Assert.True(tracker.Update(Recognize(afterNf3E5AndBg4F3), forceCalculate: false, playAsBlack: false).IsDebounced);
        Assert.True(tracker.Update(Recognize(afterNf3E5AndBg4F3), forceCalculate: false, playAsBlack: false).IsDebounced);
        TrackingUpdate third = tracker.Update(Recognize(afterNf3E5AndBg4F3), forceCalculate: false, playAsBlack: false);

        Assert.False(third.IsDebounced);
        Assert.Equal('N', third.Grid[3, 4]);
        Assert.Equal('b', third.Grid[5, 5]);
        Assert.Equal('1', third.Grid[4, 6]);
    }

    [Fact]
    public void HighConfidenceSameColorCorrectionUnlocksOnFifthFrame()
    {
        var tracker = new GameStateTracker();
        char[,] phantomRook = BoardFromFen("6k1/p4pp1/1p2bn1p/3p4/3R4/PqP2BNP/1P1Q1PPK/8");
        char[,] correctedPawn = BoardFromFen("6k1/p4pp1/1p2bn1p/3p4/3P4/PqP2BNP/1P1Q1PPK/8");
        tracker.Update(Recognize(phantomRook), forceCalculate: true, playAsBlack: true);

        Assert.True(tracker.Update(Recognize(correctedPawn), forceCalculate: false, playAsBlack: true).IsDebounced);
        Assert.True(tracker.Update(Recognize(correctedPawn), forceCalculate: false, playAsBlack: true).IsDebounced);
        TrackingUpdate third = tracker.Update(Recognize(correctedPawn), forceCalculate: false, playAsBlack: true);
        TrackingUpdate fourth = tracker.Update(Recognize(correctedPawn), forceCalculate: false, playAsBlack: true);
        Assert.True(third.IsUnchanged);
        Assert.True(fourth.IsUnchanged);
        Assert.Equal('R', third.Grid[4, 3]);
        Assert.Equal('R', fourth.Grid[4, 3]);

        TrackingUpdate fifth = tracker.Update(Recognize(correctedPawn), forceCalculate: false, playAsBlack: true);
        Assert.False(fifth.IsDebounced);
        Assert.False(fifth.IsUnchanged);
        Assert.Equal('P', fifth.Grid[4, 3]);
    }

    [Fact]
    public void SameColorLockNeverReplacesNonKingWithKing()
    {
        var tracker = new GameStateTracker();
        char[,] initial = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'R'));
        char[,] extraKing = Board((7, 4, 'K'), (0, 4, 'k'), (4, 3, 'K'));
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);

        for (int frame = 1; frame <= 4; frame++)
            tracker.Update(Recognize(extraKing), forceCalculate: false, playAsBlack: false);
        TrackingUpdate fifth = tracker.Update(Recognize(extraKing), forceCalculate: false, playAsBlack: false);

        Assert.True(fifth.IsUnchanged);
        Assert.Equal('R', fifth.Grid[4, 3]);
    }

    [Theory]
    [InlineData(0.89, -2.0)]
    [InlineData(0.95, 0.46)]
    public void SameColorLockRequiresOnnxScoreAndMargin(double newScore, double oldScore)
    {
        var tracker = new GameStateTracker();
        char[,] phantomRook = BoardFromFen("6k1/p4pp1/1p2bn1p/3p4/3R4/PqP2BNP/1P1Q1PPK/8");
        char[,] correctedPawn = BoardFromFen("6k1/p4pp1/1p2bn1p/3p4/3P4/PqP2BNP/1P1Q1PPK/8");
        tracker.Update(Recognize(phantomRook), forceCalculate: true, playAsBlack: true);
        BoardRecognitionResult recognition = Recognize(correctedPawn);
        recognition.ClassScores[4, 3, (int)PieceClass.WhitePawn] = newScore;
        recognition.ClassScores[4, 3, (int)PieceClass.WhiteRook] = oldScore;

        for (int frame = 1; frame <= 4; frame++)
            tracker.Update(recognition, forceCalculate: false, playAsBlack: true);
        TrackingUpdate fifth = tracker.Update(recognition, forceCalculate: false, playAsBlack: true);

        Assert.True(fifth.IsUnchanged);
        Assert.Equal('R', fifth.Grid[4, 3]);
    }

    [Fact]
    public void PromotionModalWithObscuredKingDoesNotFabricatePhantomKingOrCorruptHistory()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.GetRequiredStableFrames(isBlitzMode: true),
            GameStateTracker.GetMinTransitionDwell(isBlitzMode: true));
        var history = new GameHistorySession();

        // Pre-promotion position: White K on e6 (2,4), P on e7 (1,4); Black k on h8 (0,7).
        char[,] prePromo = Board((2, 4, 'K'), (1, 4, 'P'), (0, 7, 'k'));
        char[,] blackReply = Board((2, 4, 'K'), (1, 4, 'P'), (0, 6, 'k'));
        TrackingUpdate init = tracker.Update(Recognize(prePromo), forceCalculate: true, playAsBlack: false);
        history.Update($"{init.StableFen} b - - 0 1");
        TrackingUpdate afterReply = ConfirmAfterDwell(tracker, clock, blackReply, playAsBlack: false);
        history.Update(MainWindow.BuildFullFen(afterReply, playAsBlack: false));
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(history.Current!.ToFen())));
        int historyGenBeforeModal = history.Generation;

        // Promotion picker modal opens over e8..e5, obscuring White King on e6 and showing Q/R/N icons.
        char[,] modalFrame = Board((0, 4, 'Q'), (1, 4, 'R'), (3, 4, 'N'), (0, 6, 'k'));
        BoardRecognitionResult modalRecognition = Recognize(modalFrame);
        modalRecognition.ClassScores[1, 4, (int)PieceClass.WhiteKing] = 0.35;
        modalRecognition.ClassScores[0, 4, (int)PieceClass.WhiteKing] = 0.25;

        for (int frame = 1; frame <= tracker.RequiredStableFrames + 2; frame++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(40));
            TrackingUpdate modalUpdate = tracker.Update(modalRecognition, forceCalculate: false, playAsBlack: false);
            if (frame == tracker.RequiredStableFrames + 2)
                Assert.False(modalUpdate.IsDebounced);
            if (!modalUpdate.IsDebounced)
            {
                // Must NOT fabricate a phantom White King on R/P/Q/N when king disappeared during modal.
                Assert.False(modalUpdate.IsValid);
                Assert.Equal(0, modalUpdate.WhiteKings);
                Assert.Equal(1, modalUpdate.BlackKings);
            }
            Assert.False(modalUpdate.ShouldCalculateMove);
        }

        // Modal closes after player picks Queen on e8; king on e6 is visible again.
        char[,] promoted = Board((2, 4, 'K'), (0, 4, 'Q'), (0, 6, 'k'));
        clock.Advance(TimeSpan.FromMilliseconds(40));
        TrackingUpdate settled = ConfirmAfterDwell(tracker, clock, promoted, playAsBlack: false, intervalMs: 40);

        Assert.False(settled.IsDebounced);
        Assert.True(settled.IsValid);
        Assert.False(settled.IsIllegalPosition);
        Assert.Equal('Q', settled.Grid[0, 4]);
        Assert.Equal('K', settled.Grid[2, 4]);

        string promotedFen = MainWindow.BuildFullFen(settled, playAsBlack: false);
        history.Update(promotedFen);
        Assert.Equal(historyGenBeforeModal, history.Generation);
        Assert.Contains("e7e8q", history.Moves);
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(promotedFen)));
    }

    [Fact]
    public void PartialPromotionPickerCannotCommitAnExtraQueenBesideAnUnconsumedPawn()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new GameStateTracker(clock);
        var history = new GameHistorySession();
        char[,] initial = Board((7, 6, 'K'), (1, 0, 'P'), (1, 7, 'k'));
        TrackingUpdate first = tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: false);
        history.Update(MainWindow.BuildFullFen(first, playAsBlack: false));
        int generation = history.Generation;
        char[,] picker = (char[,])initial.Clone();
        picker[0, 0] = 'Q';
        for (int frame = 1; frame <= tracker.RequiredStableFrames + 4; frame++)
        {
            TrackingUpdate update = tracker.Update(Recognize(picker), forceCalculate: false, playAsBlack: false);
            Assert.True(update.IsDebounced || update.IsIllegalPosition || update.IsUnchanged);
            Assert.True(tracker.HasPendingTransition);
        }

        char[,] promoted = MovePiece(initial, 1, 0, 0, 0);
        promoted[0, 0] = 'N';
        TrackingUpdate selected = ConfirmAfterDwell(tracker, clock, promoted, playAsBlack: false);
        Assert.True(selected.IsValid);
        Assert.False(selected.IsIllegalPosition);
        history.Update(MainWindow.BuildFullFen(selected, playAsBlack: false));
        Assert.Equal(generation, history.Generation);
        Assert.Equal(new[] { "a7a8n" }, history.Moves);
    }

    [Fact]
    public void PromotionModalWithFourIconsAndVisibleKingsIsDebouncedUntilSelectionCompletes()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.GetRequiredStableFrames(isBlitzMode: true),
            GameStateTracker.GetMinTransitionDwell(isBlitzMode: true));
        var history = new GameHistorySession();

        // Endgame: White K on g1 (7,6), P on a7 (1,0); Black k on g7 (1,6).
        char[,] prePromo = Board((7, 6, 'K'), (1, 0, 'P'), (1, 6, 'k'));
        char[,] blackMoved = Board((7, 6, 'K'), (1, 0, 'P'), (1, 7, 'k'));
        TrackingUpdate init = tracker.Update(Recognize(prePromo), forceCalculate: true, playAsBlack: false);
        history.Update($"{init.StableFen} b - - 0 1");
        TrackingUpdate afterBlack = ConfirmAfterDwell(tracker, clock, blackMoved, playAsBlack: false);
        history.Update(MainWindow.BuildFullFen(afterBlack, playAsBlack: false));
        int genBefore = history.Generation;

        // Promotion picker draws Q/R/B/N over a8..a5 while a7 pawn visually transitions.
        char[,] modalFourIcons = Board((7, 6, 'K'), (0, 0, 'Q'), (1, 0, 'R'), (2, 0, 'B'), (3, 0, 'N'), (1, 7, 'k'));
        for (int frame = 1; frame <= 6; frame++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(40));
            TrackingUpdate modalUpdate = tracker.Update(Recognize(modalFourIcons), forceCalculate: false, playAsBlack: false);
            // Frames stay either debounced, unchanged (pure arrivals suppressed), or rejected as illegal (never accepted).
            Assert.True(
                modalUpdate.IsDebounced || modalUpdate.IsUnchanged || modalUpdate.IsIllegalPosition,
                $"Four-icon promotion modal frame {frame} must not be accepted as a legal move.");
            Assert.False(modalUpdate.ShouldCalculateMove);
        }

        // Player chooses Queen on a8 -> confirms cleanly and preserves hist=moves.
        char[,] promoted = Board((7, 6, 'K'), (0, 0, 'Q'), (1, 7, 'k'));
        clock.Advance(TimeSpan.FromMilliseconds(40));
        TrackingUpdate settled = ConfirmAfterDwell(tracker, clock, promoted, playAsBlack: false, intervalMs: 40);

        Assert.True(settled.IsValid);
        Assert.False(settled.IsIllegalPosition);
        string promotedFen = MainWindow.BuildFullFen(settled, playAsBlack: false);
        history.Update(promotedFen);
        Assert.Equal(genBefore, history.Generation);
        Assert.Contains("a7a8q", history.Moves);
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(promotedFen)));
    }

    private static void AssertImpossibleMaterialGrowthWaitsForFifthFrame(
        string initialFen,
        string grownFen,
        params (int Row, int Col, char Piece)[] expected)
    {
        var tracker = new GameStateTracker();
        char[,] initial = BoardFromFen(initialFen);
        char[,] grown = BoardFromFen(grownFen);
        tracker.Update(Recognize(initial), forceCalculate: true, playAsBlack: true);

        for (int frame = 1; frame <= 4; frame++)
        {
            TrackingUpdate debounced = tracker.Update(Recognize(grown), forceCalculate: false, playAsBlack: true);
            Assert.True(debounced.IsDebounced, $"Frame {frame} should remain debounced.");
        }

        TrackingUpdate fifth = tracker.Update(Recognize(grown), forceCalculate: false, playAsBlack: true);
        Assert.False(fifth.IsDebounced);
        foreach (var piece in expected)
            Assert.Equal(piece.Piece, fifth.Grid[piece.Row, piece.Col]);
    }

    private static char[,] BoardFromFen(string fen)
    {
        var grid = new char[8, 8];
        string[] rows = fen.Split('/');
        Assert.Equal(8, rows.Length);
        for (int row = 0; row < 8; row++)
        {
            int col = 0;
            foreach (char symbol in rows[row])
            {
                if (char.IsDigit(symbol))
                {
                    int emptyCount = symbol - '0';
                    for (int i = 0; i < emptyCount; i++)
                        grid[row, col++] = '1';
                }
                else
                {
                    grid[row, col++] = symbol;
                }
            }
            Assert.Equal(8, col);
        }
        return grid;
    }

    private static char[,] StartBoard()
    {
        string[] rows =
        {
            "rnbqkbnr",
            "pppppppp",
            "11111111",
            "11111111",
            "11111111",
            "11111111",
            "PPPPPPPP",
            "RNBQKBNR"
        };
        var grid = new char[8, 8];
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                grid[r, c] = rows[r][c];
        return grid;
    }

    private static char[,] MovePiece(char[,] source, int fromRow, int fromCol, int toRow, int toCol)
    {
        var copy = (char[,])source.Clone();
        copy[toRow, toCol] = copy[fromRow, fromCol];
        copy[fromRow, fromCol] = '1';
        return copy;
    }

    private static TrackingUpdate ConfirmAfterDwell(
        GameStateTracker tracker,
        TestTimeProvider clock,
        char[,] grid,
        bool playAsBlack,
        int frames = GameStateTracker.DefaultRequiredStableFrames,
        int intervalMs = 120)
    {
        TrackingUpdate latest = null!;
        for (int i = 0; i < frames; i++)
        {
            latest = tracker.Update(Recognize(grid), forceCalculate: false, playAsBlack: playAsBlack);
            if (i + 1 < frames)
                clock.Advance(TimeSpan.FromMilliseconds(intervalMs));
        }

        return latest;
    }

    private static BoardRecognitionResult Recognize(
        char[,] grid,
        double meanConfidence = 1.0,
        double minConfidence = 1.0)
    {
        var scores = new double[8, 8, 13];
        var confidences = new double[8, 8];
        for (int row = 0; row < 8; row++)
        {
            for (int col = 0; col < 8; col++)
            {
                for (int pieceClass = 0; pieceClass < 13; pieceClass++)
                    scores[row, col, pieceClass] = -2.0;
                scores[row, col, (int)ToPieceClass(grid[row, col])] = 1.0;
                confidences[row, col] = grid[row, col] == '1' ? 0.0 : 1.0;
            }
        }
        return new BoardRecognitionResult(grid, scores, confidences, GameStateTracker.GridToFen(grid), meanConfidence, minConfidence);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public TestTimeProvider(DateTimeOffset start) => _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private static char[,] Board(params (int Row, int Col, char Piece)[] pieces)
    {
        var grid = new char[8, 8];
        for (int row = 0; row < 8; row++)
            for (int col = 0; col < 8; col++)
                grid[row, col] = '1';
        foreach (var piece in pieces)
            grid[piece.Row, piece.Col] = piece.Piece;
        return grid;
    }

    private static int Count(char[,] grid, char piece)
    {
        int count = 0;
        foreach (char cell in grid)
            if (cell == piece) count++;
        return count;
    }

    private static PieceClass ToPieceClass(char piece) => piece switch
    {
        'P' => PieceClass.WhitePawn, 'N' => PieceClass.WhiteKnight, 'B' => PieceClass.WhiteBishop,
        'R' => PieceClass.WhiteRook, 'Q' => PieceClass.WhiteQueen, 'K' => PieceClass.WhiteKing,
        'p' => PieceClass.BlackPawn, 'n' => PieceClass.BlackKnight, 'b' => PieceClass.BlackBishop,
        'r' => PieceClass.BlackRook, 'q' => PieceClass.BlackQueen, 'k' => PieceClass.BlackKing,
        _ => PieceClass.Empty
    };
}
