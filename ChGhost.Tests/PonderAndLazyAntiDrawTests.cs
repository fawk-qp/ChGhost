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

    [Fact]
    public void BuildFullFen_UsesWaitingForOpponentTurnWhenHistoryConfidenceUnknown()
    {
        var grid = new char[8, 8];
        var waitingAsWhite = new TrackingUpdate
        {
            Grid = grid,
            StableFen = "8/8/8/4k3/8/3K4/8/R7",
            CastlingRights = "-",
            IsWaitingForOpponent = true,
            WhiteToMove = null
        };
        Assert.Equal("8/8/8/4k3/8/3K4/8/R7 b - - 0 1", MainWindow.BuildFullFen(waitingAsWhite, playAsBlack: false));

        var waitingAsBlack = new TrackingUpdate
        {
            Grid = grid,
            StableFen = "8/8/8/4k3/8/3K4/8/R7",
            CastlingRights = "-",
            IsWaitingForOpponent = true,
            WhiteToMove = null
        };
        Assert.Equal("8/8/8/4k3/8/3K4/8/R7 w - - 0 1", MainWindow.BuildFullFen(waitingAsBlack, playAsBlack: true));
    }

    [Fact]
    public void MidgameUnknownHistoryTurnFallbackPreservesGameHistoryAndSpeculativePonderMatch()
    {
        var history = new GameHistorySession();
        const string midgameFen = "8/R7/8/4k3/8/3K4/8/8 w - - 0 1";
        ChessPosition initial = Parse(midgameFen);
        history.Update(midgameFen);

        Assert.True(ChessRules.TryApplyMove(initial, "a7a1", out ChessPosition? expectedAfterOurMove));
        var waitingUpdate = new TrackingUpdate
        {
            Grid = expectedAfterOurMove!.Grid,
            StableFen = "8/8/8/4k3/8/3K4/8/R7",
            CastlingRights = "-",
            IsWaitingForOpponent = true,
            WhiteToMove = null
        };

        string waitingFen = MainWindow.BuildFullFen(waitingUpdate, playAsBlack: false);
        history.Update(waitingFen);
        Assert.True(ChessRules.HasSamePosition(history.Current!, expectedAfterOurMove));

        Assert.True(history.TryBuildHypotheticalPonderContext(
            "e5d5",
            out ChessPosition? predictedPos,
            out string? predictedCmd,
            out string? predictedRepKey));

        var ourTurnUpdate = new TrackingUpdate
        {
            Grid = predictedPos!.Grid,
            StableFen = "8/8/8/3k4/8/3K4/8/R7",
            CastlingRights = "-",
            IsWaitingForOpponent = false,
            WhiteToMove = null
        };
        string ourTurnFen = MainWindow.BuildFullFen(ourTurnUpdate, playAsBlack: false);
        history.Update(ourTurnFen);

        Assert.Equal(predictedCmd, history.BuildPositionCommand(ourTurnFen));
        Assert.Equal(predictedRepKey, ChessRules.GetRepetitionKey(history.Current!));
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(ourTurnFen)));
    }

    [Fact]
    public void StreamingPonderFallback_ResolvesLegalPonderWhenUserPlaysStreamedMoveDuringActiveSearch()
    {
        var fallback = new StreamingPonderFallback();
        ChessPosition root = Parse(ChessPosition.StandardStartFen);
        fallback.BeginSearch(root);

        fallback.RecordCandidate(root, new CandidateMove("e2e4", 25, false, 0, 14, 1, "c7c5"));
        fallback.RecordCandidate(root, new CandidateMove("e2e4", 28, false, 0, 15, 1, null));
        fallback.RecordCandidate(root, new CandidateMove("d2d4", 35, false, 0, 16, 1, "d7d5"));

        // User played the earlier streamed move e2e4 before search finished or switched to d2d4.
        Assert.True(ChessRules.TryApplyMove(root, "e2e4", out ChessPosition? afterE4));
        Assert.True(fallback.TryResolveForPosition(afterE4!, out string? e4Ponder));
        Assert.Equal("c7c5", e4Ponder);

        // Illegal ponder moves are never stored or returned.
        fallback.RecordCandidate(root, new CandidateMove("g1f3", 20, false, 0, 16, 1, "e7e4"));
        Assert.True(ChessRules.TryApplyMove(root, "g1f3", out ChessPosition? afterNf3));
        Assert.False(fallback.TryResolveForPosition(afterNf3!, out _));
    }

    [Fact]
    public void ClassifyPonderAndHistoryTelemetry_CoversAllExpectedOutcomes()
    {
        var meta = new MainWindow.StartedPonderMeta("position startpos moves e2e4 e7e5", "rep-1", 1, 600);

        Assert.Equal("off", MainWindow.ClassifyPonderTelemetry(false, false, EngineSearchOrigin.FreshSearch, meta, "position startpos moves e2e4 e7e5", "rep-1"));
        Assert.Equal("hit", MainWindow.ClassifyPonderTelemetry(true, true, EngineSearchOrigin.CompletedPonderHit, meta, "position startpos moves e2e4 e7e5", "rep-1"));
        Assert.Equal("hit", MainWindow.ClassifyPonderTelemetry(true, false, EngineSearchOrigin.CompletedPonderHit, meta, "position startpos moves e2e4 e7e5", "rep-1"));
        Assert.Equal("adopt", MainWindow.ClassifyPonderTelemetry(true, false, EngineSearchOrigin.PonderAdopted, meta, "position startpos moves e2e4 e7e5", "rep-1"));
        Assert.Equal("miss_unstarted", MainWindow.ClassifyPonderTelemetry(true, false, EngineSearchOrigin.FreshSearch, null, "position startpos moves e2e4 e7e5", "rep-1"));
        Assert.Equal("miss_wrong_move", MainWindow.ClassifyPonderTelemetry(true, false, EngineSearchOrigin.FreshSearch, meta, "position startpos moves e2e4 c7c5", "rep-2"));
        Assert.Equal("miss_key", MainWindow.ClassifyPonderTelemetry(true, false, EngineSearchOrigin.FreshSearch, meta, "position startpos moves e2e4 e7e5", "rep-1"));

        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry("position startpos"));
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry("position startpos moves e2e4 e7e5"));
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry("position fen 8/R7/8/4k3/8/3K4/8/8 w - - 0 1 moves a7a1"));
        Assert.Equal("fen", MainWindow.ClassifyHistoryTelemetry("position fen 8/R7/8/4k3/8/3K4/8/8 w - - 0 1"));
    }

    [Fact]
    public void PawnPromotionFollowedByFastReplyPreservesMoveHistoryAndIncrementsFullmove()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 4, 20, 28, 0, TimeSpan.Zero));
        var tracker = new GameStateTracker(
            clock,
            GameStateTracker.GetRequiredStableFrames(isBlitzMode: true),
            GameStateTracker.GetMinTransitionDwell(isBlitzMode: true));
        var history = new GameHistorySession();

        // Advance from standard start through a pawn promotion (with immediate opponent reply)
        // and verify subsequent moves keep hist=moves and increment fullmove cleanly.
        ChessPosition pos = Parse(ChessPosition.StandardStartFen);
        string[] line =
        {
            "a2a4", "h7h5",
            "a4a5", "h5h4",
            "a5a6", "h4h3",
            "a6b7", "h3g2"
        };

        void FeedBoard(ChessPosition p, bool force = false)
        {
            var scores = new double[8, 8, 13];
            var recognition = new BoardRecognitionResult(p.Grid, scores, new double[8, 8], GameStateTracker.GridToFen(p.Grid), 0.99, 0.99);
            TrackingUpdate update;
            if (force)
            {
                update = tracker.Update(recognition, forceCalculate: true, playAsBlack: false);
            }
            else
            {
                tracker.Update(recognition, forceCalculate: false, playAsBlack: false);
                clock.Advance(TimeSpan.FromMilliseconds(35));
                tracker.Update(recognition, forceCalculate: false, playAsBlack: false);
                clock.Advance(TimeSpan.FromMilliseconds(35));
                update = tracker.Update(recognition, forceCalculate: false, playAsBlack: false);
            }
            Assert.False(update.IsDebounced);
            string fullFen = MainWindow.BuildFullFen(update, playAsBlack: false);
            history.Update(fullFen);
        }

        FeedBoard(pos, force: true);
        foreach (string move in line)
        {
            Assert.True(ChessRules.TryApplyMove(pos, move, out ChessPosition? next));
            pos = next!;
            FeedBoard(pos);
        }

        int generationBeforePromotion = history.Generation;
        Assert.Equal(5, history.Current!.FullmoveNumber);

        // White promotes b7a8q AND Black immediately replies e7e6 in a single scan interval (2 plies).
        Assert.True(ChessRules.TryApplyMove(pos, "b7a8q", out ChessPosition? afterPromo));
        Assert.True(ChessRules.TryApplyMove(afterPromo!, "e7e6", out ChessPosition? afterReply));
        pos = afterReply!;
        FeedBoard(pos);

        Assert.Equal(generationBeforePromotion, history.Generation);
        Assert.Equal(6, history.Current!.FullmoveNumber);
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(history.Current.ToFen())));
        Assert.Contains("b7a8q e7e6", history.BuildPositionCommand(history.Current.ToFen()));

        // Subsequent moves continue incrementing fullmove cleanly without sticking.
        Assert.True(ChessRules.TryApplyMove(pos, "a8a7", out ChessPosition? move6White));
        pos = move6White!;
        FeedBoard(pos);
        Assert.Equal(6, history.Current!.FullmoveNumber);

        Assert.True(ChessRules.TryApplyMove(pos, "g8f6", out ChessPosition? move6Black));
        pos = move6Black!;
        FeedBoard(pos);
        Assert.Equal(7, history.Current!.FullmoveNumber);
        Assert.Equal("moves", MainWindow.ClassifyHistoryTelemetry(history.BuildPositionCommand(history.Current.ToFen())));

        // Verify BlitzMoveTimeCalculator still sees the preserved generation/winning score if applicable.
        var settings = AppSettings.CreateDefaults();
        settings.MoveTimeBlitzMs = 320;
        Assert.Equal(208, BlitzMoveTimeCalculator.Calculate(settings, isBlitz: true, pos, legalMoveCount: 30, reliableFullmoveNumber: 7, lastEvaluationSwingCp: 10, previousSideToMoveCp: 700));
    }

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? pos));
        return pos!;
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public TestTimeProvider(DateTimeOffset start) => _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
