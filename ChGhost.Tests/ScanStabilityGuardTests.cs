using ChGhost.Core.Tracking;

namespace ChGhost.Tests;

public class ScanStabilityGuardTests
{
    [Fact]
    public void OcclusionRecovery_Enforces250MsCooldownAndSingleOnnxInvalidation()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);

        ScanGateAction occluded1 = guard.BeginScanCheck(isOccludedNow: true);
        Assert.True(occluded1.ShouldSkipCapture);
        Assert.True(occluded1.JustEnteredOcclusion);

        ScanGateAction occluded2 = guard.BeginScanCheck(isOccludedNow: true);
        Assert.True(occluded2.ShouldSkipCapture);
        Assert.False(occluded2.JustEnteredOcclusion);

        ScanGateAction uncoveredAt0Ms = guard.BeginScanCheck(isOccludedNow: false);
        Assert.True(uncoveredAt0Ms.ShouldSkipCapture);
        Assert.True(uncoveredAt0Ms.ExitedOcclusion);
        Assert.True(uncoveredAt0Ms.InRecoveryCooldown);
        Assert.False(uncoveredAt0Ms.ShouldInvalidateOnnxCache);

        clock.Advance(TimeSpan.FromMilliseconds(249));
        ScanGateAction uncoveredAt249Ms = guard.BeginScanCheck(isOccludedNow: false);
        Assert.True(uncoveredAt249Ms.ShouldSkipCapture);
        Assert.True(uncoveredAt249Ms.InRecoveryCooldown);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        ScanGateAction uncoveredAt250Ms = guard.BeginScanCheck(isOccludedNow: false);
        Assert.False(uncoveredAt250Ms.ShouldSkipCapture);
        Assert.False(uncoveredAt250Ms.InRecoveryCooldown);
        Assert.True(uncoveredAt250Ms.ShouldInvalidateOnnxCache);

        Assert.True(guard.ConsumeForceFullRefresh());
        Assert.False(guard.ConsumeForceFullRefresh());
    }

    [Fact]
    public void OcclusionRecovery_RequiresTwoIdenticalValidFramesBeforePublishing()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);

        guard.BeginScanCheck(isOccludedNow: true);
        guard.BeginScanCheck(isOccludedNow: false);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        ScanGateAction gate = guard.BeginScanCheck(isOccludedNow: false);
        Assert.False(gate.ShouldSkipCapture);

        const string fenA = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR";
        const string fenB = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR";

        // Invalid king count or low confidence resets confirmation.
        Assert.True(guard.EvaluateRecoveryFrame(fenA, hasValidKings: false, hasSufficientConfidence: true).IsSettling);

        // First valid frame (A) -> settling.
        RecoveryFrameDecision firstA = guard.EvaluateRecoveryFrame(fenA, hasValidKings: true, hasSufficientConfidence: true);
        Assert.True(firstA.IsSettling);
        Assert.False(firstA.RecoveryJustCompleted);

        // Different frame (B) resets streak to 1 for B -> still settling.
        RecoveryFrameDecision firstB = guard.EvaluateRecoveryFrame(fenB, hasValidKings: true, hasSufficientConfidence: true);
        Assert.True(firstB.IsSettling);
        Assert.False(firstB.RecoveryJustCompleted);

        // Second consecutive identical valid frame (B) -> recovery completes and publishes.
        RecoveryFrameDecision secondB = guard.EvaluateRecoveryFrame(fenB, hasValidKings: true, hasSufficientConfidence: true);
        Assert.False(secondB.IsSettling);
        Assert.True(secondB.RecoveryJustCompleted);

        // Subsequent frames publish immediately until next occlusion.
        RecoveryFrameDecision steady = guard.EvaluateRecoveryFrame(fenB, hasValidKings: true, hasSufficientConfidence: true);
        Assert.False(steady.IsSettling);
        Assert.False(steady.RecoveryJustCompleted);
    }

    [Fact]
    public void AutoFlip_RequiresTwoConsecutiveHighConfidenceConfirmingFrames()
    {
        var guard = new ScanStabilityGuard();

        // Low-confidence flip attempt is ignored.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: false));

        // Single opposite-side frame does NOT flip yet.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));

        // Interrupted by null resets streak.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: null, currentPlayAsBlack: false, hasSufficientConfidence: true));
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));

        // Second consecutive opposite-side frame with high confidence confirms Auto-flip.
        Assert.True(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));
    }

    [Fact]
    public void OcclusionRecovery_AlternatingFensNeverConfirmWithinCooldownWindow()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);

        guard.BeginScanCheck(isOccludedNow: true);
        guard.BeginScanCheck(isOccludedNow: false);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        ScanGateAction gate = guard.BeginScanCheck(isOccludedNow: false);
        Assert.False(gate.ShouldSkipCapture);

        const string fenA = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR";
        const string fenB = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR";

        // Alternating FENs reset the 2-frame confirmation streak (ends on fenA).
        for (int i = 0; i < 3; i++)
        {
            string fen = (i % 2 == 0) ? fenA : fenB;
            RecoveryFrameDecision decision = guard.EvaluateRecoveryFrame(
                fen, hasValidKings: true, hasSufficientConfidence: true);
            Assert.True(decision.IsSettling);
            Assert.False(decision.RecoveryJustCompleted);
        }

        // Two identical frames finally publish.
        Assert.True(guard.EvaluateRecoveryFrame(fenB, hasValidKings: true, hasSufficientConfidence: true).IsSettling);
        RecoveryFrameDecision completed = guard.EvaluateRecoveryFrame(
            fenB, hasValidKings: true, hasSufficientConfidence: true);
        Assert.False(completed.IsSettling);
        Assert.True(completed.RecoveryJustCompleted);
    }

    [Fact]
    public void AutoFlip_MidStreakFailureResetsPendingFlipCount()
    {
        var guard = new ScanStabilityGuard();

        // First opposite-side frame -> streak 1, no flip.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));

        // Frame matching current side on second step resets the streak.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: false, currentPlayAsBlack: false, hasSufficientConfidence: true));
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));

        // Low-confidence frame also resets the streak.
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: false));
        Assert.False(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));

        // Only the second consecutive high-confidence opposite frame flips.
        Assert.True(guard.EvaluateAutoFlip(detectedSide: true, currentPlayAsBlack: false, hasSufficientConfidence: true));
    }

    [Fact]
    public void ConfidenceGate_TriggersWarningOnlyAfterConsecutiveLowConfidenceFrames()
    {
        var guard = new ScanStabilityGuard();

        ConfidenceDecision c1 = guard.EvaluateConfidence(0.65, isBoardVisible: true);
        Assert.True(c1.IsLowConfidence);
        Assert.False(c1.ShowStyleWarning);

        ConfidenceDecision c2 = guard.EvaluateConfidence(0.71, isBoardVisible: true);
        Assert.True(c2.IsLowConfidence);
        Assert.False(c2.ShowStyleWarning);

        ConfidenceDecision c3 = guard.EvaluateConfidence(0.50, isBoardVisible: true);
        Assert.True(c3.IsLowConfidence);
        Assert.True(c3.ShowStyleWarning);
        Assert.Equal(3, c3.ConsecutiveLowCount);

        ConfidenceDecision recovered = guard.EvaluateConfidence(0.92, isBoardVisible: true);
        Assert.False(recovered.IsLowConfidence);
        Assert.False(recovered.ShowStyleWarning);
        Assert.Equal(0, recovered.ConsecutiveLowCount);
    }

    [Fact]
    public void InvalidPositionGrace_SuppressesWithinWindowAndShowsAfterExpiration()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);

        // Before any valid position has been seen, invalid frames report immediately.
        Assert.False(guard.HasValidPosition);
        Assert.False(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);

        guard.ReportValidPosition();
        Assert.True(guard.HasValidPosition);

        // First invalid frame starts the grace window (~700ms) and suppresses the HUD/overlay glitch.
        InvalidPositionDecision t0 = guard.EvaluateInvalidPositionGrace();
        Assert.True(t0.ShouldSuppressError);
        Assert.Equal(TimeSpan.Zero, t0.GraceElapsed);

        clock.Advance(TimeSpan.FromMilliseconds(350));
        InvalidPositionDecision t350 = guard.EvaluateInvalidPositionGrace();
        Assert.True(t350.ShouldSuppressError);
        Assert.Equal(TimeSpan.FromMilliseconds(350), t350.GraceElapsed);

        clock.Advance(TimeSpan.FromMilliseconds(349));
        InvalidPositionDecision t699 = guard.EvaluateInvalidPositionGrace();
        Assert.True(t699.ShouldSuppressError);

        // At >= 700ms the error is genuinely persistent and surfaces.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        InvalidPositionDecision t700 = guard.EvaluateInvalidPositionGrace();
        Assert.False(t700.ShouldSuppressError);
        Assert.Equal(TimeSpan.FromMilliseconds(700), t700.GraceElapsed);
    }

    [Fact]
    public void InvalidPositionGrace_ValidFrameImmediatelyResetsTimer()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);
        guard.ReportValidPosition();

        // Enter grace and advance 500ms.
        Assert.True(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);

        // Valid frame returns -> grace counter resets immediately.
        guard.ReportValidPosition();

        // Next invalid frame gets a fresh full 700ms grace window.
        clock.Advance(TimeSpan.FromMilliseconds(50));
        InvalidPositionDecision freshStart = guard.EvaluateInvalidPositionGrace();
        Assert.True(freshStart.ShouldSuppressError);
        Assert.Equal(TimeSpan.Zero, freshStart.GraceElapsed);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);

        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.False(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);
    }

    [Fact]
    public void InvalidPositionGrace_BypassAndOcclusionBehaveCleanly()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var guard = new ScanStabilityGuard(clock);
        guard.ReportValidPosition();

        // Explicit rescan bypasses grace immediately.
        Assert.False(guard.EvaluateInvalidPositionGrace(bypassGrace: true).ShouldSuppressError);

        // Occlusion clears prior valid position state until recovery completes.
        guard.ReportValidPosition();
        guard.BeginScanCheck(isOccludedNow: true);
        Assert.False(guard.HasValidPosition);
        Assert.False(guard.EvaluateInvalidPositionGrace().ShouldSuppressError);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public TestTimeProvider(DateTimeOffset start) => _utcNow = start;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
