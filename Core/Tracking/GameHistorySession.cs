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
            if (recognized!.WhiteToMove == Current.WhiteToMove
                && TryMatchTwoPlyTransition(
                    Current,
                    recognized,
                    out string? firstMove,
                    out ChessPosition? midPosition,
                    out string? secondMove))
            {
                _moves.Add(firstMove!);
                AddOccurrence(midPosition!);
                _moves.Add(secondMove!);
                Current = recognized;
                AddOccurrence(Current);
                return;
            }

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

    private static bool TryMatchTwoPlyTransition(
        ChessPosition current,
        ChessPosition recognized,
        out string? firstMove,
        out ChessPosition? midPosition,
        out string? secondMove)
    {
        firstMove = null;
        midPosition = null;
        secondMove = null;

        if (CountDiffSquares(current.Grid, recognized.Grid) is < 2 or > 8)
            return false;

        string? foundFirst = null;
        ChessPosition? foundMid = null;
        string? foundSecond = null;

        foreach (string m1 in ChessRules.GetLegalMoves(current))
        {
            if (!ChessRules.TryApplyValidatedMove(current, m1, out ChessPosition? mid))
                continue;
            int midDiff = CountDiffSquares(mid!.Grid, recognized.Grid);
            if (midDiff is < 2 or > 4)
                continue;

            foreach (string m2 in ChessRules.GetLegalMoves(mid))
            {
                (int fromR, int fromC, int toR, int toC) = ChessRules.DecodeUciSquares(m2);
                if (mid.Grid[fromR, fromC] == recognized.Grid[fromR, fromC]
                    || mid.Grid[toR, toC] == recognized.Grid[toR, toC]
                    || recognized.Grid[fromR, fromC] != '1')
                {
                    continue;
                }

                if (!ChessRules.TryApplyValidatedMove(mid, m2, out ChessPosition? next))
                    continue;
                if (!GridsEqual(next!.Grid, recognized.Grid)
                    || !ChessRules.HasSamePosition(next, recognized))
                {
                    continue;
                }

                if (foundFirst is not null)
                    return false;

                foundFirst = m1;
                foundMid = mid;
                foundSecond = m2;
            }
        }

        if (foundFirst is null || foundMid is null || foundSecond is null)
            return false;

        firstMove = foundFirst;
        midPosition = foundMid;
        secondMove = foundSecond;
        return true;
    }

    private static int CountDiffSquares(char[,] a, char[,] b)
    {
        int diff = 0;
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                if (a[r, c] != b[r, c])
                    diff++;
        return diff;
    }

    private static bool GridsEqual(char[,] a, char[,] b)
    {
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                if (a[r, c] != b[r, c])
                    return false;
        return true;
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
