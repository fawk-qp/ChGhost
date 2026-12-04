using System.Drawing;
using System.Drawing.Imaging;
using ChGhost.Core.Models;
using ChGhost.Core.Vision;

namespace ChGhost.Tests;

public sealed class BoardFrameChangeDetectorTests
{
    [Theory]
    [InlineData(PixelFormat.Format24bppRgb)]
    [InlineData(PixelFormat.Format32bppArgb)]
    public void StaticConfirmedBoardSkipsRecognizerAcrossPixelFormats(PixelFormat format)
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap board = CreateCheckerboardBitmap(256, format);
        BoardRecognitionResult confirmed = CreateDummyResult("start");

        BoardFrameCheckResult first = detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, first.Outcome);

        detector.CommitConfirmedFrame(confirmed, boardVisible: true, minConfidenceThreshold: 0.72);

        BoardFrameCheckResult second = detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        Assert.Equal(BoardFrameCheckOutcome.SkipStaticConfirmed, second.Outcome);
        Assert.Same(confirmed, second.ReusedResult);
    }

    [Fact]
    public void SubpixelCompressionNoiseWithinThresholdStillSkipsWhilePieceMoveTriggersRecognition()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap board = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);
        BoardRecognitionResult confirmed = CreateDummyResult("start");

        detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(confirmed, boardVisible: true, minConfidenceThreshold: 0.72);

        // Apply sparse <= 0.5 MAD jitter inside a square (simulating stream compression noise).
        using (Bitmap noisy = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb))
        {
            using (Graphics g = Graphics.FromImage(noisy))
            using (var brush = new SolidBrush(Color.FromArgb(236, 236, 236)))
            {
                g.FillRectangle(brush, 0, 0, 32, 16); // half of tile (0,0) shifts by +1 (~0.5 MAD <= 0.58)
            }

            BoardFrameCheckResult jitterCheck = detector.Inspect(noisy, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
            Assert.Equal(BoardFrameCheckOutcome.SkipStaticConfirmed, jitterCheck.Outcome);
        }

        // Draw a piece-sized patch inside square (4, 4) -> must trigger recognition immediately.
        using (Graphics g = Graphics.FromImage(board))
        using (var brush = new SolidBrush(Color.FromArgb(20, 200, 20)))
        {
            g.FillRectangle(brush, 4 * 32 + 6, 4 * 32 + 6, 20, 20);
        }

        BoardFrameCheckResult moved = detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        Assert.Equal(BoardFrameCheckOutcome.RunRecognizer, moved.Outcome);
    }

    [Fact]
    public void GradualDriftFromConfirmedBaselineEventuallyTriggersRecognition()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap baseline = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb, delta: 0);
        detector.Inspect(baseline, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(CreateDummyResult("start"), boardVisible: true, minConfidenceThreshold: 0.72);

        // Sub-threshold drift (~0.5 MAD on one half-tile) stays skipped relative to confirmed baseline.
        using (Bitmap slightDrift = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb, delta: 0))
        {
            using (Graphics g = Graphics.FromImage(slightDrift))
            using (var brush = new SolidBrush(Color.FromArgb(234, 234, 234)))
            {
                g.FillRectangle(brush, 0, 0, 32, 16);
            }
            Assert.Equal(
                BoardFrameCheckOutcome.SkipStaticConfirmed,
                detector.Inspect(slightDrift, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
        }

        // Larger drift (2.0 MAD) triggers recognition against the fixed baseline.
        using Bitmap largerDrift = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb, delta: 2);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(largerDrift, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
    }

    [Fact]
    public void DoesNotSkipWhenBaselineHadHiddenBoardOrLowConfidence()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap board = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);

        detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(CreateDummyResult("hidden"), boardVisible: false, minConfidenceThreshold: 0.72);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);

        detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(CreateDummyResult("blurry", meanConfidence: 0.65), boardVisible: true, minConfidenceThreshold: 0.72);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
    }

    [Fact]
    public void ResetConfirmedPreventsStaticSkipUntilNextCommitAndRetryGateGuardsUnfinishedSearch()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap board = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);
        BoardRecognitionResult confirmed = CreateDummyResult("start");

        detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(confirmed, boardVisible: true);
        Assert.Equal(
            BoardFrameCheckOutcome.SkipStaticConfirmed,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);

        // Simulates engine failure/early exit: ResetConfirmed forces RunRecognizer on next identical tick.
        detector.ResetConfirmed();
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);

        // Subsequent successful commit restores static skip.
        detector.CommitConfirmedFrame(confirmed, boardVisible: true);
        Assert.Equal(
            BoardFrameCheckOutcome.SkipStaticConfirmed,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);

        Assert.False(MainWindow.ShouldSkipStaticConfirmedFrame(BoardFrameCheckOutcome.SkipStaticConfirmed, "fen", needsMoveRecalculation: true));
        Assert.True(MainWindow.ShouldSkipStaticConfirmedFrame(BoardFrameCheckOutcome.SkipStaticConfirmed, "fen", needsMoveRecalculation: false));

        Assert.True(MainWindow.ShouldRecalculateUnchangedPosition(recoveryJustCompleted: false, needsMoveRecalculation: true, isWaitingForOpponent: false, lastBestMove: ""));
        Assert.False(MainWindow.ShouldRecalculateUnchangedPosition(recoveryJustCompleted: false, needsMoveRecalculation: true, isWaitingForOpponent: false, lastBestMove: "e2e4"));
        Assert.False(MainWindow.ShouldRecalculateUnchangedPosition(recoveryJustCompleted: false, needsMoveRecalculation: true, isWaitingForOpponent: true, lastBestMove: ""));
    }

    [Fact]
    public void PendingTransitionReusesCrispPendingFrameAndRejectsBlurryPendingFrame()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap startBoard = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);
        using Bitmap movedBoard = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);
        using (Graphics g = Graphics.FromImage(movedBoard))
        using (var brush = new SolidBrush(Color.FromArgb(240, 40, 40)))
        {
            g.FillRectangle(brush, 4 * 32 + 4, 4 * 32 + 4, 24, 24);
        }

        detector.Inspect(startBoard, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(CreateDummyResult("start"), boardVisible: true);

        // First frame of move with crisp confidence -> stored as reusable pending frame.
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(movedBoard, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
        BoardRecognitionResult pendingResult = CreateDummyResult("moved", meanConfidence: 0.95, minConfidence: 0.85);
        detector.CommitPendingFrame(pendingResult, boardVisible: true);

        BoardFrameCheckResult secondPending = detector.Inspect(movedBoard, playAsBlack: false, hasPendingTransition: true, forceRecognize: false);
        Assert.Equal(BoardFrameCheckOutcome.ReusePending, secondPending.Outcome);
        Assert.Same(pendingResult, secondPending.ReusedResult);

        // Blurry pending frame must NOT be cached for reuse.
        detector.CommitPendingFrame(CreateDummyResult("blurry", meanConfidence: 0.75, minConfidence: 0.45), boardVisible: true);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(movedBoard, playAsBlack: false, hasPendingTransition: true, forceRecognize: false).Outcome);
    }

    [Fact]
    public void SideOrSizeChangeOrForceRecognizeInvalidatesSkip()
    {
        var detector = new BoardFrameChangeDetector();
        using Bitmap board256 = CreateCheckerboardBitmap(256, PixelFormat.Format24bppRgb);
        using Bitmap board288 = CreateCheckerboardBitmap(288, PixelFormat.Format24bppRgb);

        detector.Inspect(board256, playAsBlack: false, hasPendingTransition: false, forceRecognize: false);
        detector.CommitConfirmedFrame(CreateDummyResult("start"), boardVisible: true);

        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board256, playAsBlack: true, hasPendingTransition: false, forceRecognize: false).Outcome);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board288, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board256, playAsBlack: false, hasPendingTransition: false, forceRecognize: true).Outcome);
    }

    [Fact]
    public void PaddedStride24bppBitmapSkipsWhenStaticAndDetectsChange()
    {
        var detector = new BoardFrameChangeDetector();
        // Width 251 * 3 = 753 bytes -> GDI+ pads Stride to 756 bytes.
        using Bitmap board = CreateCheckerboardBitmap(251, PixelFormat.Format24bppRgb);

        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
        detector.CommitConfirmedFrame(CreateDummyResult("start"), boardVisible: true);

        Assert.Equal(
            BoardFrameCheckOutcome.SkipStaticConfirmed,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);

        using (Graphics g = Graphics.FromImage(board))
        using (var brush = new SolidBrush(Color.FromArgb(10, 220, 40)))
        {
            g.FillRectangle(brush, 7 * 31 + 4, 7 * 31 + 4, 20, 20);
        }

        Assert.Equal(
            BoardFrameCheckOutcome.RunRecognizer,
            detector.Inspect(board, playAsBlack: false, hasPendingTransition: false, forceRecognize: false).Outcome);
    }

    private static Bitmap CreateCheckerboardBitmap(int size, PixelFormat format, int delta = 0)
    {
        var bmp = new Bitmap(size, size, format);
        using Graphics g = Graphics.FromImage(bmp);
        int tile = size / 8;
        int light = Math.Clamp(235 + delta, 0, 255);
        int dark = Math.Clamp(60 + delta, 0, 255);
        for (int sr = 0; sr < 8; sr++)
        for (int sc = 0; sc < 8; sc++)
        {
            int c = ((sr + sc) & 1) == 0 ? light : dark;
            using var brush = new SolidBrush(Color.FromArgb(c, c, c));
            g.FillRectangle(brush, sc * tile, sr * tile, tile, tile);
        }
        return bmp;
    }

    private static BoardRecognitionResult CreateDummyResult(
        string fen,
        double meanConfidence = 1.0,
        double minConfidence = 1.0) =>
        new(new char[8, 8], new double[8, 8, 13], new double[8, 8], fen, meanConfidence, minConfidence);
}
