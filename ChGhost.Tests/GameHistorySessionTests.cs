using ChGhost.Core.Chess;
using ChGhost.Core.Engine;
using ChGhost.Core.Tracking;

namespace ChGhost.Tests;

public sealed class GameHistorySessionTests
{
    [Fact]
    public void KnightReturnsCountSecondAndThirdOccurrences()
    {
        var history = new GameHistorySession();
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        history.Update(position.ToFen());

        string[] cycle = { "g1f3", "g8f6", "f3g1", "f6g8" };
        for (int i = 0; i < 4; i++)
        {
            position = Apply(position, cycle[i]);
            history.Update(position.ToFen());
        }

        Assert.Equal(2, history.GetOccurrenceCount(position));
        Assert.Equal(4, history.Moves.Count);

        string signature = history.CacheSignature;
        history.Update(position.ToFen());
        Assert.Equal(signature, history.CacheSignature);
        Assert.Equal(2, history.GetOccurrenceCount(position));

        for (int i = 0; i < 4; i++)
        {
            position = Apply(position, cycle[i]);
            history.Update(position.ToFen());
        }

        Assert.Equal(3, history.GetOccurrenceCount(position));
        Assert.Equal(8, history.Moves.Count);
        Assert.True(history.IsRootedAtStandardStart);
    }

    [Fact]
    public void WouldCauseThreefoldDetectsImmediateThirdOccurrence()
    {
        var history = new GameHistorySession();
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        history.Update(position.ToFen());
        string[] moves = { "g1f3", "g8f6", "f3g1", "f6g8", "g1f3", "g8f6", "f3g1" };
        foreach (string move in moves)
        {
            position = Apply(position, move);
            history.Update(position.ToFen());
        }

        Assert.True(history.WouldCauseThreefold(position, "f6g8"));
        Assert.False(history.WouldCauseThreefold(position, "g8f6"));
        Assert.False(history.WouldCauseThreefold(position, "f6g9"));
    }

    [Fact]
    public void SkippedPliesResetToBareCurrentFenWithoutThrowing()
    {
        var history = new GameHistorySession();
        ChessPosition start = Parse(ChessPosition.StandardStartFen);
        history.Update(start.ToFen());
        ChessPosition afterOne = Apply(start, "e2e4");
        history.Update(afterOne.ToFen());
        int generation = history.Generation;
        string previousSignature = history.CacheSignature;

        ChessPosition afterFour = Apply(Apply(Apply(afterOne, "e7e5"), "g1f3"), "b8c6");
        history.Update(afterFour.ToFen());

        Assert.Equal(generation + 1, history.Generation);
        Assert.Empty(history.Moves);
        Assert.Equal(afterFour.ToFen(), history.Current!.ToFen());
        Assert.Equal(1, history.GetOccurrenceCount(afterFour));
        Assert.Equal($"position fen {afterFour.ToFen()}", history.BuildPositionCommand(afterFour.ToFen()));
        Assert.NotEqual(previousSignature, history.CacheSignature);
    }

    [Fact]
    public void MidGameRootBuildsHistoryDespiteFrozenLegacyClocks()
    {
        const string rootFen = "4k3/8/8/8/4P3/8/8/4K3 w - - 0 1";
        const string nextRecognizedFen = "4k3/8/8/8/4P3/8/4K3/8 b - - 0 1";
        var history = new GameHistorySession();
        history.Update(rootFen);

        history.Update(nextRecognizedFen);

        Assert.Equal(new[] { "e1e2" }, history.Moves);
        Assert.Equal($"position fen {rootFen} moves e1e2", history.BuildPositionCommand(nextRecognizedFen));
        Assert.False(history.IsRootedAtStandardStart);
    }

    [Fact]
    public void MalformedUpdateResetsHistoryAndLaterValidSearchCanContinue()
    {
        var history = new GameHistorySession();
        history.Update(ChessPosition.StandardStartFen);
        int generation = history.Generation;

        history.Update("not a fen");

        Assert.Equal(generation + 1, history.Generation);
        Assert.Null(history.Current);
        Assert.Null(history.Initial);
        Assert.Empty(history.Moves);
        Assert.Equal(
            $"position fen {ChessPosition.StandardStartFen}",
            history.BuildPositionCommand(ChessPosition.StandardStartFen));
    }

    [Fact]
    public void ExplicitResetClearsPositionAndAdvancesGeneration()
    {
        var history = new GameHistorySession();
        history.Update(ChessPosition.StandardStartFen);
        int generation = history.Generation;

        history.Reset();

        Assert.Equal(generation + 1, history.Generation);
        Assert.Null(history.Current);
        Assert.Empty(history.Moves);
    }

