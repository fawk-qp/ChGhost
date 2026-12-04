using ChGhost.Core.Models;

namespace ChGhost.Core.Contracts;

public enum EngineSearchOrigin
{
    FreshSearch = 0,
    PonderAdopted = 1,
    CompletedPonderHit = 2
}

public sealed record EngineSearchResult(
    string BestMove,
    string? PonderMove,
    IReadOnlyList<CandidateMove> Candidates,
    EngineSearchOrigin Origin = EngineSearchOrigin.FreshSearch);

public interface IChessEngine : IAsyncDisposable
{
    bool IsPonderActive { get; }

    Task EnsureRunningAsync(CancellationToken cancellationToken);
    Task NewGameAsync(CancellationToken cancellationToken);
    Task<string> GetBestMoveAsync(
        string fen,
        int moveTimeMs,
        CancellationToken cancellationToken,
        string? positionCommand = null);
    Task<IReadOnlyList<CandidateMove>> GetTopMovesAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        CancellationToken cancellationToken = default,
        string? positionCommand = null);
    Task<EngineSearchResult> SearchAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        CancellationToken cancellationToken = default,
        string? positionCommand = null,
        Action<CandidateMove>? onPvUpdate = null);
    Task<EngineSearchResult> SearchOrAdoptPonderAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        string? positionCommand = null,
        Action<CandidateMove>? onPvUpdate = null,
        CancellationToken cancellationToken = default);
    bool TryStartPonder(
        string fen,
        int moveTimeMs,
        int multiPv,
        string? positionCommand,
        Action<EngineSearchResult>? onCompleted,
        CancellationToken cancellationToken);
    void CancelPonder();
    Task UnloadIfIdleAsync(TimeSpan maxIdle);
    Task RestartAsync(CancellationToken cancellationToken);
}
