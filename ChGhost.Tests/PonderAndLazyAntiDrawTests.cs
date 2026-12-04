using ChGhost.Core.Chess;
using ChGhost.Core.Contracts;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;

namespace ChGhost.Tests;

public sealed class PonderAndLazyAntiDrawTests
{
    [Fact]
    public void PonderMoveResolver_UsesAuthoritativeBestMovePonderWhenUnchanged()
    {
        ChessPosition start = Parse(ChessPosition.StandardStartFen);
        CandidateMove[] candidates =
        {
            new("e2e4", 25, false, 0, 16, 1, "e7e5"),
            new("d2d4", 20, false, 0, 16, 2, "d7d5")
        };

        string? ponder = PonderMoveResolver.Resolve(
            start,
            selectedMoveUci: "e2e4",
            engineBestMoveUci: "e2e4",
            enginePonderUci: "c7c5",
            candidates);

        Assert.Equal("c7c5", ponder);
    }

    [Fact]
    public void PonderMoveResolver_UsesChosenCandidatePv1WhenAntiDrawSwitchesToPv2()
    {
        ChessPosition start = Parse(ChessPosition.StandardStartFen);
        CandidateMove[] candidates =
        {
            new("e2e4", 0, false, 0, 16, 1, "e7e5"),
            new("d2d4", 15, false, 0, 16, 2, "d7d5")
        };

        // Anti-Draw switched to PV2 (d2d4). Must use PV2's pv[1] ("d7d5"), NOT bestmove's ponder ("e7e5").
        string? ponder = PonderMoveResolver.Resolve(
            start,
            selectedMoveUci: "d2d4",
            engineBestMoveUci: "e2e4",
            enginePonderUci: "e7e5",
            candidates);

        Assert.Equal("d7d5", ponder);
    }

    [Fact]
    public void PonderMoveResolver_RejectsMissingOrIllegalPv1AfterMoveSwitch()
    {
        ChessPosition start = Parse(ChessPosition.StandardStartFen);

        // Missing pv[1] on PV2 -> must return null instead of leaking PV1's ponder.
        CandidateMove[] missingPv2Reply =
        {
            new("e2e4", 0, false, 0, 16, 1, "e7e5"),
            new("d2d4", 15, false, 0, 16, 2, null)
        };
        Assert.Null(PonderMoveResolver.Resolve(start, "d2d4", "e2e4", "e7e5", missingPv2Reply));

        // Illegal pv[1] after d2d4 (e.g., e7e4 is illegal for black) -> must return null.
        CandidateMove[] illegalPv2Reply =
        {
            new("e2e4", 0, false, 0, 16, 1, "e7e5"),
            new("d2d4", 15, false, 0, 16, 2, "e7e4")
        };
        Assert.Null(PonderMoveResolver.Resolve(start, "d2d4", "e2e4", "e7e5", illegalPv2Reply));
    }

    [Fact]
    public void LazyAntiDrawMultiPv_StartsAtOneWhenHumanizerInactiveAndExpandsOnlyOnTrigger()
    {
        var settings = AppSettings.CreateDefaults();
        settings.MultiPvCount = 1;
        settings.AntiDrawEnabled = true;
        settings.AntiDrawMultiPv = 3;
        settings.LazyAntiDrawMultiPv = true;

        Assert.Equal(1, AntiDrawMoveSelector.GetInitialMultiPv(settings, isBlitz: true, useMultiPv: false, humanizerActive: false));
        Assert.Equal(1, AntiDrawMoveSelector.GetInitialMultiPv(settings, isBlitz: true, useMultiPv: true, humanizerActive: false));

        settings.MultiPvCount = 4;
        Assert.Equal(4, AntiDrawMoveSelector.GetInitialMultiPv(settings, isBlitz: true, useMultiPv: true, humanizerActive: true));

        settings.LazyAntiDrawMultiPv = false;
        settings.MultiPvCount = 1;
        Assert.Equal(3, AntiDrawMoveSelector.GetInitialMultiPv(settings, isBlitz: true, useMultiPv: true, humanizerActive: false));
    }

