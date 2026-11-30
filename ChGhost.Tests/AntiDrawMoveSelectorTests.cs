using ChGhost.Core.Chess;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;

namespace ChGhost.Tests;

public sealed class AntiDrawMoveSelectorTests
{
    [Fact]
    public void SelectsPv2OverZeroCpPv1()
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        CandidateMove[] candidates = { Move("e2e4", 0, 1), Move("d2d4", 20, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.True(decision.Switched);
        Assert.Equal("e2e4", decision.OriginalUci);
        Assert.Equal("d2d4", decision.SelectedUci);
        Assert.Equal("d2d4", decision.Candidates[0].Uci);
        Assert.Equal(1, decision.Candidates[0].MultiPvIndex);
        Assert.Equal("e2e4", decision.Candidates[1].Uci);
        Assert.Equal(2, decision.Candidates[1].MultiPvIndex);
    }

    [Fact]
    public void SelectsPv2OverImmediateThirdRepetition()
    {
        (ChessPosition position, GameHistorySession history) = CreateRepetitionHistory();
        CandidateMove[] candidates = { Move("f6g8", 40, 1), Move("a7a6", 20, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.True(decision.Switched);
        Assert.Equal("a7a6", decision.SelectedUci);
    }

    [Theory]
    [InlineData(-35, true)]
    [InlineData(-36, false)]
    [InlineData(-81, false)]
    public void EqualPositionAlternativeMustStayAboveMinus35Cp(int alternativeScore, bool shouldSwitch)
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        CandidateMove[] candidates = { Move("e2e4", 0, 1), Move("d2d4", alternativeScore, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.Equal(shouldSwitch, decision.Switched);
        Assert.Equal(shouldSwitch ? "d2d4" : "e2e4", decision.SelectedUci);
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public void WinningPositionAlternativeMustPreserveAtLeastPlus60Cp(int alternativeScore, bool shouldSwitch)
    {
        (ChessPosition position, GameHistorySession history) = CreateRepetitionHistory();
        CandidateMove[] candidates = { Move("f6g8", 120, 1), Move("a7a6", alternativeScore, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.Equal(shouldSwitch, decision.Switched);
        Assert.Equal(shouldSwitch ? "a7a6" : "f6g8", decision.SelectedUci);
    }

    [Fact]
    public void SkipsZeroCpAlternativeAndUsesFirstUsefulLine()
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        CandidateMove[] candidates =
        {
            Move("e2e4", 0, 1),
            Move("d2d4", 0, 2),
            Move("g1f3", 15, 3)
        };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.True(decision.Switched);
        Assert.Equal("g1f3", decision.SelectedUci);
        Assert.Equal(3, decision.Candidates.Count);
    }

    [Fact]
    public void SkipsAlternativeThatAlsoRepeats()
    {
        (ChessPosition position, GameHistorySession history) = CreateRepetitionHistory();
        CandidateMove[] candidates =
        {
            Move("f6g8", 40, 1),
            Move("g8f6", 30, 2),
            Move("a7a6", 20, 3)
        };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.True(decision.Switched);
        Assert.Equal("a7a6", decision.SelectedUci);
    }

    [Fact]
    public void DoesNotAvoidRepetitionWhenPv1IsLosing()
    {
        (ChessPosition position, GameHistorySession history) = CreateRepetitionHistory();
        CandidateMove[] candidates = { Move("f6g8", -20, 1), Move("a7a6", 10, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.False(decision.Switched);
        Assert.Equal("f6g8", decision.SelectedUci);
        Assert.Same(candidates, decision.Candidates);
    }

    [Fact]
    public void SkipsIllegalAlternative()
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        CandidateMove[] candidates =
        {
            Move("e2e4", 0, 1),
            Move("e2e5", 50, 2),
            Move("d2d4", 10, 3)
        };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.True(decision.Switched);
        Assert.Equal("d2d4", decision.SelectedUci);
    }

    [Fact]
    public void KeepsOriginalCandidatesWhenPv1IsNotDrawish()
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        CandidateMove[] candidates = { Move("e2e4", 25, 1), Move("d2d4", 20, 2) };

        AntiDrawDecision decision = AntiDrawMoveSelector.Select(candidates, position, history);

        Assert.False(decision.Switched);
        Assert.Same(candidates, decision.Candidates);
        Assert.Equal("e2e4", decision.SelectedUci);
    }

    private static (ChessPosition Position, GameHistorySession History) CreateRepetitionHistory()
    {
        ChessPosition position = Parse(ChessPosition.StandardStartFen);
        var history = CreateHistory(position.ToFen());
        string[] moves = { "g1f3", "g8f6", "f3g1", "f6g8", "g1f3", "g8f6", "f3g1" };
        foreach (string move in moves)
        {
            Assert.True(ChessRules.TryApplyMove(position, move, out ChessPosition? next));
            position = next!;
            history.Update(position.ToFen());
        }
        return (position, history);
    }

    private static GameHistorySession CreateHistory(string fen)
    {
        var history = new GameHistorySession();
        history.Update(fen);
        return history;
    }

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? position));
        return position!;
    }

    private static CandidateMove Move(string uci, int scoreCp, int multiPv) =>
        new(uci, scoreCp, IsMate: false, MateIn: 0, Depth: 20, MultiPvIndex: multiPv);
}
