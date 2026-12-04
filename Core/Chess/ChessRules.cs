using ChGhost.Core.Tracking;

namespace ChGhost.Core.Chess;

public static class ChessRules
{
    private static readonly (int R, int C)[] KnightOffsets =
    {
        (-2, -1), (-2, 1), (-1, -2), (-1, 2),
        (1, -2), (1, 2), (2, -1), (2, 1)
    };

    private static readonly (int R, int C)[] KingOffsets =
    {
        (-1, -1), (-1, 0), (-1, 1), (0, -1),
        (0, 1), (1, -1), (1, 0), (1, 1)
    };

    private static readonly (int R, int C)[] RookDirections = { (-1, 0), (1, 0), (0, -1), (0, 1) };
    private static readonly (int R, int C)[] BishopDirections = { (-1, -1), (-1, 1), (1, -1), (1, 1) };
    private static readonly char[] Promotions = { 'q', 'r', 'b', 'n' };

    public static IReadOnlyList<string> GetLegalMoves(ChessPosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        var legalMoves = new List<string>(40);
        foreach (string uci in GeneratePseudoLegalMoves(position))
        {
            if (TryApplyPseudoLegalMove(position, uci, out ChessPosition? next)
                && IsKingSafe(next!, position.WhiteToMove))
            {
                legalMoves.Add(uci);
            }
        }
        return legalMoves;
    }

    public static bool TryApplyMove(ChessPosition position, string? uci, out ChessPosition? next)
    {
        ArgumentNullException.ThrowIfNull(position);
        next = null;
        if (!IsValidUci(uci))
            return false;

        string normalized = uci!;
        bool found = false;
        foreach (string legalMove in GeneratePseudoLegalMoves(position))
        {
            if (!string.Equals(legalMove, normalized, StringComparison.Ordinal))
                continue;
            found = true;
            break;
        }

        if (!found || !TryApplyPseudoLegalMove(position, normalized, out next)
            || !IsKingSafe(next!, position.WhiteToMove))
        {
            next = null;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Applies a move already obtained from <see cref="GetLegalMoves"/> without re-enumerating
    /// pseudo-legal moves, avoiding O(N^2) overhead inside multi-ply search loops.
    /// </summary>
    internal static bool TryApplyValidatedMove(ChessPosition position, string uci, out ChessPosition? next)
    {
        ArgumentNullException.ThrowIfNull(position);
        if (!TryApplyPseudoLegalMove(position, uci, out next))
            return false;
        if (!IsKingSafe(next!, position.WhiteToMove))
        {
            next = null;
            return false;
        }
        return true;
    }

    internal static (int FromR, int FromC, int ToR, int ToC) DecodeUciSquares(string uci) =>
        Decode(uci);

    public static string GetRepetitionKey(ChessPosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        string[] fields = position.ToFen().Split(' ');
        string effectiveEnPassant = "-";
        if (position.EnPassantTarget != "-")
        {
            foreach (string uci in GetLegalMoves(position))
            {
                if (!string.Equals(uci.Substring(2, 2), position.EnPassantTarget, StringComparison.Ordinal))
                    continue;

                (int fromR, int fromC, int toR, int toC) = Decode(uci);
                char piece = position.Grid[fromR, fromC];
                if (char.ToUpperInvariant(piece) == 'P'
                    && fromC != toC
                    && position.Grid[toR, toC] == '1')
                {
                    effectiveEnPassant = position.EnPassantTarget;
                    break;
                }
            }
        }

        return $"{fields[0]} {fields[1]} {fields[2]} {effectiveEnPassant}";
    }

    public static bool HasSamePosition(ChessPosition first, ChessPosition second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return string.Equals(GetRepetitionKey(first), GetRepetitionKey(second), StringComparison.Ordinal);
    }

    private static IEnumerable<string> GeneratePseudoLegalMoves(ChessPosition position)
    {
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                char piece = position.Grid[r, c];
                if (piece == '1' || char.IsUpper(piece) != position.WhiteToMove)
                    continue;

                switch (char.ToUpperInvariant(piece))
                {
                    case 'P':
                        foreach (string move in GeneratePawnMoves(position, r, c))
                            yield return move;
                        break;
                    case 'N':
                        foreach (string move in GenerateStepMoves(position, r, c, KnightOffsets))
                            yield return move;
                        break;
                    case 'B':
                        foreach (string move in GenerateSlidingMoves(position, r, c, BishopDirections))
                            yield return move;
                        break;
                    case 'R':
                        foreach (string move in GenerateSlidingMoves(position, r, c, RookDirections))
                            yield return move;
                        break;
                    case 'Q':
                        foreach (string move in GenerateSlidingMoves(position, r, c, RookDirections))
                            yield return move;
                        foreach (string move in GenerateSlidingMoves(position, r, c, BishopDirections))
                            yield return move;
                        break;
                    case 'K':
                        foreach (string move in GenerateStepMoves(position, r, c, KingOffsets))
                            yield return move;
                        foreach (string move in GenerateCastlingMoves(position, r, c))
                            yield return move;
                        break;
                }
            }
        }
    }

