using System.Text;
using ChGhost.Core.Models;

namespace ChGhost.Core.Tracking;

public sealed class GameStateTracker
{
    public const int DefaultRequiredStableFrames = 3;
    public const int RapidRequiredStableFrames = 2;
    public static readonly TimeSpan DefaultMinTransitionDwell = TimeSpan.FromMilliseconds(220);
    public static readonly TimeSpan BlitzMinTransitionDwell = TimeSpan.FromMilliseconds(65);
    internal const double UncertainTransitionMinConfidence = 0.55;
    internal const double UncertainTransitionMeanConfidence = 0.80;

    private static readonly char[] PieceTypes =
        { 'P', 'N', 'B', 'R', 'Q', 'K', 'p', 'n', 'b', 'r', 'q', 'k' };

    private readonly TimeProvider _timeProvider;
    private int _requiredStableFrames;
    private TimeSpan _minTransitionDwell;

    private char[,]? _confirmedGrid;
    private string _pendingRawFen = "";
    private int _pendingRawStreak;
    private DateTimeOffset _pendingFirstSeenUtc;
    private string _lastStableFen = "";
    private string _lastConfirmedRawFen = "";
    private bool _isWaitingForOpponent;
    private readonly ChessHistoryTracker _history = new();

    public GameStateTracker(
        TimeProvider? timeProvider = null,
        int requiredStableFrames = DefaultRequiredStableFrames,
        TimeSpan? minTransitionDwell = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requiredStableFrames = Math.Max(1, requiredStableFrames);
        _minTransitionDwell = minTransitionDwell.HasValue && minTransitionDwell.Value > TimeSpan.Zero
            ? minTransitionDwell.Value
            : TimeSpan.Zero;
    }

    public int RequiredStableFrames => _requiredStableFrames;
    public TimeSpan MinTransitionDwell => _minTransitionDwell;
    public bool HasPendingTransition { get; private set; }

    public static int GetRequiredStableFrames(bool isBlitzMode) =>
        isBlitzMode ? DefaultRequiredStableFrames : RapidRequiredStableFrames;

    public static TimeSpan GetMinTransitionDwell(bool isBlitzMode) =>
        isBlitzMode ? BlitzMinTransitionDwell : DefaultMinTransitionDwell;

    public void SetRequiredStableFrames(int requiredStableFrames)
    {
        _requiredStableFrames = Math.Max(1, requiredStableFrames);
    }

    public void SetMinTransitionDwell(TimeSpan minTransitionDwell)
    {
        _minTransitionDwell = minTransitionDwell > TimeSpan.Zero
            ? minTransitionDwell
            : TimeSpan.Zero;
    }

    public void Reset()
    {
        _confirmedGrid = null;
        ResetPendingTransition();
        _lastStableFen = "";
        _lastConfirmedRawFen = "";
        _isWaitingForOpponent = false;
        _history.Reset();
    }

    public void ResetPendingTransition()
    {
        HasPendingTransition = false;
        _pendingRawFen = "";
        _pendingRawStreak = 0;
        _pendingFirstSeenUtc = default;
    }

    internal void PrimeDebouncedFen(string rawFen)
    {
        HasPendingTransition = true;
        _pendingRawFen = rawFen;
        _pendingRawStreak = _requiredStableFrames + 1;
        _pendingFirstSeenUtc = _timeProvider.GetUtcNow() - _minTransitionDwell;
    }

    private static TrackingUpdate CreateDebouncedUpdate(char[,] rawGrid) => new()
    {
        Grid = (char[,])rawGrid.Clone(),
        StableFen = "",
        CastlingRights = "-",
        IsDebounced = true
    };

