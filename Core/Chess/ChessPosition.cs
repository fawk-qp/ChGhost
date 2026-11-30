using System.Globalization;
using System.Text;

namespace ChGhost.Core.Chess;

public sealed record ChessPosition
{
    public const string StandardStartFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

    public required char[,] Grid { get; init; }
    public required bool WhiteToMove { get; init; }
    public required string CastlingRights { get; init; }
    public required string EnPassantTarget { get; init; }
    public required int HalfmoveClock { get; init; }
    public required int FullmoveNumber { get; init; }

    public int PieceCount
    {
        get
        {
            int count = 0;
            for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                if (Grid[r, c] != '1')
                    count++;
            return count;
        }
    }

    public static bool TryParse(string? fen, out ChessPosition? position)
    {
        position = null;
        if (string.IsNullOrWhiteSpace(fen) || fen.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return false;

        string[] fields = fen.Split(' ', StringSplitOptions.None);
        if (fields.Length != 6 || fields.Any(string.IsNullOrWhiteSpace))
            return false;

        string[] rows = fields[0].Split('/');
        if (rows.Length != 8)
            return false;

        var grid = new char[8, 8];
        for (int r = 0; r < 8; r++)
        {
            int c = 0;
            foreach (char token in rows[r])
            {
                if (token is >= '1' and <= '8')
                {
                    int emptyCount = token - '0';
                    if (c + emptyCount > 8)
                        return false;
                    for (int i = 0; i < emptyCount; i++)
                        grid[r, c++] = '1';
                }
                else if (token is 'P' or 'N' or 'B' or 'R' or 'Q' or 'K'
                    or 'p' or 'n' or 'b' or 'r' or 'q' or 'k')
                {
                    if (c >= 8)
                        return false;
                    grid[r, c++] = token;
                }
                else
                {
                    return false;
                }
            }

            if (c != 8)
                return false;
        }

        if (fields[1] is not ("w" or "b"))
            return false;

        string rights = fields[2];
        if (rights != "-")
        {
            if (rights.Length == 0 || rights.Distinct().Count() != rights.Length
                || rights.Any(c => c is not ('K' or 'Q' or 'k' or 'q')))
                return false;
            rights = string.Concat(
                rights.Contains('K') ? "K" : "",
                rights.Contains('Q') ? "Q" : "",
                rights.Contains('k') ? "k" : "",
                rights.Contains('q') ? "q" : "");
        }

        string enPassant = fields[3];
        if (enPassant != "-"
            && (enPassant.Length != 2
                || enPassant[0] is < 'a' or > 'h'
                || enPassant[1] is not ('3' or '6')))
            return false;

        if (!int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int halfmove)
            || halfmove < 0
            || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out int fullmove)
            || fullmove < 1)
            return false;

        position = new ChessPosition
        {
            Grid = grid,
            WhiteToMove = fields[1] == "w",
            CastlingRights = rights,
            EnPassantTarget = enPassant,
            HalfmoveClock = halfmove,
            FullmoveNumber = fullmove
        };
        return true;
    }

    public string ToFen()
    {
        var placement = new StringBuilder(71);
        for (int r = 0; r < 8; r++)
        {
            int emptyCount = 0;
            for (int c = 0; c < 8; c++)
            {
                char piece = Grid[r, c];
                if (piece == '1')
                {
                    emptyCount++;
                    continue;
                }

                if (emptyCount > 0)
                {
                    placement.Append(emptyCount);
                    emptyCount = 0;
                }
                placement.Append(piece);
            }

            if (emptyCount > 0)
                placement.Append(emptyCount);
            if (r < 7)
                placement.Append('/');
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{placement} {(WhiteToMove ? 'w' : 'b')} {CastlingRights} {EnPassantTarget} {HalfmoveClock} {FullmoveNumber}");
    }
}
