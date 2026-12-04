using ChGhost.Core.Chess;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;

namespace ChGhost.Tests;

public sealed class StreamingArrowGateTests
{
    [Fact]
    public void IgnoresDepthBelowMinAndNonPrimaryMultiPv()
    {
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10);

        Assert.False(gate.TryAccept(new CandidateMove("e2e4", 20, false, 0, Depth: 9, MultiPvIndex: 1)).ShouldDisplay);
        Assert.False(gate.TryAccept(new CandidateMove("d2d4", 15, false, 0, Depth: 12, MultiPvIndex: 2)).ShouldDisplay);

        StreamingArrowDecision accepted = gate.TryAccept(new CandidateMove("e2e4", 22, false, 0, Depth: 10, MultiPvIndex: 1));
        Assert.True(accepted.ShouldDisplay);
        Assert.Equal("e2e4", accepted.MoveUci);
        Assert.Equal(10, accepted.Depth);
    }

    [Fact]
    public void DeduplicatesSameMoveAcrossDepthsAndThrottlesRapidMoveSwitches()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 40, timeProvider: clock, switchHysteresisCp: 0);

        // First accepted move renders immediately.
        Assert.True(gate.TryAccept(new CandidateMove("e2e4", 20, false, 0, 10, 1)).ShouldDisplay);

        // Deeper updates with identical move do NOT re-render.
        Assert.False(gate.TryAccept(new CandidateMove("e2e4", 22, false, 0, 11, 1)).ShouldDisplay);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.False(gate.TryAccept(new CandidateMove("e2e4", 24, false, 0, 12, 1)).ShouldDisplay);

        // Switching move right away (10ms since last dispatch < 40ms? Wait: clock advanced 100ms, let's test < 40ms after switch).
        Assert.True(gate.TryAccept(new CandidateMove("d2d4", 28, false, 0, 13, 1)).ShouldDisplay);

        // Another switch within 20ms (< 40ms throttle) is suppressed.
        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.False(gate.TryAccept(new CandidateMove("c2c4", 30, false, 0, 14, 1)).ShouldDisplay);

        // After remaining 20ms (total 40ms), switch is accepted.
        clock.Advance(TimeSpan.FromMilliseconds(20));
        StreamingArrowDecision switched = gate.TryAccept(new CandidateMove("c2c4", 31, false, 0, 15, 1));
        Assert.True(switched.ShouldDisplay);
        Assert.Equal("c2c4", switched.MoveUci);
    }

    [Fact]
    public void SuppressesImmediateThreefoldRepetitionWhenAntiDrawActive()
    {
        var history = new GameHistorySession();
        Assert.True(ChessPosition.TryParse(ChessPosition.StandardStartFen, out ChessPosition? pos));
        history.Update(pos!.ToFen());
        foreach (string move in new[] { "g1f3", "g8f6", "f3g1", "f6g8", "g1f3", "g8f6", "f3g1" })
        {
            Assert.True(ChessRules.TryApplyMove(pos!, move, out ChessPosition? next));
            pos = next!;
            history.Update(pos.ToFen());
        }

        long gen = 1;
        var gate = new StreamingArrowGate(
            generationId: 1,
            readCurrentGeneration: () => gen,
            enabled: true,
            minDepth: 10,
            throttleMs: 40,
            suppressForPacing: false,
            antiDrawActive: true,
            position: pos,
            twiceSeenRepetitionKeys: history.CreateTwiceSeenRepetitionKeys());

        // Non-losing threefold repetition move must be suppressed on stream.
        Assert.False(gate.TryAccept(new CandidateMove("f6g8", 35, false, 0, 12, 1)).ShouldDisplay);

        // Non-repeating move is allowed.
        StreamingArrowDecision safe = gate.TryAccept(new CandidateMove("a7a6", 20, false, 0, 12, 1));
        Assert.True(safe.ShouldDisplay);
        Assert.Equal("a7a6", safe.MoveUci);

        // Losing repetition move (EffectiveCp < 0) is NOT suppressed by anti-draw.
        long gen2 = 2;
        var losingGate = new StreamingArrowGate(
            generationId: 2,
            readCurrentGeneration: () => gen2,
            enabled: true,
            minDepth: 10,
            throttleMs: 40,
            suppressForPacing: false,
            antiDrawActive: true,
            position: pos,
            twiceSeenRepetitionKeys: history.CreateTwiceSeenRepetitionKeys());
        Assert.True(losingGate.TryAccept(new CandidateMove("f6g8", -25, false, 0, 12, 1)).ShouldDisplay);
    }

    [Fact]
    public void RejectsStaleGenerationFinalizedGateOrHumanPacing()
    {
        long gen = 5;
        var gate = CreateGate(() => gen, minDepth: 10);

        gen = 6; // Stale generation
        Assert.False(gate.TryAccept(new CandidateMove("e2e4", 20, false, 0, 12, 1)).ShouldDisplay);

        var finalizedGate = CreateGate(() => 7, generationId: 7, minDepth: 10);
        Assert.False(finalizedGate.IsFinalized);
        finalizedGate.MarkFinalized();
        Assert.True(finalizedGate.IsFinalized);
        Assert.False(finalizedGate.TryAccept(new CandidateMove("e2e4", 20, false, 0, 12, 1)).ShouldDisplay);

        var pacingGate = new StreamingArrowGate(
            generationId: 8,
            readCurrentGeneration: () => 8,
            enabled: true,
            minDepth: 10,
            throttleMs: 40,
            suppressForPacing: true,
            antiDrawActive: false,
            position: null,
            twiceSeenRepetitionKeys: null);
        Assert.False(pacingGate.TryAccept(new CandidateMove("e2e4", 20, false, 0, 12, 1)).ShouldDisplay);
    }

    [Fact]
    public void HoldsArrowWhenGainIsBelowHysteresisAndSwitchesAtOrAboveHysteresis()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 40, timeProvider: clock, switchHysteresisCp: 25);

        // First valid arrow renders immediately.
        StreamingArrowDecision first = gate.TryAccept(new CandidateMove("e2e4", 20, false, 0, 10, 1));
        Assert.True(first.ShouldDisplay);
        Assert.Equal("e2e4", first.MoveUci);
        Assert.Equal(0, gate.ArrowChangesCount);

        clock.Advance(TimeSpan.FromMilliseconds(200));

        // +24 cp improvement (< 25 cp hysteresis) holds current arrow.
        Assert.False(gate.TryAccept(new CandidateMove("d2d4", 44, false, 0, 11, 1)).ShouldDisplay);
        Assert.Equal(0, gate.ArrowChangesCount);

        // +25 cp improvement (>= 25 cp hysteresis) switches arrow.
        StreamingArrowDecision switched = gate.TryAccept(new CandidateMove("d2d4", 45, false, 0, 12, 1));
        Assert.True(switched.ShouldDisplay);
        Assert.Equal("d2d4", switched.MoveUci);
        Assert.Equal(1, gate.ArrowChangesCount);

        // Updating the currently displayed move's evaluation at a deeper depth updates the baseline.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.False(gate.TryAccept(new CandidateMove("d2d4", 10, false, 0, 13, 1)).ShouldDisplay);
        StreamingArrowDecision switchedAfterDrop = gate.TryAccept(new CandidateMove("c2c4", 35, false, 0, 14, 1));
        Assert.True(switchedAfterDrop.ShouldDisplay);
        Assert.Equal("c2c4", switchedAfterDrop.MoveUci);
        Assert.Equal(2, gate.ArrowChangesCount);
    }

    [Fact]
    public void ForcedMateSwitchesImmediatelyEvenWithinThrottleAndRespectsMateLength()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 120, timeProvider: clock, switchHysteresisCp: 25);

        Assert.True(gate.TryAccept(new CandidateMove("e2e4", 950, false, 0, 10, 1)).ShouldDisplay);

        // Within 10ms (< 120ms throttle), finding a forced mate switches immediately.
        clock.Advance(TimeSpan.FromMilliseconds(10));
        StreamingArrowDecision mateFound = gate.TryAccept(new CandidateMove("d2d4", 0, IsMate: true, MateIn: 4, Depth: 11, MultiPvIndex: 1));
        Assert.True(mateFound.ShouldDisplay);
        Assert.Equal("d2d4", mateFound.MoveUci);
        Assert.Equal(1, gate.ArrowChangesCount);

        // Slower or equal mate must not replace faster mate.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.False(gate.TryAccept(new CandidateMove("c2c4", 0, IsMate: true, MateIn: 5, Depth: 12, MultiPvIndex: 1)).ShouldDisplay);
        Assert.False(gate.TryAccept(new CandidateMove("c2c4", 0, IsMate: true, MateIn: 4, Depth: 12, MultiPvIndex: 1)).ShouldDisplay);

        // Shorter mate (M4 -> M2) switches immediately even within throttle.
        StreamingArrowDecision shorterMate = gate.TryAccept(new CandidateMove("f2f4", 0, IsMate: true, MateIn: 2, Depth: 13, MultiPvIndex: 1));
        Assert.True(shorterMate.ShouldDisplay);
        Assert.Equal("f2f4", shorterMate.MoveUci);
        Assert.Equal(2, gate.ArrowChangesCount);
    }

    [Fact]
    public void LosingMateCurrentMoveSwitchesImmediatelyToBetterMove()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 120, timeProvider: clock, switchHysteresisCp: 25);

        Assert.True(gate.TryAccept(new CandidateMove("e2e4", 0, IsMate: true, MateIn: -2, Depth: 10, MultiPvIndex: 1)).ShouldDisplay);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        StreamingArrowDecision escaped = gate.TryAccept(new CandidateMove("d2d4", -120, false, 0, 11, 1));
        Assert.True(escaped.ShouldDisplay);
        Assert.Equal("d2d4", escaped.MoveUci);
    }

    [Fact]
    public void MultiPvOneSafeguard_SwitchesWhenNewLeaderPersistsTwoConsecutiveDepthsOrDepthAdvancesByThree()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 14, throttleMs: 40, timeProvider: clock, switchHysteresisCp: 25);

        // Depth 14: blunder move A (+80 cp) is displayed first.
        Assert.True(gate.TryAccept(new CandidateMove("e2e4", 80, false, 0, 14, 1)).ShouldDisplay);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // Depth 15: Stockfish discovers A is bad and switches PV1 to safer move B (+70 cp, -10 cp vs stale A).
        // Single depth below hysteresis still holds A.
        Assert.False(gate.TryAccept(new CandidateMove("d2d4", 70, false, 0, 15, 1)).ShouldDisplay);
        Assert.Equal(0, gate.ArrowChangesCount);

        // Depth 16: B remains PV1 leader for a second consecutive deeper depth -> safe exit switches to B.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        StreamingArrowDecision confirmedLeader = gate.TryAccept(new CandidateMove("d2d4", 70, false, 0, 16, 1));
        Assert.True(confirmedLeader.ShouldDisplay);
        Assert.Equal("d2d4", confirmedLeader.MoveUci);
        Assert.Equal(1, gate.ArrowChangesCount);

        // Depth 19 (>= +3 depths from depth 16): even a new candidate C (+65 cp) switches immediately.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        StreamingArrowDecision depthJumpSwitch = gate.TryAccept(new CandidateMove("c2c4", 65, false, 0, 19, 1));
        Assert.True(depthJumpSwitch.ShouldDisplay);
        Assert.Equal("c2c4", depthJumpSwitch.MoveUci);
        Assert.Equal(2, gate.ArrowChangesCount);
    }

    [Fact]
    public void RejectsShallowerDepthUpdatesAfterInitialDispatch()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        long gen = 1;
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 40, timeProvider: clock, switchHysteresisCp: 25);

        Assert.True(gate.TryAccept(new CandidateMove("d2d4", 20, false, 0, Depth: 12, MultiPvIndex: 1)).ShouldDisplay);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // Stale shallower snapshot (e.g. out-of-order adopt snapshotPv1) must be rejected even with higher cp.
        Assert.False(gate.TryAccept(new CandidateMove("e2e4", 90, false, 0, Depth: 11, MultiPvIndex: 1)).ShouldDisplay);
        Assert.False(gate.TryAccept(new CandidateMove("g1f3", 0, IsMate: true, MateIn: 2, Depth: 10, MultiPvIndex: 1)).ShouldDisplay);
        Assert.Equal(0, gate.ArrowChangesCount);

        // Same or deeper depth still works normally.
        StreamingArrowDecision deeperSwitch = gate.TryAccept(new CandidateMove("e2e4", 60, false, 0, Depth: 12, MultiPvIndex: 1));
        Assert.True(deeperSwitch.ShouldDisplay);
        Assert.Equal("e2e4", deeperSwitch.MoveUci);
        Assert.Equal(1, gate.ArrowChangesCount);
    }

    private static StreamingArrowGate CreateGate(
        Func<long> readGen,
        long generationId = 1,
        int minDepth = 10,
        int throttleMs = 40,
        TimeProvider? timeProvider = null,
        int switchHysteresisCp = StreamingArrowGate.DefaultSwitchHysteresisCp) =>
        new(
            generationId,
            readGen,
            enabled: true,
            minDepth,
            throttleMs,
            suppressForPacing: false,
            antiDrawActive: false,
            position: null,
            twiceSeenRepetitionKeys: null,
            timeProvider,
            switchHysteresisCp);

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public TestTimeProvider(DateTimeOffset start) => _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
