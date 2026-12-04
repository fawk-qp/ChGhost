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

/// <summary>
/// Thread-safe fallback cache storing valid streaming PV1 ponder replies keyed by played move
/// for the active search root, allowing ponder startup if the user acts on a streaming arrow
/// before bestmove completes or before a late bestmove switch.
/// </summary>
public sealed class StreamingPonderFallback
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _ponderByMoveUci = new(StringComparer.OrdinalIgnoreCase);
    private ChessPosition? _sourcePosition;
    private string? _latestMoveUci;

    public void Reset()
    {
        lock (_sync)
        {
            _sourcePosition = null;
            _latestMoveUci = null;
            _ponderByMoveUci.Clear();
        }
    }

    public void BeginSearch(ChessPosition sourcePosition)
    {
        ArgumentNullException.ThrowIfNull(sourcePosition);
        lock (_sync)
        {
            _sourcePosition = sourcePosition;
            _latestMoveUci = null;
            _ponderByMoveUci.Clear();
        }
    }

    public void RecordCandidate(ChessPosition sourcePosition, CandidateMove candidate)
    {
        ArgumentNullException.ThrowIfNull(sourcePosition);
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.MultiPvIndex != 1
            || string.IsNullOrWhiteSpace(candidate.Uci)
            || candidate.Uci == "(none)"
            || string.IsNullOrWhiteSpace(candidate.PonderUci)
            || candidate.PonderUci == "(none)")
        {
            return;
        }

        if (!ChessRules.TryApplyMove(sourcePosition, candidate.Uci, out ChessPosition? afterOurMove)
            || !ChessRules.TryApplyMove(afterOurMove!, candidate.PonderUci, out _))
        {
            return;
        }

        lock (_sync)
        {
            if (_sourcePosition is null || !ChessRules.HasSamePosition(_sourcePosition, sourcePosition))
            {
                _sourcePosition = sourcePosition;
                _latestMoveUci = null;
                _ponderByMoveUci.Clear();
            }

            _ponderByMoveUci[candidate.Uci] = candidate.PonderUci;
            _latestMoveUci = candidate.Uci;
        }
    }

    public bool TryResolveForPosition(ChessPosition postOurMovePosition, out string? ponderMove)
    {
        ArgumentNullException.ThrowIfNull(postOurMovePosition);
        ponderMove = null;

        ChessPosition? source;
        string? latestMove;
        List<KeyValuePair<string, string>> entries;
        lock (_sync)
        {
            if (_sourcePosition is null || _ponderByMoveUci.Count == 0)
                return false;

            source = _sourcePosition;
            latestMove = _latestMoveUci;
            entries = new List<KeyValuePair<string, string>>(_ponderByMoveUci);
        }

        if (!string.IsNullOrEmpty(latestMove))
        {
            int idx = entries.FindIndex(e => string.Equals(e.Key, latestMove, StringComparison.OrdinalIgnoreCase));
            if (idx > 0)
            {
                KeyValuePair<string, string> latest = entries[idx];
                entries.RemoveAt(idx);
                entries.Insert(0, latest);
            }
        }

        foreach (KeyValuePair<string, string> entry in entries)
        {
            if (!ChessRules.TryApplyMove(source, entry.Key, out ChessPosition? afterMove))
                continue;
            if (!ChessRules.HasSamePosition(afterMove!, postOurMovePosition))
                continue;
            if (!ChessRules.TryApplyMove(postOurMovePosition, entry.Value, out _))
                continue;

            ponderMove = entry.Value;
            return true;
        }

        return false;
    }
}
