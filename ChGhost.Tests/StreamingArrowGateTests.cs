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
        var gate = CreateGate(() => gen, minDepth: 10, throttleMs: 40, timeProvider: clock);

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
        finalizedGate.MarkFinalized();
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

    private static StreamingArrowGate CreateGate(
        Func<long> readGen,
        long generationId = 1,
        int minDepth = 10,
        int throttleMs = 40,
        TimeProvider? timeProvider = null) =>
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
            timeProvider);

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public TestTimeProvider(DateTimeOffset start) => _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
