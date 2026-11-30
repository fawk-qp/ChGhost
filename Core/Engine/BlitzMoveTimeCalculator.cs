using ChGhost.Core.Chess;
using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

public static class BlitzMoveTimeCalculator
{
    public static int Calculate(
        AppSettings settings,
        bool isBlitz,
        ChessPosition position,
        int legalMoveCount,
        int? reliableFullmoveNumber,
        int? lastEvaluationSwingCp)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(position);
        if (!isBlitz)
            return GetBaseMoveTime(settings, isBlitz: false);

        int baseMs = GetBaseMoveTime(settings, isBlitz: true);
        if (legalMoveCount == 1)
            return Scale(baseMs, 25);

        bool evaluationCritical = lastEvaluationSwingCp >= 120;
        bool endgameCritical = position.PieceCount <= 10;
        bool complexMaterial = position.PieceCount >= 20 && legalMoveCount >= 25;
        bool complexMiddlegame = complexMaterial
            && (reliableFullmoveNumber is null || reliableFullmoveNumber is >= 7 and <= 35);
        if (evaluationCritical || endgameCritical || complexMiddlegame)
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

    private static int Scale(int baseMs, int percent) =>
        (int)Math.Clamp((long)baseMs * percent / 100, 10, 60_000);
}
