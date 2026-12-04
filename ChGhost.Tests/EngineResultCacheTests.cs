using ChGhost.Core.Engine;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public class EngineResultCacheTests
{
    private const string StartFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";
    private const string OtherFen = "rnbqkbnr/pppp1ppp/8/4p3/8/8/PPPPPPPP/RNBQKBNR w KQkq e6 0 2";

    [Fact]
    public void StoredResultIsServedForSameKeyWithoutRecalculation()
    {
        var cache = new EngineResultCache();
        var key = CreateKey();
        var snapshot = CreateSnapshot("e2e4");

        cache.Store(key, snapshot);

        Assert.True(cache.TryGet(key, out EngineResultSnapshot? served));
        Assert.Equal("e2e4", served!.BestMove);
        Assert.Same(snapshot, served);
    }

    [Fact]
    public void TryGetFailsWhenCacheIsEmpty()
    {
        var cache = new EngineResultCache();

        Assert.False(cache.TryGet(CreateKey(), out _));
    }

    [Fact]
    public void DifferentFullFenInvalidatesTheCachedResult()
    {
        var cache = new EngineResultCache();
        cache.Store(CreateKey(StartFen), CreateSnapshot("e2e4"));

        Assert.False(cache.TryGet(CreateKey(OtherFen), out _));
    }

    [Theory]
    [InlineData(true, false)]   // FullStrength
    [InlineData(false, true)]  // StealthHumanize
    public void ChangedSearchOrModeParameterInvalidatesTheCachedResult(bool flipFullStrength, bool flipStealth)
    {
        var cache = new EngineResultCache();
        var baseline = AppSettings.CreateDefaults();
        baseline.FullStrength = !flipFullStrength;
        baseline.StealthHumanize = !flipStealth;
        var key = EngineResultCache.BuildKey(StartFen, 550, useMultiPv: true, requestedMultiPv: 4, playAsBlack: false, baseline, activeProfile: 1, isBlitzTurboMode: false);
        cache.Store(key, CreateSnapshot("e2e4"));

        var changed = AppSettings.CreateDefaults();
        changed.FullStrength = flipFullStrength;
        changed.StealthHumanize = flipStealth;
        var changedKey = EngineResultCache.BuildKey(StartFen, 550, useMultiPv: true, requestedMultiPv: 4, playAsBlack: false, changed, activeProfile: 1, isBlitzTurboMode: false);

        Assert.False(cache.TryGet(changedKey, out _));
    }

    [Fact]
    public void ChangedMultiPvMoveTimePlayAsBlackOrProfileInvalidatesTheCachedResult()
    {
        var cache = new EngineResultCache();
        var settings = AppSettings.CreateDefaults();
        cache.Store(
            EngineResultCache.BuildKey(StartFen, 550, true, 4, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: false),
            CreateSnapshot("e2e4"));

        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 550, true, 2, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: false), out _),
            "MultiPV change must invalidate");
        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 180, true, 4, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: false), out _),
            "MoveTime change must invalidate");
        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 550, true, 4, playAsBlack: true, settings, activeProfile: 1, isBlitzTurboMode: false), out _),
            "playAsBlack change must invalidate");
        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 550, true, 4, playAsBlack: false, settings, activeProfile: 2, isBlitzTurboMode: false), out _),
            "profile change must invalidate");
        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 550, true, 4, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: true), out _),
            "blitz/rapid mode change must invalidate");
    }

    [Fact]
    public void PositionHistoryAndRepetitionContextInvalidateTheCachedResult()
    {
        var cache = new EngineResultCache();
        var settings = AppSettings.CreateDefaults();
        var baseline = EngineResultCache.BuildKey(
            StartFen, 180, true, 3, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: true,
            positionCommand: "position startpos", historySignature: "generation-1");
        cache.Store(baseline, CreateSnapshot("e2e4"));

        Assert.True(cache.TryGet(EngineResultCache.BuildKey(
            StartFen, 180, true, 3, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: true,
            positionCommand: "position startpos", historySignature: "generation-1"), out _));
        Assert.False(cache.TryGet(EngineResultCache.BuildKey(
            StartFen, 180, true, 3, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: true,
            positionCommand: "position startpos moves e2e4", historySignature: "generation-1"), out _));
        Assert.False(cache.TryGet(EngineResultCache.BuildKey(
            StartFen, 180, true, 3, playAsBlack: false, settings, activeProfile: 1, isBlitzTurboMode: true,
            positionCommand: "position startpos", historySignature: "generation-2"), out _));
    }

    [Fact]
    public void LazyAntiDrawMultiPvChangeInvalidatesTheCachedResult()
    {
        var cache = new EngineResultCache();
        var baseline = AppSettings.CreateDefaults();
        baseline.LazyAntiDrawMultiPv = true;
        cache.Store(
            EngineResultCache.BuildKey(StartFen, 180, true, 3, playAsBlack: false, baseline, activeProfile: 1, isBlitzTurboMode: true),
            CreateSnapshot("e2e4"));

        var eager = AppSettings.CreateDefaults();
        eager.LazyAntiDrawMultiPv = false;
        Assert.False(cache.TryGet(
            EngineResultCache.BuildKey(StartFen, 180, true, 3, playAsBlack: false, eager, activeProfile: 1, isBlitzTurboMode: true),
            out _));
    }

    [Fact]
    public void ExplicitInvalidateClearsTheCachedEntry()
    {
        var cache = new EngineResultCache();
        var key = CreateKey();
        cache.Store(key, CreateSnapshot("e2e4"));

        cache.Invalidate();

        Assert.False(cache.TryGet(key, out _));
    }

    [Fact]
    public void StoringNewEntryForDifferentKeyReplacesThePreviousOne()
    {
        var cache = new EngineResultCache();
        var startKey = CreateKey(StartFen);
        var otherKey = CreateKey(OtherFen);
        cache.Store(startKey, CreateSnapshot("e2e4"));

        cache.Store(otherKey, CreateSnapshot("d2d4"));

        Assert.False(cache.TryGet(startKey, out _));
        Assert.True(cache.TryGet(otherKey, out EngineResultSnapshot? served));
        Assert.Equal("d2d4", served!.BestMove);
    }

    private static EngineResultCacheKey CreateKey(string fen = StartFen) =>
        EngineResultCache.BuildKey(
            fen,
            moveTimeMs: 550,
            useMultiPv: true,
            requestedMultiPv: 4,
            playAsBlack: false,
            AppSettings.CreateDefaults(),
            activeProfile: 1,
            isBlitzTurboMode: false);

    private static EngineResultSnapshot CreateSnapshot(string bestMove) =>
        new(
            BestMove: bestMove,
            Candidates: new[]
            {
                new CandidateMove(bestMove, 20, false, 0, 20, 1),
                new CandidateMove("d2d4", 12, false, 0, 20, 2)
            },
            PvCount: 2,
            PickIndex: 1,
            AdvisorMoves: new[] { "d2d4" },
            AppliedDelayMs: 250);
}