    private static IEnumerable<string> GeneratePawnMoves(ChessPosition position, int r, int c)
    {
        char pawn = position.Grid[r, c];
        bool white = pawn == 'P';
        int direction = white ? -1 : 1;
        int startR = white ? 6 : 1;
        int promotionR = white ? 0 : 7;
        int enPassantTargetR = white ? 2 : 5;
        int oneR = r + direction;

        if (IsInside(oneR, c) && position.Grid[oneR, c] == '1')
        {
            foreach (string move in WithPromotions(r, c, oneR, c, promotionR))
                yield return move;

            int twoR = r + 2 * direction;
            if (r == startR && position.Grid[twoR, c] == '1')
                yield return Encode(r, c, twoR, c);
        }

        for (int dc = -1; dc <= 1; dc += 2)
        {
            int toR = r + direction;
            int toC = c + dc;
            if (!IsInside(toR, toC))
                continue;

            char target = position.Grid[toR, toC];
            bool capture = target != '1' && char.IsUpper(target) != white;
            bool enPassant = toR == enPassantTargetR
                && target == '1'
                && string.Equals(ToSquare(toR, toC), position.EnPassantTarget, StringComparison.Ordinal)
                && position.Grid[r, toC] == (white ? 'p' : 'P');
            if (!capture && !enPassant)
                continue;

            foreach (string move in WithPromotions(r, c, toR, toC, promotionR))
                yield return move;
        }
    }

    private static IEnumerable<string> WithPromotions(int fromR, int fromC, int toR, int toC, int promotionR)
    {
        if (toR == promotionR)
        {
            foreach (char promotion in Promotions)
                yield return Encode(fromR, fromC, toR, toC, promotion);
        }
        else
        {
            yield return Encode(fromR, fromC, toR, toC);
        }
    }

    private static IEnumerable<string> GenerateStepMoves(
        ChessPosition position,
        int r,
        int c,
        IEnumerable<(int R, int C)> offsets)
    {
        char piece = position.Grid[r, c];
        bool white = char.IsUpper(piece);
        foreach ((int dr, int dc) in offsets)
        {
            int toR = r + dr;
            int toC = c + dc;
            if (!IsInside(toR, toC))
                continue;
            char target = position.Grid[toR, toC];
            if (target == '1' || char.IsUpper(target) != white)
                yield return Encode(r, c, toR, toC);
        }
    }

    private static IEnumerable<string> GenerateSlidingMoves(
        ChessPosition position,
        int r,
        int c,
        IEnumerable<(int R, int C)> directions)
    {
        char piece = position.Grid[r, c];
        bool white = char.IsUpper(piece);
        foreach ((int dr, int dc) in directions)
        {
            int toR = r + dr;
            int toC = c + dc;
            while (IsInside(toR, toC))
            {
                char target = position.Grid[toR, toC];
                if (target == '1')
                {
                    yield return Encode(r, c, toR, toC);
                }
                else
                {
                    if (char.IsUpper(target) != white)
                        yield return Encode(r, c, toR, toC);
                    break;
                }
                toR += dr;
                toC += dc;
            }
        }
    }

    private static IEnumerable<string> GenerateCastlingMoves(ChessPosition position, int r, int c)
    {
        bool white = position.WhiteToMove;
        int homeR = white ? 7 : 0;
        char king = white ? 'K' : 'k';
        char rook = white ? 'R' : 'r';
        if (r != homeR || c != 4 || position.Grid[homeR, 4] != king)
            yield break;

        string kingSideRight = white ? "K" : "k";
        if (position.CastlingRights.Contains(kingSideRight, StringComparison.Ordinal)
            && position.Grid[homeR, 7] == rook
            && position.Grid[homeR, 5] == '1'
            && position.Grid[homeR, 6] == '1'
            && !FenLegalityValidator.IsSquareAttacked(position.Grid, homeR, 4, !white)
            && !FenLegalityValidator.IsSquareAttacked(position.Grid, homeR, 5, !white))
        {
            yield return Encode(homeR, 4, homeR, 6);
        }

        string queenSideRight = white ? "Q" : "q";
        if (position.CastlingRights.Contains(queenSideRight, StringComparison.Ordinal)
            && position.Grid[homeR, 0] == rook
            && position.Grid[homeR, 1] == '1'
            && position.Grid[homeR, 2] == '1'
            && position.Grid[homeR, 3] == '1'
            && !FenLegalityValidator.IsSquareAttacked(position.Grid, homeR, 4, !white)
            && !FenLegalityValidator.IsSquareAttacked(position.Grid, homeR, 3, !white))
        {
            yield return Encode(homeR, 4, homeR, 2);
        }
    }

