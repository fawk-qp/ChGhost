using ChGhost.Core.Chess;
using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

public static class BlitzMoveTimeCalculator
{
    public const int EvaluationSwingCriticalThresholdCp = 120;
    public const int WinningEvaluationThresholdCp = 500;
    public const int WinningQuietPercent = 65;

    public static int Calculate(
        AppSettings settings,
        bool isBlitz,
        ChessPosition position,
        int legalMoveCount,
        int? reliableFullmoveNumber,
        int? lastEvaluationSwingCp,
        int? previousSideToMoveCp = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(position);
        if (!isBlitz)
            return GetBaseMoveTime(settings, isBlitz: false);

        int baseMs = GetBaseMoveTime(settings, isBlitz: true);
        if (legalMoveCount == 1)
            return Scale(baseMs, 25);

        bool evaluationCritical = lastEvaluationSwingCp >= EvaluationSwingCriticalThresholdCp;
        if (evaluationCritical)
            return Scale(baseMs, 150);

        bool winningQuietPosition = previousSideToMoveCp >= WinningEvaluationThresholdCp;
        if (winningQuietPosition)
        {
            if (reliableFullmoveNumber is >= 1 and <= 6)
                return Scale(baseMs, 50);
            return Scale(baseMs, WinningQuietPercent);
        }

        bool endgameCritical = position.PieceCount <= 10;
        bool complexMaterial = position.PieceCount >= 20 && legalMoveCount >= 25;
        bool complexMiddlegame = complexMaterial
            && (reliableFullmoveNumber is null || reliableFullmoveNumber is >= 7 and <= 35);
        if (endgameCritical || complexMiddlegame)
            return Scale(baseMs, 150);

        if (reliableFullmoveNumber is >= 1 and <= 6)
            return Scale(baseMs, 50);
        return baseMs;
    }

    public static int GetBaseMoveTime(AppSettings settings, bool isBlitz)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Math.Clamp(isBlitz ? settings.MoveTimeBlitzMs : settings.MoveTimeRapidMs, 10, 60_000);
    }

    public static int ToWhitePerspective(CandidateMove candidate, bool whiteToMove)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return whiteToMove ? candidate.EffectiveCp : -candidate.EffectiveCp;
    }

    public static int FromWhitePerspective(int whitePerspectiveCp, bool whiteToMove) =>
        whiteToMove ? whitePerspectiveCp : -whitePerspectiveCp;

    private static int Scale(int baseMs, int percent) =>
        (int)Math.Clamp((long)baseMs * percent / 100, 10, 60_000);
}
