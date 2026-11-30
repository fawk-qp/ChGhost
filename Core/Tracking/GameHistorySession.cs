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