    [Fact]
    public void ShouldExpandToAntiDrawMultiPv_TriggersOnRepetitionOrDrawishScoreWithoutLosing()
    {
        var history = new GameHistorySession();
        ChessPosition pos = Parse(ChessPosition.StandardStartFen);
        history.Update(pos.ToFen());

        // Normal positive score with no repetitions -> do not expand.
        Assert.False(AntiDrawMoveSelector.ShouldExpandToAntiDrawMultiPv(
            new CandidateMove("e2e4", 25, false, 0, 14, 1),
            pos,
            history,
            currentMultiPv: 1,
            targetAntiDrawMultiPv: 3));

        // Exact 0 cp drawish score -> expand.
        Assert.True(AntiDrawMoveSelector.ShouldExpandToAntiDrawMultiPv(
            new CandidateMove("e2e4", 0, false, 0, 14, 1),
            pos,
            history,
            currentMultiPv: 1,
            targetAntiDrawMultiPv: 3));

        // Build repetition history where f6g8 triggers immediate threefold.
        foreach (string move in new[] { "g1f3", "g8f6", "f3g1", "f6g8", "g1f3", "g8f6", "f3g1" })
        {
            Assert.True(ChessRules.TryApplyMove(pos, move, out ChessPosition? next));
            pos = next!;
            history.Update(pos.ToFen());
        }

        // Winning repetition -> expand.
        Assert.True(AntiDrawMoveSelector.ShouldExpandToAntiDrawMultiPv(
            new CandidateMove("f6g8", 90, false, 0, 14, 1),
            pos,
            history,
            currentMultiPv: 1,
            targetAntiDrawMultiPv: 3));

        // Losing repetition -> never expand to avoid draw.
        Assert.False(AntiDrawMoveSelector.ShouldExpandToAntiDrawMultiPv(
            new CandidateMove("f6g8", -25, false, 0, 14, 1),
            pos,
            history,
            currentMultiPv: 1,
            targetAntiDrawMultiPv: 3));
    }

    [Fact]
    public void HypotheticalPonderContextMatchesActualGameHistorySessionUpdate()
    {
        var history = new GameHistorySession();
        ChessPosition pos = Parse(ChessPosition.StandardStartFen);
        history.Update(pos.ToFen());
        Assert.True(ChessRules.TryApplyMove(pos, "e2e4", out ChessPosition? afterE4));
        history.Update(afterE4!.ToFen());

        Assert.True(history.TryBuildHypotheticalPonderContext(
            "c7c5",
            out ChessPosition? predictedPos,
            out string? predictedCmd,
            out string? predictedRepKey));

        Assert.True(ChessRules.TryApplyMove(afterE4, "c7c5", out ChessPosition? actualPos));
        history.Update(actualPos!.ToFen());

        Assert.Equal(predictedCmd, history.BuildPositionCommand(actualPos.ToFen()));
        Assert.Equal(predictedRepKey, ChessRules.GetRepetitionKey(history.Current!));
        Assert.Equal(predictedPos!.ToFen(), history.Current!.ToFen());
    }

    [Fact]
    public void SpeculativePonderCache_MatchesRequiredBudgetAndConsumesOnce()
    {
        var cache = new SpeculativePonderCache();
        var settings = AppSettings.CreateDefaults();
        var key = SpeculativePonderKey.Build("position startpos moves e2e4 c7c5", "rep-key", 1, settings);
        var result = new EngineSearchResult("g1f3", "d7d6", new[] { new CandidateMove("g1f3", 25, false, 0, 14, 1, "d7d6") });

        cache.Store(key, searchedMoveTimeMs: 600, result);

        // Higher required movetime must miss.
        Assert.False(cache.TryTakeMatch(key, requiredMoveTimeMs: 800, out _));

        // Lower or equal required movetime hits and consumes once.
        Assert.True(cache.TryTakeMatch(key, requiredMoveTimeMs: 180, out EngineSearchResult? hit));
        Assert.Same(result, hit);
        Assert.False(cache.TryTakeMatch(key, requiredMoveTimeMs: 180, out _));
    }

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? pos));
        return pos!;
    }
}
