using ChGhost.Core.Chess;
using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

/// <summary>
/// Resolves the authoritative expected opponent reply (ponder move) after final move selection,
/// ensuring that Anti-Draw or Humanizer move switches never ponder an incompatible reply.
/// </summary>
public static class PonderMoveResolver
{
    public static string? Resolve(
        ChessPosition? currentPosition,
        string? selectedMoveUci,
        string? engineBestMoveUci,
        string? enginePonderUci,
        IReadOnlyList<CandidateMove> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (currentPosition is null
            || string.IsNullOrWhiteSpace(selectedMoveUci)
            || selectedMoveUci == "(none)")
        {
            return null;
        }

        if (!ChessRules.TryApplyMove(currentPosition, selectedMoveUci, out ChessPosition? afterOurMove))
            return null;

        CandidateMove? chosenCandidate = candidates.FirstOrDefault(
            c => string.Equals(c.Uci, selectedMoveUci, StringComparison.OrdinalIgnoreCase));

        bool matchesEngineBestMove = !string.IsNullOrWhiteSpace(engineBestMoveUci)
            && string.Equals(selectedMoveUci, engineBestMoveUci, StringComparison.OrdinalIgnoreCase);

        string? candidatePonder = matchesEngineBestMove
            ? (!string.IsNullOrWhiteSpace(enginePonderUci) ? enginePonderUci : chosenCandidate?.PonderUci)
            : chosenCandidate?.PonderUci;

        if (string.IsNullOrWhiteSpace(candidatePonder) || candidatePonder == "(none)")
            return null;

        return ChessRules.TryApplyMove(afterOurMove!, candidatePonder, out _)
            ? candidatePonder
            : null;
    }
}
