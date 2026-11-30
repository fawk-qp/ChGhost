using ChGhost.Core.Chess;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;

namespace ChGhost.Core.Engine;

public sealed record AntiDrawDecision(
    IReadOnlyList<CandidateMove> Candidates,
    bool Switched,
    string OriginalUci,
    string SelectedUci);

public static class AntiDrawMoveSelector
{
    public static bool IsActive(AppSettings settings, bool isBlitz)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.AntiDrawEnabled && (settings.FullStrength || isBlitz);
    }

    public static int GetRequestedMultiPv(AppSettings settings, bool isBlitz)
    {
        ArgumentNullException.ThrowIfNull(settings);
        int configured = Math.Clamp(settings.MultiPvCount, 1, 6);
        return IsActive(settings, isBlitz)
            ? Math.Max(configured, Math.Clamp(settings.AntiDrawMultiPv, 1, 6))
            : configured;
    }

    public static int GetEffectiveMultiPv(AppSettings settings, bool isBlitz, bool useMultiPv) =>
        useMultiPv ? GetRequestedMultiPv(settings, isBlitz) : 1;

    public static bool ShouldUseStrictBestMove(
        AppSettings settings,
        bool humanizerActive,
        bool antiDrawSwitched)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return !humanizerActive || settings.FullStrength || antiDrawSwitched;
    }

    public static bool ShouldEnablePacing(AppSettings settings, bool humanizerActive)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return humanizerActive && settings.HumanPacingEnabled;
    }

    public static AntiDrawDecision Select(
        IReadOnlyList<CandidateMove> candidates,
        ChessPosition position,
        GameHistorySession history)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(history);
        if (candidates.Count == 0)
            return new AntiDrawDecision(candidates, false, "(none)", "(none)");

        CandidateMove primary = candidates.FirstOrDefault(c => c.MultiPvIndex == 1) ?? candidates[0];
        bool zeroCpDraw = !primary.IsMate && primary.ScoreCp == 0;
        bool immediateRepetition = history.WouldCauseThreefold(position, primary.Uci);
        if ((!zeroCpDraw && !immediateRepetition) || primary.EffectiveCp < 0)
            return KeepPrimary(candidates, primary);

        int minimumAlternativeCp = primary.EffectiveCp >= 60 ? 60 : -35;
        foreach (CandidateMove alternative in candidates)
        {
            if (string.Equals(alternative.Uci, primary.Uci, StringComparison.OrdinalIgnoreCase))
                continue;
            if (alternative.EffectiveCp < minimumAlternativeCp || alternative.EffectiveCp < -80)
                continue;
            if (!alternative.IsMate && alternative.ScoreCp == 0)
                continue;
            if (!ChessRules.TryApplyMove(position, alternative.Uci, out ChessPosition? next))
                continue;
            if (history.GetOccurrenceCount(next!) >= 2)
                continue;

            var reordered = new List<CandidateMove>(candidates.Count)
            {
                alternative with { MultiPvIndex = 1 }
            };
            foreach (CandidateMove candidate in candidates)
            {
                if (ReferenceEquals(candidate, alternative))
                    continue;
                reordered.Add(candidate with { MultiPvIndex = reordered.Count + 1 });
            }
            return new AntiDrawDecision(reordered, true, primary.Uci, alternative.Uci);
        }

        return KeepPrimary(candidates, primary);
    }

    private static AntiDrawDecision KeepPrimary(IReadOnlyList<CandidateMove> candidates, CandidateMove primary) =>
        new(candidates, false, primary.Uci, primary.Uci);
}