    private static bool TryApplyPseudoLegalMove(ChessPosition position, string uci, out ChessPosition? next)
    {
        next = null;
        if (!IsValidUci(uci))
            return false;

        (int fromR, int fromC, int toR, int toC) = Decode(uci);
        char piece = position.Grid[fromR, fromC];
        if (piece == '1' || char.IsUpper(piece) != position.WhiteToMove)
            return false;

        char target = position.Grid[toR, toC];
        if (target != '1' && char.IsUpper(target) == position.WhiteToMove)
            return false;

        char upper = char.ToUpperInvariant(piece);
        bool white = position.WhiteToMove;
        int promotionR = white ? 0 : 7;
        char? promotion = uci.Length == 5 ? uci[4] : null;
        if (upper == 'P' && toR == promotionR)
        {
            if (promotion is null)
                return false;
        }
        else if (promotion is not null)
        {
            return false;
        }

        var grid = (char[,])position.Grid.Clone();
        bool enPassant = upper == 'P'
            && fromC != toC
            && target == '1'
            && string.Equals(ToSquare(toR, toC), position.EnPassantTarget, StringComparison.Ordinal)
            && grid[fromR, toC] == (white ? 'p' : 'P');
        bool castling = upper == 'K' && fromC == 4 && Math.Abs(toC - fromC) == 2 && fromR == toR;

        grid[fromR, fromC] = '1';
        grid[toR, toC] = promotion is null
            ? piece
            : white ? char.ToUpperInvariant(promotion.Value) : promotion.Value;
        if (enPassant)
            grid[fromR, toC] = '1';
        if (castling)
        {
            int rookFromC = toC == 6 ? 7 : 0;
            int rookToC = toC == 6 ? 5 : 3;
            char rook = grid[fromR, rookFromC];
            if (rook != (white ? 'R' : 'r'))
                return false;
            grid[fromR, rookFromC] = '1';
            grid[fromR, rookToC] = rook;
        }

        string rights = position.CastlingRights;
        if (upper == 'K')
            rights = RemoveRights(rights, white ? "KQ" : "kq");
        if (upper == 'R')
        {
            if (fromR == 7 && fromC == 0) rights = RemoveRights(rights, "Q");
            if (fromR == 7 && fromC == 7) rights = RemoveRights(rights, "K");
            if (fromR == 0 && fromC == 0) rights = RemoveRights(rights, "q");
            if (fromR == 0 && fromC == 7) rights = RemoveRights(rights, "k");
        }
        if (target == 'R' && toR == 7 && toC == 0) rights = RemoveRights(rights, "Q");
        if (target == 'R' && toR == 7 && toC == 7) rights = RemoveRights(rights, "K");
        if (target == 'r' && toR == 0 && toC == 0) rights = RemoveRights(rights, "q");
        if (target == 'r' && toR == 0 && toC == 7) rights = RemoveRights(rights, "k");
        if (rights.Length == 0)
            rights = "-";

        string enPassantTarget = "-";
        if (upper == 'P' && fromC == toC && Math.Abs(toR - fromR) == 2)
            enPassantTarget = ToSquare((fromR + toR) / 2, fromC);

        next = position with
        {
            Grid = grid,
            WhiteToMove = !position.WhiteToMove,
            CastlingRights = rights,
            EnPassantTarget = enPassantTarget,
            HalfmoveClock = upper == 'P' || target != '1' || enPassant ? 0 : position.HalfmoveClock + 1,
            FullmoveNumber = position.FullmoveNumber + (position.WhiteToMove ? 0 : 1)
        };
        return true;
    }

    private static bool IsKingSafe(ChessPosition position, bool whiteKing)
    {
        char king = whiteKing ? 'K' : 'k';
        for (int r = 0; r < 8; r++)
        for (int c = 0; c < 8; c++)
            if (position.Grid[r, c] == king)
                return !FenLegalityValidator.IsSquareAttacked(position.Grid, r, c, !whiteKing);
        return false;
    }

    private static string RemoveRights(string rights, string removed)
    {
        if (rights == "-")
            return string.Empty;
        return string.Concat(rights.Where(c => !removed.Contains(c, StringComparison.Ordinal)));
    }

    private static bool IsValidUci(string? uci)
    {
        if (uci is null || uci.Length is not (4 or 5))
            return false;
        for (int i = 0; i < 4; i += 2)
            if (uci[i] is < 'a' or > 'h' || uci[i + 1] is < '1' or > '8')
                return false;
        return uci.Length == 4 || uci[4] is 'q' or 'r' or 'b' or 'n';
    }

    private static (int FromR, int FromC, int ToR, int ToC) Decode(string uci) =>
        (8 - (uci[1] - '0'), uci[0] - 'a', 8 - (uci[3] - '0'), uci[2] - 'a');

    private static string Encode(int fromR, int fromC, int toR, int toC, char? promotion = null) =>
        string.Concat(ToSquare(fromR, fromC), ToSquare(toR, toC), promotion?.ToString() ?? string.Empty);

    private static string ToSquare(int r, int c) =>
        string.Create(2, (r, c), static (span, state) =>
        {
            span[0] = (char)('a' + state.c);
            span[1] = (char)('8' - state.r);
        });

    private static bool IsInside(int r, int c) => r is >= 0 and < 8 && c is >= 0 and < 8;
}
