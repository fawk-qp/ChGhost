using ChGhost.Core.Chess;

namespace ChGhost.Tests;

public sealed class ChessRulesTests
{
    [Fact]
    public void StandardStartRoundTripsAndHasTwentyLegalMoves()
    {
        Assert.True(ChessPosition.TryParse(ChessPosition.StandardStartFen, out ChessPosition? position));

        Assert.Equal(ChessPosition.StandardStartFen, position!.ToFen());
        Assert.Equal(32, position.PieceCount);
        Assert.Equal(20, ChessRules.GetLegalMoves(position).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("4k3/8/8/8/8/8/8/4K3/8 w - - 0 1")]
    [InlineData("4k3/8/8/8/8/8/8/4K3 w - - 0")]
    [InlineData("4k3/8/8/8/8/8/8/4K3 x - - 0 1")]
    [InlineData("4k3/8/8/8/8/8/8/4K3 w - - -1 1")]
    public void MalformedFenIsRejected(string fen)
    {
        Assert.False(ChessPosition.TryParse(fen, out _));
    }

    [Fact]
    public void DoublePawnMoveUpdatesSideEnPassantAndCounters()
    {
        ChessPosition start = Parse(ChessPosition.StandardStartFen);

        Assert.True(ChessRules.TryApplyMove(start, "e2e4", out ChessPosition? next));

        Assert.False(next!.WhiteToMove);
        Assert.Equal("e3", next.EnPassantTarget);
        Assert.Equal(0, next.HalfmoveClock);
        Assert.Equal(1, next.FullmoveNumber);
        Assert.Equal('1', next.Grid[6, 4]);
        Assert.Equal('P', next.Grid[4, 4]);
    }

    [Fact]
    public void BlackMoveIncrementsFullmoveNumber()
    {
        ChessPosition position = Parse("4k3/8/8/8/4P3/8/8/4K3 b - - 4 1");

        Assert.True(ChessRules.TryApplyMove(position, "e8e7", out ChessPosition? next));

        Assert.Equal(2, next!.FullmoveNumber);
        Assert.Equal(5, next.HalfmoveClock);
        Assert.True(next.WhiteToMove);
    }

    [Theory]
    [InlineData("e2e5")]
    [InlineData("e9e4")]
    [InlineData("e2e4x")]
    [InlineData("a1a2q")]
    public void IllegalOrMalformedUciMoveReturnsFalse(string uci)
    {
        ChessPosition start = Parse(ChessPosition.StandardStartFen);

        Assert.False(ChessRules.TryApplyMove(start, uci, out ChessPosition? next));
        Assert.Null(next);
    }

    [Fact]
    public void CastlingMovesKingAndRookAndClearsWhiteRights()
    {
        ChessPosition position = Parse("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1");
        Assert.Contains("e1g1", ChessRules.GetLegalMoves(position));
        Assert.Contains("e1c1", ChessRules.GetLegalMoves(position));

        Assert.True(ChessRules.TryApplyMove(position, "e1g1", out ChessPosition? next));

        Assert.Equal('K', next!.Grid[7, 6]);
        Assert.Equal('R', next.Grid[7, 5]);
        Assert.Equal('1', next.Grid[7, 4]);
        Assert.Equal('1', next.Grid[7, 7]);
        Assert.Equal("kq", next.CastlingRights);
    }

    [Fact]
    public void CastlingThroughAttackedSquareIsNotLegal()
    {
        ChessPosition position = Parse("r3k2r/8/8/8/2b5/8/8/R3K2R w KQkq - 0 1");
        IReadOnlyList<string> moves = ChessRules.GetLegalMoves(position);

        Assert.DoesNotContain("e1g1", moves);
        Assert.Contains("e1c1", moves);
    }

    [Theory]
    [InlineData('q', 'Q')]
    [InlineData('r', 'R')]
    [InlineData('b', 'B')]
    [InlineData('n', 'N')]
    public void EveryPromotionPieceIsGeneratedAndApplied(char promotion, char expectedPiece)
    {
        ChessPosition position = Parse("4k3/P7/8/8/8/8/8/4K3 w - - 0 1");
        string uci = $"a7a8{promotion}";
        Assert.Contains(uci, ChessRules.GetLegalMoves(position));

        Assert.True(ChessRules.TryApplyMove(position, uci, out ChessPosition? next));

        Assert.Equal(expectedPiece, next!.Grid[0, 0]);
        Assert.Equal('1', next.Grid[1, 0]);
    }

    [Theory]
    [InlineData("4k3/8/8/8/8/8/3pP3/4K3 w - d3 0 1", "e2d3")]
    [InlineData("4k3/3Pp3/8/8/8/8/8/4K3 b - d6 0 1", "e7d6")]
    public void EnPassantOnWrongRankForSideToMoveIsIgnored(string fen, string move)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? position));

        Assert.DoesNotContain(move, ChessRules.GetLegalMoves(position!));
        Assert.False(ChessRules.TryApplyMove(position!, move, out _));
        Assert.EndsWith(" -", ChessRules.GetRepetitionKey(position!));
    }

    [Fact]
    public void EnPassantRemovesTheCapturedPawn()
    {
        ChessPosition position = Parse("4k3/8/8/3pP3/8/8/8/4K3 w - d6 0 2");
        Assert.Contains("e5d6", ChessRules.GetLegalMoves(position));

        Assert.True(ChessRules.TryApplyMove(position, "e5d6", out ChessPosition? next));

        Assert.Equal('P', next!.Grid[2, 3]);
        Assert.Equal('1', next.Grid[3, 3]);
        Assert.Equal('1', next.Grid[3, 4]);
        Assert.Equal("-", next.EnPassantTarget);
        Assert.Equal(0, next.HalfmoveClock);
    }

    [Fact]
    public void PinnedRookCannotLeaveItsFile()
    {
        ChessPosition position = Parse("4k3/8/8/8/8/4r3/4R3/4K3 w - - 0 1");
        IReadOnlyList<string> moves = ChessRules.GetLegalMoves(position);

        Assert.DoesNotContain("e2d2", moves);
        Assert.Contains("e2e3", moves);
    }

    [Fact]
    public void CheckedKingHasExactlyOneLegalEscape()
    {
        ChessPosition position = Parse("k7/1Q6/8/8/8/8/8/7K b - - 0 1");

        string move = Assert.Single(ChessRules.GetLegalMoves(position));
        Assert.Equal("a8b7", move);
    }

    [Fact]
    public void KiwipeteHasFortyEightLegalMoves()
    {
        ChessPosition position = Parse("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1");

        IReadOnlyList<string> moves = ChessRules.GetLegalMoves(position);
        Assert.True(moves.Count == 48, $"Expected 48 moves, got {moves.Count}: {string.Join(' ', moves)}");
    }

    [Theory]
    [InlineData("r3k2r/8/8/8/8/8/8/R3K2R b KQkq - 0 1", "a8a1", 'Q')]
    [InlineData("r3k2r/8/8/8/8/8/8/R3K2R b KQkq - 0 1", "h8h1", 'K')]
    [InlineData("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1", "a1a8", 'q')]
    [InlineData("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1", "h1h8", 'k')]
    public void CapturingRookOnOriginalCornerRemovesItsCastlingRight(string fen, string uci, char removedRight)
    {
        ChessPosition position = Parse(fen);

        Assert.True(ChessRules.TryApplyMove(position, uci, out ChessPosition? next));

        Assert.DoesNotContain(removedRight, next!.CastlingRights);
    }

    [Theory]
    [InlineData("e1d1", "KQ")]
    [InlineData("a1a2", "Q")]
    [InlineData("h1h2", "K")]
    public void KingAndRookMovesRemoveCastlingRights(string uci, string removedRights)
    {
        ChessPosition position = Parse("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1");

        Assert.True(ChessRules.TryApplyMove(position, uci, out ChessPosition? next));

        foreach (char right in removedRights)
            Assert.DoesNotContain(right, next!.CastlingRights);
    }

    [Fact]
    public void RepetitionKeyIgnoresClocks()
    {
        ChessPosition first = Parse("4k3/8/8/8/8/8/8/4K3 w - - 0 1");
        ChessPosition second = Parse("4k3/8/8/8/8/8/8/4K3 w - - 73 40");

        Assert.Equal(ChessRules.GetRepetitionKey(first), ChessRules.GetRepetitionKey(second));
        Assert.True(ChessRules.HasSamePosition(first, second));
    }

    [Theory]
    [InlineData("4k3/8/8/8/8/8/8/4K3 b - - 0 1")]
    [InlineData("4k3/8/8/8/8/8/8/4K3 w K - 0 1")]
    public void RepetitionKeyIncludesSideAndCastlingRights(string otherFen)
    {
        ChessPosition first = Parse("4k3/8/8/8/8/8/8/4K3 w - - 0 1");
        ChessPosition second = Parse(otherFen);

        Assert.NotEqual(ChessRules.GetRepetitionKey(first), ChessRules.GetRepetitionKey(second));
    }

    [Fact]
    public void IrrelevantEnPassantTargetIsNormalizedAway()
    {
        ChessPosition withTarget = Parse("4k3/8/8/8/4P3/8/8/4K3 b - e3 0 1");
        ChessPosition withoutTarget = Parse("4k3/8/8/8/4P3/8/8/4K3 b - - 0 1");

        Assert.Equal(ChessRules.GetRepetitionKey(withoutTarget), ChessRules.GetRepetitionKey(withTarget));
        Assert.EndsWith(" -", ChessRules.GetRepetitionKey(withTarget), StringComparison.Ordinal);
    }

    [Fact]
    public void LegalEnPassantTargetIsSignificantForRepetition()
    {
        ChessPosition withTarget = Parse("4k3/8/8/3pP3/8/8/8/4K3 w - d6 0 2");
        ChessPosition withoutTarget = Parse("4k3/8/8/3pP3/8/8/8/4K3 w - - 0 2");

        Assert.NotEqual(ChessRules.GetRepetitionKey(withoutTarget), ChessRules.GetRepetitionKey(withTarget));
        Assert.EndsWith(" d6", ChessRules.GetRepetitionKey(withTarget), StringComparison.Ordinal);
    }

    [Fact]
    public void PinnedEnPassantCaptureDoesNotAffectRepetitionKey()
    {
        ChessPosition withTarget = Parse("k3r3/8/8/3pP3/8/8/8/4K3 w - d6 0 2");
        ChessPosition withoutTarget = Parse("k3r3/8/8/3pP3/8/8/8/4K3 w - - 0 2");

        Assert.DoesNotContain("e5d6", ChessRules.GetLegalMoves(withTarget));
        Assert.Equal(ChessRules.GetRepetitionKey(withoutTarget), ChessRules.GetRepetitionKey(withTarget));
    }

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? position), $"FEN should parse: {fen}");
        return position!;
    }
}