    public TrackingUpdate Update(BoardRecognitionResult recognition, bool forceCalculate, bool playAsBlack)
    {
        ArgumentNullException.ThrowIfNull(recognition);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        HasPendingTransition = true;

        if (!forceCalculate)
        {
            if (!string.Equals(recognition.RawFen, _pendingRawFen, StringComparison.Ordinal))
            {
                _pendingRawFen = recognition.RawFen;
                _pendingRawStreak = 1;
                _pendingFirstSeenUtc = now;
                return CreateDebouncedUpdate(recognition.RawGrid);
            }

            if (_pendingRawStreak < int.MaxValue)
                _pendingRawStreak++;

            int requiredFrames = _requiredStableFrames;
            bool changingFromConfirmed = _confirmedGrid != null
                && !string.Equals(recognition.RawFen, _lastConfirmedRawFen, StringComparison.Ordinal);

            if (changingFromConfirmed
                && (recognition.MinConfidence < UncertainTransitionMinConfidence
                    || recognition.MeanConfidence < UncertainTransitionMeanConfidence))
            {
                requiredFrames = _requiredStableFrames + 1;
            }

            if (_pendingRawStreak < requiredFrames)
                return CreateDebouncedUpdate(recognition.RawGrid);

            if (_minTransitionDwell > TimeSpan.Zero && now - _pendingFirstSeenUtc < _minTransitionDwell)
                return CreateDebouncedUpdate(recognition.RawGrid);
        }
        else
        {
            _pendingRawFen = recognition.RawFen;
            _pendingRawStreak = _requiredStableFrames + 1;
            _pendingFirstSeenUtc = now - _minTransitionDwell;
        }

        bool isStartingPosition = ChessHistoryTracker.IsStartingPosition(recognition.RawGrid);
        if (!forceCalculate && !isStartingPosition && _confirmedGrid != null
            && (HasUnconsumedPromotionPawn(_confirmedGrid, recognition.RawGrid, isWhite: true)
                || HasUnconsumedPromotionPawn(_confirmedGrid, recognition.RawGrid, isWhite: false)))
        {
            return CreateDebouncedUpdate(recognition.RawGrid);
        }
        var tracked = StabilizeGridWithTracking(
            recognition.RawGrid,
            recognition.ClassScores,
            isStartingPosition,
            forceCalculate,
            out bool hasDeferredChanges);
        if (tracked.IsIncompleteDeparture)
            return CreateDebouncedUpdate(recognition.RawGrid);

        char[,] stableGrid = tracked.Grid;
        if (!forceCalculate
            && _confirmedGrid != null
            && _pendingRawStreak < _requiredStableFrames + 2
            && !isStartingPosition
            && HasImpossibleMaterialGrowth(_confirmedGrid, stableGrid))
        {
            return CreateDebouncedUpdate(recognition.RawGrid);
        }

        for (int c = 0; c < 8; c++)
        {
            if (stableGrid[0, c] == 'P')
                stableGrid[0, c] = BestPieceFromScores(recognition.ClassScores, 0, c, isWhite: true, allowPawn: false, allowKing: true);
            if (stableGrid[0, c] == 'p')
                stableGrid[0, c] = BestPieceFromScores(recognition.ClassScores, 0, c, isWhite: false, allowPawn: false, allowKing: true);
            if (stableGrid[7, c] == 'P')
                stableGrid[7, c] = BestPieceFromScores(recognition.ClassScores, 7, c, isWhite: true, allowPawn: false, allowKing: true);
            if (stableGrid[7, c] == 'p')
                stableGrid[7, c] = BestPieceFromScores(recognition.ClassScores, 7, c, isWhite: false, allowPawn: false, allowKing: true);
        }

        bool allowKingRestoration = _confirmedGrid == null || forceCalculate;
        EnforceKingConstraint(stableGrid, recognition.ClassScores, isWhite: true, tracked.LockedWhiteKing, allowKingRestoration);
        EnforceKingConstraint(stableGrid, recognition.ClassScores, isWhite: false, tracked.LockedBlackKing, allowKingRestoration);
        EnforcePawnCap(stableGrid, recognition.ClassScores, isWhite: true);
        EnforcePawnCap(stableGrid, recognition.ClassScores, isWhite: false);

        int whiteKings = 0;
        int blackKings = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                if (stableGrid[r, c] == 'K') whiteKings++;
                if (stableGrid[r, c] == 'k') blackKings++;
            }
        }

        string stableFen = GridToFen(stableGrid);
        string castlingRights = DetectCastlingRights(stableGrid);
        if (whiteKings != 1 || blackKings != 1)
        {
            return new TrackingUpdate
            {
                Grid = stableGrid,
                StableFen = stableFen,
                CastlingRights = castlingRights,
                IsValid = false,
                WhiteKings = whiteKings,
                BlackKings = blackKings
            };
        }

        if (!forceCalculate && stableFen == _lastStableFen)
        {
            // A suppressed arrival or reclassification can still settle on a later frame.
            HasPendingTransition = hasDeferredChanges;
            if (!HasPendingTransition)
                _lastConfirmedRawFen = recognition.RawFen;
            ChessHistorySnapshot unchangedHistory = _history.Update(stableGrid);
            return new TrackingUpdate
            {
                Grid = stableGrid,
                StableFen = stableFen,
                CastlingRights = unchangedHistory.CastlingFen,
                EnPassantTarget = unchangedHistory.EnPassantTarget,
                HalfmoveClock = unchangedHistory.HalfmoveClock,
                FullmoveNumber = unchangedHistory.FullmoveNumber,
                IsUnchanged = true,
                IsWaitingForOpponent = _isWaitingForOpponent,
                WhiteToMove = unchangedHistory.WhiteToMove,
                WhiteKings = whiteKings,
                BlackKings = blackKings,
                Confidence = unchangedHistory.Confidence
            };
        }

        bool waitingForOpponent = false;
        bool shouldCalculateMove = true;
        if (!forceCalculate && _confirmedGrid != null)
        {
            bool opponentMoved = false;
            bool iMoved = false;

            for (int r = 0; r < 8; r++)
            {
                for (int c = 0; c < 8; c++)
                {
                    char oldCell = _confirmedGrid[r, c];
                    char newCell = stableGrid[r, c];
                    if (oldCell != newCell && newCell != '1')
                    {
                        bool isWhitePiece = char.IsUpper(newCell);
                        bool isMyPiece = playAsBlack ? !isWhitePiece : isWhitePiece;
                        if (isMyPiece) iMoved = true;
                        else opponentMoved = true;
                    }
                }
            }

            if (iMoved && !opponentMoved)
            {
                waitingForOpponent = true;
                shouldCalculateMove = false;
            }
            else if (iMoved && opponentMoved)
            {
                // Два полухода за один интервал: сохраняем прежнюю очередь
                // ("мой ход -> ответ соперника" запускает расчёт; "соперник -> мой премув" ждёт соперника).
                waitingForOpponent = _isWaitingForOpponent;
                shouldCalculateMove = !_isWaitingForOpponent;
            }
            else
            {
                shouldCalculateMove = opponentMoved || (!iMoved && !opponentMoved);
            }
        }

        if (!forceCalculate)
        {
            if (!isStartingPosition && _confirmedGrid != null
                && (CountPieceTypeGrowth(_confirmedGrid, stableGrid, isWhite: true) >= 2
                    || CountPieceTypeGrowth(_confirmedGrid, stableGrid, isWhite: false) >= 2))
            {
                return new TrackingUpdate
                {
                    Grid = stableGrid,
                    StableFen = stableFen,
                    CastlingRights = castlingRights,
                    IsValid = true,
                    IsIllegalPosition = true,
                    IllegalReason = "Одновременное появление нескольких фигур одного цвета.",
                    WhiteKings = whiteKings,
                    BlackKings = blackKings
                };
            }

            bool whiteToMoveAfterTransition = waitingForOpponent ? playAsBlack : !playAsBlack;
            var (isLegal, illegalReason) = FenLegalityValidator.Validate(stableGrid, whiteToMoveAfterTransition);
            if (!isLegal)
            {
                return new TrackingUpdate
                {
                    Grid = stableGrid,
                    StableFen = stableFen,
                    CastlingRights = castlingRights,
                    IsValid = true,
                    IsIllegalPosition = true,
                    IllegalReason = illegalReason,
                    WhiteKings = whiteKings,
                    BlackKings = blackKings
                };
            }
        }

        ChessHistorySnapshot history = _history.Update(stableGrid);
        if (history.WhiteToMove.HasValue)
        {
            waitingForOpponent = playAsBlack == history.WhiteToMove.Value;
            shouldCalculateMove = !waitingForOpponent;
        }

        if (!hasDeferredChanges)
            _lastConfirmedRawFen = recognition.RawFen;
        HasPendingTransition = hasDeferredChanges;
        _lastStableFen = stableFen;
        _confirmedGrid = stableGrid;
        _isWaitingForOpponent = waitingForOpponent;
        return new TrackingUpdate
        {
            Grid = stableGrid,
            StableFen = stableFen,
            CastlingRights = history.CastlingFen,
            EnPassantTarget = history.EnPassantTarget,
            HalfmoveClock = history.HalfmoveClock,
            FullmoveNumber = history.FullmoveNumber,
            IsWaitingForOpponent = waitingForOpponent,
            ShouldCalculateMove = shouldCalculateMove,
            WhiteToMove = history.WhiteToMove,
            WhiteKings = whiteKings,
            BlackKings = blackKings,
            Confidence = history.Confidence
        };
    }

    public static string GridToFen(char[,] grid)
    {
        StringBuilder sb = new();
        for (int r = 0; r < 8; r++)
        {
            int emptyCount = 0;
            for (int c = 0; c < 8; c++)
            {
                if (grid[r, c] == '1') emptyCount++;
                else
                {
                    if (emptyCount > 0) { sb.Append(emptyCount); emptyCount = 0; }
                    sb.Append(grid[r, c]);
                }
            }
            if (emptyCount > 0) sb.Append(emptyCount);
            if (r < 7) sb.Append('/');
        }
        return sb.ToString();
    }

    public static string DetectCastlingRights(char[,] grid)
    {
        StringBuilder rights = new();
        if (grid[7, 4] == 'K')
        {
            if (grid[7, 7] == 'R') rights.Append('K');
            if (grid[7, 0] == 'R') rights.Append('Q');
        }
        if (grid[0, 4] == 'k')
        {
            if (grid[0, 7] == 'r') rights.Append('k');
            if (grid[0, 0] == 'r') rights.Append('q');
        }
        return rights.Length > 0 ? rights.ToString() : "-";
    }

    private (char[,] Grid, Square? LockedWhiteKing, Square? LockedBlackKing, bool IsIncompleteDeparture)
        StabilizeGridWithTracking(
            char[,] rawGrid,
            double[,,] classScores,
            bool isStartingPosition,
            bool forceCalculate,
            out bool hasDeferredChanges)
    {
        hasDeferredChanges = false;
        if (_confirmedGrid == null || isStartingPosition)
            return ((char[,])rawGrid.Clone(), null, null, false);

        char[,] stabilized = (char[,])rawGrid.Clone();
        bool deferCorrections = !forceCalculate && _pendingRawStreak < _requiredStableFrames + 2;
        Square? lockedWK = null;
        Square? lockedBK = null;
        var departed = new List<(int Row, int Col, char Piece)>();
        var arrived = new List<(int Row, int Col, char DetectedPiece, char PreviousPiece)>();
        var recoloredOccupied = new List<(int Row, int Col, char DetectedPiece, char PreviousPiece)>();

        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                char oldPiece = _confirmedGrid[r, c];
                char newPiece = rawGrid[r, c];

                if (oldPiece == newPiece)
                {
                    if (oldPiece == 'K') lockedWK = new Square(r, c);
                    if (oldPiece == 'k') lockedBK = new Square(r, c);
                    continue;
                }

                if (oldPiece != '1' && newPiece == '1')
                {
                    departed.Add((r, c, oldPiece));
                }
                else if (oldPiece == '1' && newPiece != '1')
                {
                    arrived.Add((r, c, newPiece, oldPiece));
                }
                else if (oldPiece != '1' && newPiece != '1')
                {
                    if (oldPiece == 'K' || oldPiece == 'k')
                    {
                        stabilized[r, c] = oldPiece;
                        if (oldPiece == 'K') lockedWK = new Square(r, c);
                        if (oldPiece == 'k') lockedBK = new Square(r, c);
                    }
                    else if (char.IsUpper(oldPiece) == char.IsUpper(newPiece))
                    {
                        int newClassIndex = Array.IndexOf(PieceTypes, newPiece) + 1;
                        int oldClassIndex = Array.IndexOf(PieceTypes, oldPiece) + 1;
                        double newScore = classScores[r, c, newClassIndex];
                        double oldScore = classScores[r, c, oldClassIndex];
                        bool acceptHighConfidenceCorrection = oldPiece != 'K' && oldPiece != 'k'
                            && newPiece != 'K' && newPiece != 'k'
                            && _pendingRawStreak >= _requiredStableFrames + 2
                            && newScore >= 0.90
                            && newScore - oldScore >= 0.50;
                        if (!acceptHighConfidenceCorrection)
                        {
                            stabilized[r, c] = oldPiece;
                            if (deferCorrections && newPiece is not ('K' or 'k'))
                                hasDeferredChanges = true;
                        }
                        if (oldPiece != newPiece)
                            recoloredOccupied.Add((r, c, newPiece, oldPiece));
                    }
                    else
                    {
                        arrived.Add((r, c, newPiece, oldPiece));
                    }
                }
            }
        }

        if (departed.Count == 1 && arrived.Count == 0 && recoloredOccupied.Count == 1
            && char.IsUpper(departed[0].Piece) != char.IsUpper(recoloredOccupied[0].PreviousPiece))
        {
            var candidate = recoloredOccupied[0];
            arrived.Add((candidate.Row, candidate.Col, candidate.DetectedPiece, candidate.PreviousPiece));
            hasDeferredChanges = false;
        }

        if (departed.Count == 0 && arrived.Count > 0)
        {
            foreach (var item in arrived)
            {
                if (deferCorrections || item.PreviousPiece != '1')
                    stabilized[item.Row, item.Col] = item.PreviousPiece;
                if (deferCorrections && item.PreviousPiece == '1')
                    hasDeferredChanges = true;
            }
            return (stabilized, lockedWK, lockedBK, false);
        }

        if (!forceCalculate && departed.Count > 0 && arrived.Count == 0)
            return (stabilized, lockedWK, lockedBK, true);

        if (departed.Count == 1 && arrived.Count == 1)
        {
            char movedPiece = departed[0].Piece;
            bool isPromotion = char.ToUpper(movedPiece) == 'P' && (arrived[0].Row == 0 || arrived[0].Row == 7);
            if (!isPromotion)
            {
                stabilized[arrived[0].Row, arrived[0].Col] = movedPiece;
                if (movedPiece == 'K') lockedWK = new Square(arrived[0].Row, arrived[0].Col);
                if (movedPiece == 'k') lockedBK = new Square(arrived[0].Row, arrived[0].Col);
            }
        }
        else if (departed.Count == 2 && arrived.Count == 1)
        {
            var attackingPawn = departed.FirstOrDefault(d =>
                char.IsUpper(d.Piece) == char.IsUpper(arrived[0].DetectedPiece));
            if (attackingPawn.Piece != '\0' && char.ToUpper(attackingPawn.Piece) == 'P')
                stabilized[arrived[0].Row, arrived[0].Col] = attackingPawn.Piece;
        }
        else if (departed.Count == 2 && arrived.Count == 2)
        {
            var kingDeparture = departed.FirstOrDefault(d => char.ToUpper(d.Piece) == 'K');
            var rookDeparture = departed.FirstOrDefault(d => char.ToUpper(d.Piece) == 'R');
            int homeRow = kingDeparture.Piece == 'K' ? 7 : 0;
            int kingTo = rookDeparture.Col == 0 ? 2 : 6;
            int rookTo = rookDeparture.Col == 0 ? 3 : 5;
            if (kingDeparture.Piece != '\0' && kingDeparture.Row == homeRow && kingDeparture.Col == 4
                && rookDeparture.Piece == (kingDeparture.Piece == 'K' ? 'R' : 'r')
                && rookDeparture.Row == homeRow && rookDeparture.Col is 0 or 7
                && arrived.All(a => a.Row == homeRow && a.PreviousPiece == '1'
                    && char.IsUpper(a.DetectedPiece) == char.IsUpper(kingDeparture.Piece)
                    && (a.Col == kingTo || a.Col == rookTo)))
            {
                stabilized[homeRow, kingTo] = kingDeparture.Piece;
                stabilized[homeRow, rookTo] = rookDeparture.Piece;
                if (kingDeparture.Piece == 'K') lockedWK = new Square(homeRow, kingTo);
                else lockedBK = new Square(homeRow, kingTo);
            }
        }

        return (stabilized, lockedWK, lockedBK, false);
    }

    private static bool HasUnconsumedPromotionPawn(char[,] previous, char[,] candidate, bool isWhite)
    {
        int lastRank = isWhite ? 0 : 7;
        int pawnRank = isWhite ? 1 : 6;
        char pawn = isWhite ? 'P' : 'p';
        for (int file = 0; file < 8; file++)
        {
            if (previous[pawnRank, file] != pawn || candidate[pawnRank, file] != pawn)
                continue;

            for (int target = Math.Max(0, file - 1); target <= Math.Min(7, file + 1); target++)
            {
                char piece = candidate[lastRank, target];
                if (piece == previous[lastRank, target] || !(isWhite ? "QRBN" : "qrbn").Contains(piece))
                    continue;

                // A legal promotion can never add material without consuming a pawn.
                if (CountPiece(candidate, pawn) >= CountPiece(previous, pawn)
                    && CountPiece(candidate, piece) > CountPiece(previous, piece))
                    return true;
            }
        }
        return false;
    }

    private static bool HasImpossibleMaterialGrowth(char[,] previousGrid, char[,] candidateGrid) =>
        HasImpossibleMaterialGrowthForSide(previousGrid, candidateGrid, isWhite: true)
        || HasImpossibleMaterialGrowthForSide(previousGrid, candidateGrid, isWhite: false);

    private static bool HasImpossibleMaterialGrowthForSide(char[,] previousGrid, char[,] candidateGrid, bool isWhite)
    {
        char pawn = isWhite ? 'P' : 'p';
        int prevPawns = CountPiece(previousGrid, pawn);
        int candPawns = CountPiece(candidateGrid, pawn);
        if (candPawns > prevPawns)
            return true;

        int totalPieceTypeGrowth = CountPieceTypeGrowth(previousGrid, candidateGrid, isWhite);
        if (totalPieceTypeGrowth == 0)
            return false;

        int prePromotionRow = isWhite ? 1 : 6;
        bool hasPrePromotionPawn = false;
        for (int c = 0; c < 8; c++)
        {
            if (previousGrid[prePromotionRow, c] == pawn)
            {
                hasPrePromotionPawn = true;
                break;
            }
        }

        if (!hasPrePromotionPawn)
            return true;

        // With a pawn on the 7th rank, a legal promotion consumes a pawn and adds at most one promoted piece.
        return totalPieceTypeGrowth > 1 || candPawns >= prevPawns;
    }

    private static int CountPieceTypeGrowth(char[,] previousGrid, char[,] candidateGrid, bool isWhite)
    {
        int totalPieceTypeGrowth = 0;
        foreach (char piece in isWhite ? "QRBN" : "qrbn")
        {
            int diff = CountPiece(candidateGrid, piece) - CountPiece(previousGrid, piece);
            if (diff > 0)
                totalPieceTypeGrowth += diff;
        }
        return totalPieceTypeGrowth;
    }

    private static int CountPiece(char[,] grid, char piece)
    {
        int count = 0;
        foreach (char cell in grid)
        {
            if (cell == piece)
                count++;
        }
        return count;
    }

    private static void EnforceKingConstraint(
        char[,] grid,
        double[,,] scores,
        bool isWhite,
        Square? lockedKing,
        bool allowKingRestoration)
    {
        char kingChar = isWhite ? 'K' : 'k';
        int offset = isWhite ? 1 : 7;

        if (lockedKing.HasValue)
        {
            int kingRow = lockedKing.Value.Row;
            int kingCol = lockedKing.Value.Col;
            for (int r = 0; r < 8; r++)
            {
                for (int c = 0; c < 8; c++)
                {
                    if (r == kingRow && c == kingCol)
                        grid[r, c] = kingChar;
                    else if (grid[r, c] == kingChar)
                        grid[r, c] = BestPieceFromScores(scores, r, c, isWhite, allowPawn: r > 0 && r < 7, allowKing: false);
                }
            }
            return;
        }

        var kings = new List<(int Row, int Col, double Score, double Margin)>();
        var sameColor = new List<(int Row, int Col, double KingScore)>();

        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                char piece = grid[r, c];
                if (piece == '1') continue;
                if (char.IsUpper(piece) != isWhite) continue;

                double kingScore = scores[r, c, offset + 5];
                sameColor.Add((r, c, kingScore));
                if (piece == kingChar)
                {
                    double bestOther = -2.0;
                    for (int i = 0; i < 5; i++)
                    {
                        if ((r == 0 || r == 7) && i == 0) continue;
                        if (scores[r, c, offset + i] > bestOther) bestOther = scores[r, c, offset + i];
                    }
                    kings.Add((r, c, kingScore, kingScore - bestOther));
                }
            }
        }

        if (kings.Count == 0)
        {
            if (allowKingRestoration && sameColor.Count > 0)
            {
                var bestSame = sameColor.OrderByDescending(x => x.KingScore).First();
                grid[bestSame.Row, bestSame.Col] = kingChar;
            }
        }
        else if (kings.Count > 1)
        {
            var ordered = kings.OrderByDescending(x => x.Margin).ThenByDescending(x => x.Score).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                int row = ordered[i].Row;
                int col = ordered[i].Col;
                grid[row, col] = BestPieceFromScores(scores, row, col, isWhite, allowPawn: row > 0 && row < 7, allowKing: false);
            }
        }
    }

    private static void EnforcePawnCap(char[,] grid, double[,,] scores, bool isWhite)
    {
        char pawnChar = isWhite ? 'P' : 'p';
        int offset = isWhite ? 1 : 7;
        var pawns = new List<(int Row, int Col, double Margin)>();

        for (int r = 1; r < 7; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                if (grid[r, c] != pawnChar) continue;
                double pawnScore = scores[r, c, offset];
                double bestNonPawn = -2.0;
                for (int i = 1; i < 5; i++)
                {
                    if (scores[r, c, offset + i] > bestNonPawn)
                        bestNonPawn = scores[r, c, offset + i];
                }
                pawns.Add((r, c, pawnScore - bestNonPawn));
            }
        }

        if (pawns.Count > 8)
        {
            var excess = pawns.OrderBy(x => x.Margin).Take(pawns.Count - 8);
            foreach (var item in excess)
                grid[item.Row, item.Col] = BestPieceFromScores(scores, item.Row, item.Col, isWhite, allowPawn: false, allowKing: false);
        }
    }

    private static char BestPieceFromScores(double[,,] scores, int row, int col, bool isWhite, bool allowPawn, bool allowKing)
    {
        int offset = isWhite ? 1 : 7;
        int bestIndex = -1;
        double bestValue = double.NegativeInfinity;
        for (int i = 0; i < 6; i++)
        {
            if (!allowPawn && i == 0) continue;
            if (!allowKing && i == 5) continue;
            if (scores[row, col, offset + i] > bestValue)
            {
                bestValue = scores[row, col, offset + i];
                bestIndex = i;
            }
        }
        if (bestIndex < 0) bestIndex = 4;
        return PieceTypes[(isWhite ? 0 : 6) + bestIndex];
    }
}
