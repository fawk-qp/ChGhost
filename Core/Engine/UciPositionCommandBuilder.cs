using ChGhost.Core.Chess;

namespace ChGhost.Core.Engine;

public static class UciPositionCommandBuilder
{
    public static string Build(
        string currentFen,
        ChessPosition? initial,
        IReadOnlyList<string>? moves)
    {
        string fallback = $"position fen {currentFen}";
        if (!ChessPosition.TryParse(currentFen, out ChessPosition? current) || initial is null)
            return fallback;

        ChessPosition replay = initial;
        if (moves is not null)
        {
            foreach (string move in moves)
            {
                if (!ChessRules.TryApplyMove(replay, move, out ChessPosition? next))
                    return fallback;
                replay = next!;
            }
        }

        if (!ChessRules.HasSamePosition(replay, current!))
            return fallback;

        string root = string.Equals(initial.ToFen(), ChessPosition.StandardStartFen, StringComparison.Ordinal)
            ? "position startpos"
            : $"position fen {initial.ToFen()}";
        return moves is { Count: > 0 }
            ? $"{root} moves {string.Join(' ', moves)}"
            : root;
    }
}
