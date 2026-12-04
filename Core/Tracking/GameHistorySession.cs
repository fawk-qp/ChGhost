using ChGhost.Core.Chess;
using ChGhost.Core.Engine;

namespace ChGhost.Core.Tracking;

public sealed class GameHistorySession
{
    private readonly List<string> _moves = new();
    private readonly Dictionary<string, int> _occurrences = new(StringComparer.Ordinal);

    public ChessPosition? Current { get; private set; }
    public ChessPosition? Initial { get; private set; }
    public IReadOnlyList<string> Moves => _moves;
    public int Generation { get; private set; }
    public bool IsRootedAtStandardStart => Initial is not null
        && string.Equals(Initial.ToFen(), ChessPosition.StandardStartFen, StringComparison.Ordinal);

    public string CacheSignature => Current is null || Initial is null
        ? $"{Generation}:empty"
        : string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{Generation}|{Initial.ToFen()}|{string.Join(' ', _moves)}|{ChessRules.GetRepetitionKey(Current)}={GetOccurrenceCount(Current)}");

    public void Reset()
    {
        Generation++;
        Current = null;
        Initial = null;
        _moves.Clear();
        _occurrences.Clear();
    }

    public void Update(string fullFen)
    {
        if (!ChessPosition.TryParse(fullFen, out ChessPosition? recognized))
        {
            Reset();
            return;
        }

        if (Current is null || Initial is null)
        {
            Anchor(recognized!);
            return;
        }

        if (ChessRules.HasSamePosition(Current, recognized!))
            return;

        string? matchedMove = null;
        ChessPosition? matchedPosition = null;
        foreach (string legalMove in ChessRules.GetLegalMoves(Current))
        {
            if (!ChessRules.TryApplyMove(Current, legalMove, out ChessPosition? next)
                || !ChessRules.HasSamePosition(next!, recognized!))
                continue;
            if (matchedMove is not null)
            {
                Anchor(recognized!);
                return;
            }
            matchedMove = legalMove;
            matchedPosition = next;
        }

        if (matchedMove is null || matchedPosition is null)
        {
            Anchor(recognized!);
            return;
        }

        _moves.Add(matchedMove);
        Current = recognized;
        AddOccurrence(Current!);
    }

    public int GetOccurrenceCount(ChessPosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        return _occurrences.TryGetValue(ChessRules.GetRepetitionKey(position), out int count) ? count : 0;
    }

    public bool WouldCauseThreefold(ChessPosition position, string uci)
    {
        ArgumentNullException.ThrowIfNull(position);
        return ChessRules.TryApplyMove(position, uci, out ChessPosition? next)
            && GetOccurrenceCount(next!) >= 2;
    }

    public string BuildPositionCommand(string currentFen) =>
        UciPositionCommandBuilder.Build(currentFen, Initial, _moves);

    /// <summary>
    /// Creates an immutable snapshot of repetition keys that have already occurred at least twice,
    /// safe for background read-only streaming checks without sharing mutable dictionary state.
    /// </summary>
    public IReadOnlySet<string> CreateTwiceSeenRepetitionKeys()
    {
        HashSet<string>? keys = null;
        foreach (KeyValuePair<string, int> pair in _occurrences)
        {
            if (pair.Value >= 2)
            {
                keys ??= new HashSet<string>(StringComparer.Ordinal);
                keys.Add(pair.Key);
            }
        }

        return keys is null ? EmptyReadOnlySet.Instance : keys;
    }

    /// <summary>
    /// Builds hypothetical position and UCI command state after applying <paramref name="ponderMoveUci"/>
    /// to the current tracked position without mutating the active session.
    /// </summary>
    public bool TryBuildHypotheticalPonderContext(
        string? ponderMoveUci,
        out ChessPosition? predictedPosition,
        out string? predictedPositionCommand,
        out string? predictedRepetitionKey)
    {
        predictedPosition = null;
        predictedPositionCommand = null;
        predictedRepetitionKey = null;

        if (Current is null || Initial is null || string.IsNullOrWhiteSpace(ponderMoveUci))
            return false;

        if (!ChessRules.TryApplyMove(Current, ponderMoveUci, out ChessPosition? next))
            return false;

        var hypotheticalMoves = new List<string>(_moves.Count + 1);
        hypotheticalMoves.AddRange(_moves);
        hypotheticalMoves.Add(ponderMoveUci);

        predictedPosition = next!;
        predictedPositionCommand = UciPositionCommandBuilder.Build(next!.ToFen(), Initial, hypotheticalMoves);
        predictedRepetitionKey = ChessRules.GetRepetitionKey(next);
        return true;
    }

    private sealed class EmptyReadOnlySet : IReadOnlySet<string>
    {
        public static EmptyReadOnlySet Instance { get; } = new();
        public int Count => 0;
        public bool Contains(string item) => false;
        public bool IsProperSubsetOf(IEnumerable<string> other) => other.Any();
        public bool IsProperSupersetOf(IEnumerable<string> other) => false;
        public bool IsSubsetOf(IEnumerable<string> other) => true;
        public bool IsSupersetOf(IEnumerable<string> other) => !other.Any();
        public bool Overlaps(IEnumerable<string> other) => false;
        public bool SetEquals(IEnumerable<string> other) => !other.Any();
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private void Anchor(ChessPosition position)
    {
        Generation++;
        Initial = position;
        Current = position;
        _moves.Clear();
        _occurrences.Clear();
        AddOccurrence(position);
    }

    private void AddOccurrence(ChessPosition position)
    {
        string key = ChessRules.GetRepetitionKey(position);
        _occurrences[key] = _occurrences.TryGetValue(key, out int count) ? count + 1 : 1;
    }
}