    [Fact]
    public void StandardHistoryProducesExactStartposCommand()
    {
        ChessPosition initial = Parse(ChessPosition.StandardStartFen);
        ChessPosition current = Apply(Apply(initial, "e2e4"), "e7e5");

        string command = UciPositionCommandBuilder.Build(
            current.ToFen(),
            initial,
            new[] { "e2e4", "e7e5" });

        Assert.Equal("position startpos moves e2e4 e7e5", command);
    }

    [Fact]
    public void RootWithoutMovesProducesRootCommand()
    {
        ChessPosition initial = Parse(ChessPosition.StandardStartFen);

        Assert.Equal(
            "position startpos",
            UciPositionCommandBuilder.Build(initial.ToFen(), initial, Array.Empty<string>()));

        ChessPosition midGame = Parse("4k3/8/8/8/4P3/8/8/4K3 w - - 0 1");
        Assert.Equal(
            $"position fen {midGame.ToFen()}",
            UciPositionCommandBuilder.Build(midGame.ToFen(), midGame, Array.Empty<string>()));
    }

    [Theory]
    [InlineData("e2e5")]
    [InlineData("e2e4\nisready")]
    public void InvalidHistoryMoveFallsBackToCurrentFen(string invalidMove)
    {
        ChessPosition initial = Parse(ChessPosition.StandardStartFen);

        string command = UciPositionCommandBuilder.Build(
            initial.ToFen(),
            initial,
            new[] { invalidMove });

        Assert.Equal($"position fen {initial.ToFen()}", command);
    }

    [Fact]
    public void ReplayMismatchFallsBackToCurrentFen()
    {
        ChessPosition initial = Parse(ChessPosition.StandardStartFen);

        string command = UciPositionCommandBuilder.Build(
            initial.ToFen(),
            initial,
            new[] { "e2e4" });

        Assert.Equal($"position fen {initial.ToFen()}", command);
    }

    [Fact]
    public void MissingRootFallsBackToCurrentFen()
    {
        string command = UciPositionCommandBuilder.Build(
            ChessPosition.StandardStartFen,
            initial: null,
            moves: new[] { "e2e4" });

        Assert.Equal($"position fen {ChessPosition.StandardStartFen}", command);
    }

    [Fact]
    public void TwoPlyRecovery_HandlesCastlingAndEnPassantAndRejectsAmbiguousUnderpromotionRecapture()
    {
        // Castling + reply (6 changed squares) preserves moves history.
        var castleHistory = new GameHistorySession();
        ChessPosition pos = Parse(ChessPosition.StandardStartFen);
        castleHistory.Update(pos.ToFen());
        foreach (string m in new[] { "e2e4", "e7e5", "g1f3", "b8c6", "f1c4", "f8c5" })
        {
            pos = Apply(pos, m);
            castleHistory.Update(pos.ToFen());
        }
        int castleGen = castleHistory.Generation;
        ChessPosition afterCastleAndReply = Apply(Apply(pos, "e1g1"), "g8f6");
        castleHistory.Update(afterCastleAndReply.ToFen());
        Assert.Equal(castleGen, castleHistory.Generation);
        Assert.Contains("e1g1 g8f6", castleHistory.BuildPositionCommand(afterCastleAndReply.ToFen()));

        // En passant + reply (5 changed squares) preserves moves history.
        var epHistory = new GameHistorySession();
        ChessPosition epPos = Parse(ChessPosition.StandardStartFen);
        epHistory.Update(epPos.ToFen());
        foreach (string m in new[] { "e2e4", "g8f6", "e4e5", "d7d5" })
        {
            epPos = Apply(epPos, m);
            epHistory.Update(epPos.ToFen());
        }
        int epGen = epHistory.Generation;
        ChessPosition afterEpAndReply = Apply(Apply(epPos, "e5d6"), "b8c6");
        epHistory.Update(afterEpAndReply.ToFen());
        Assert.Equal(epGen, epHistory.Generation);
        Assert.Contains("e5d6 b8c6", epHistory.BuildPositionCommand(afterEpAndReply.ToFen()));

        // Ambiguous transposition: a7a8q/r/b/n immediately recaptured by Rxa8 produces identical boards.
        var ambiguousHistory = new GameHistorySession();
        ChessPosition promoRoot = Parse("1r2k3/P7/8/8/8/8/8/4K3 w - - 0 1");
        ambiguousHistory.Update(promoRoot.ToFen());
        int promoGen = ambiguousHistory.Generation;
        ChessPosition afterPromoRecapture = Apply(Apply(promoRoot, "a7a8q"), "b8a8");
        ambiguousHistory.Update(afterPromoRecapture.ToFen());
        Assert.Equal(promoGen + 1, ambiguousHistory.Generation);
        Assert.Empty(ambiguousHistory.Moves);
    }

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? position));
        return position!;
    }

    private static ChessPosition Apply(ChessPosition position, string uci)
    {
        Assert.True(ChessRules.TryApplyMove(position, uci, out ChessPosition? next), $"Move should be legal: {uci}");
        return next!;
    }
}
