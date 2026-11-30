using ChGhost.Core.Chess;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public sealed class BlitzMoveTimeCalculatorTests
{
    private const string OneMoveFen = "k7/1Q6/8/8/8/8/8/7K b - - 0 1";
    private const string KiwipeteFen = "r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1";

    [Theory]
    [InlineData(true, 180)]
    [InlineData(false, 550)]
    public void MissingPositionHistoryUsesUnmodifiedBaseBudget(bool isBlitz, int expected)
    {
        Assert.Equal(expected, BlitzMoveTimeCalculator.GetBaseMoveTime(Settings(), isBlitz));
    }

    [Fact]
    public void RapidTimingIsNeverAdapted()
    {
        AppSettings settings = Settings();

        int result = Calculate(settings, isBlitz: false, OneMoveFen, legalMoveCount: 1, reliableFullmoveNumber: 1, lastEvaluationSwingCp: 200);

        Assert.Equal(550, result);
    }

    [Fact]
    public void SingleLegalMoveUsesQuarterBudgetEvenInEndgame()
    {
        int result = Calculate(Settings(), isBlitz: true, OneMoveFen, legalMoveCount: 1, reliableFullmoveNumber: 40, lastEvaluationSwingCp: null);

        Assert.Equal(45, result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void StandardRootOpeningUsesHalfBudget(int fullmoveNumber)
    {
        int result = Calculate(Settings(), isBlitz: true, ChessPosition.StandardStartFen, legalMoveCount: 20, reliableFullmoveNumber: fullmoveNumber, lastEvaluationSwingCp: null);

        Assert.Equal(90, result);
    }

    [Fact]
    public void MidGameRootWithUnknownMoveNumberDoesNotReceiveOpeningDiscount()
    {
        int result = Calculate(Settings(), isBlitz: true, ChessPosition.StandardStartFen, legalMoveCount: 20, reliableFullmoveNumber: null, lastEvaluationSwingCp: null);

        Assert.Equal(180, result);
    }

    [Fact]
    public void KnownNonCriticalPositionUsesBaseBudget()
    {
        int result = Calculate(Settings(), isBlitz: true, ChessPosition.StandardStartFen, legalMoveCount: 20, reliableFullmoveNumber: 10, lastEvaluationSwingCp: null);

        Assert.Equal(180, result);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(null)]
    public void ComplexMiddlegameUsesExtendedBudget(int? fullmoveNumber)
    {
        int result = Calculate(Settings(), isBlitz: true, KiwipeteFen, legalMoveCount: 48, reliableFullmoveNumber: fullmoveNumber, lastEvaluationSwingCp: null);

        Assert.Equal(270, result);
    }

    [Fact]
    public void NearEndgameUsesExtendedBudget()
    {
        int result = Calculate(Settings(), isBlitz: true, "4k3/8/8/8/8/8/8/4K3 w - - 0 40", legalMoveCount: 5, reliableFullmoveNumber: 40, lastEvaluationSwingCp: null);

        Assert.Equal(270, result);
    }

    [Theory]
    [InlineData(119, 90)]
    [InlineData(120, 270)]
    public void ObservedEvaluationSwingControlsExtensionAndOverridesOpening(int? swing, int expected)
    {
        int result = Calculate(Settings(), isBlitz: true, ChessPosition.StandardStartFen, legalMoveCount: 20, reliableFullmoveNumber: 1, lastEvaluationSwingCp: swing);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void SmallBudgetNeverFallsBelowTenMilliseconds()
    {
        AppSettings settings = Settings();
        settings.MoveTimeBlitzMs = 10;

        int result = Calculate(settings, isBlitz: true, OneMoveFen, legalMoveCount: 1, reliableFullmoveNumber: 1, lastEvaluationSwingCp: null);

        Assert.Equal(10, result);
    }

    [Fact]
    public void ExtendedBudgetNeverExceedsSixtySeconds()
    {
        AppSettings settings = Settings();
        settings.MoveTimeBlitzMs = 60_000;

        int result = Calculate(settings, isBlitz: true, KiwipeteFen, legalMoveCount: 48, reliableFullmoveNumber: 10, lastEvaluationSwingCp: 120);

        Assert.Equal(60_000, result);
    }

    [Fact]
    public void EvaluationIsNormalizedToWhitePerspectiveAcrossTurns()
    {
        CandidateMove whiteToMove = new("e2e4", 40, false, 0, 20, 1);
        CandidateMove blackToMove = new("e7e5", -40, false, 0, 20, 1);

        int previous = BlitzMoveTimeCalculator.ToWhitePerspective(whiteToMove, whiteToMove: true);
        int current = BlitzMoveTimeCalculator.ToWhitePerspective(blackToMove, whiteToMove: false);

        Assert.Equal(40, previous);
        Assert.Equal(40, current);
        Assert.Equal(0, Math.Abs(current - previous));
    }

    [Fact]
    public void MateEvaluationUsesEffectiveCpBeforePerspectiveConversion()
    {
        CandidateMove mate = new("e2e4", 0, IsMate: true, MateIn: 3, Depth: 20, MultiPvIndex: 1);

        Assert.Equal(99_700, BlitzMoveTimeCalculator.ToWhitePerspective(mate, whiteToMove: true));
        Assert.Equal(-99_700, BlitzMoveTimeCalculator.ToWhitePerspective(mate, whiteToMove: false));
    }

    private static int Calculate(
        AppSettings settings,
        bool isBlitz,
        string fen,
        int legalMoveCount,
        int? reliableFullmoveNumber,
        int? lastEvaluationSwingCp)
    {
        ChessPosition position = Parse(fen);
        return BlitzMoveTimeCalculator.Calculate(
            settings,
            isBlitz,
            position,
            legalMoveCount,
            reliableFullmoveNumber,
            lastEvaluationSwingCp);
    }

    private static AppSettings Settings() => AppSettings.CreateDefaults();

    private static ChessPosition Parse(string fen)
    {
        Assert.True(ChessPosition.TryParse(fen, out ChessPosition? position));
        return position!;
    }
}
