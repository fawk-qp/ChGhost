using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Channels;
using ChGhost.Core.Contracts;
using ChGhost.Core.Models;
using ChGhost.Core.Native;

namespace ChGhost.Core.Engine;

internal enum SearchLifecycleState
{
    Idle = 0,
    Preparing = 1,
    Searching = 2,
    Stopping = 3
}

public sealed class StockfishEngine : IChessEngine
{
    private readonly string _executablePath;
    private readonly AppSettings _settings;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly object _stdinLock = new();
    private readonly object _ponderLock = new();

    private Process? _process;
    private ChildProcessJob? _job;
    private Channel<string>? _output;
    private Task? _outputReader;
    private StreamWriter? _stdin;
    private bool _disposed;
    private int _currentMultiPv = 1;
    private DateTime _lastUsedUtc = DateTime.UtcNow;
    private SearchLifecycleState _lifecycleState = SearchLifecycleState.Idle;
    private ActivePonderSession? _activePonder;
    private CompletedPonderEntry? _lastCompletedPonder;

    private int _stdoutOverflowKillCount;
    private int _stopCommandsSent;
    private int _processStartCount;

    /// <summary>Capacity of the stdout bounded channel: normal UCI search output never fills it,
    /// while a runaway flood from a broken engine binary is detected and terminated.</summary>
    internal const int OutputChannelCapacity = 4096;

    /// <summary>Maximum length of a single stdout line (protects against multi-megabyte malformed lines).</summary>
    internal const int MaxLineLength = 16 * 1024;

    /// <summary>Diagnostic counter: how many times stdout overflow killed the engine process.</summary>
    internal int StdoutOverflowKillCount => _stdoutOverflowKillCount;

    /// <summary>Diagnostic counter: how many 'stop' commands have been emitted.</summary>
    internal int StopCommandsSent => Volatile.Read(ref _stopCommandsSent);

    /// <summary>Diagnostic counter: how many times a Stockfish process has been started.</summary>
    internal int ProcessStartCount => Volatile.Read(ref _processStartCount);

    /// <summary>Diagnostic view of current UCI search lifecycle state.</summary>
    internal SearchLifecycleState LifecycleState
    {
        get { lock (_stdinLock) return _lifecycleState; }
    }

    /// <summary>Optional test seam executed during the Preparing phase after 'position' and before 'go'.</summary>
    internal Func<CancellationToken, Task>? OnBeforeGoHookForTests { get; set; }

    public bool IsPonderActive
    {
        get
        {
            lock (_ponderLock)
                return _activePonder is { IsFinished: false };
        }
    }

    public StockfishEngine(string executablePath, AppSettings settings, IAppLogger logger)
    {
        _executablePath = executablePath;
        _settings = settings.Normalize();
        _logger = logger;
    }

    public async Task EnsureRunningAsync(CancellationToken cancellationToken)
    {
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_process is { HasExited: false })
                return;
            await EnsureRunningCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            _logger.Error("Unable to ensure Stockfish is running.", ex);
            throw;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task NewGameAsync(CancellationToken cancellationToken)
    {
        CancelPonder();
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _lastUsedUtc = DateTime.UtcNow;
            await EnsureRunningCoreAsync(cancellationToken).ConfigureAwait(false);
            await WriteCommandAsync("ucinewgame", cancellationToken).ConfigureAwait(false);
            await WriteCommandAsync("isready", cancellationToken).ConfigureAwait(false);
            await WaitForLineAsync(line => line == "readyok", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            _logger.Error("Stockfish failed while starting a new game.", ex);
            await StopProcessAsync(graceful: true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task<string> GetBestMoveAsync(
        string fen,
        int moveTimeMs,
        CancellationToken cancellationToken,
        string? positionCommand = null)
    {
        EngineSearchResult result = await SearchAsync(
            fen,
            moveTimeMs,
            multiPv: 1,
            cancellationToken,
            positionCommand,
            onPvUpdate: null).ConfigureAwait(false);
        return result.BestMove;
    }

    public async Task<IReadOnlyList<CandidateMove>> GetTopMovesAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        CancellationToken cancellationToken = default,
        string? positionCommand = null)
    {
        EngineSearchResult result = await SearchAsync(
            fen,
            moveTimeMs,
            multiPv,
            cancellationToken,
            positionCommand,
            onPvUpdate: null).ConfigureAwait(false);
        return result.Candidates;
    }

    public async Task<EngineSearchResult> SearchAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        CancellationToken cancellationToken = default,
        string? positionCommand = null,
        Action<CandidateMove>? onPvUpdate = null)
    {
        ValidateFen(fen);
        cancellationToken.ThrowIfCancellationRequested();
        CancelPonder();

        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await SearchCoreAsync(
                fen,
                moveTimeMs,
                Math.Clamp(multiPv, 1, 6),
                positionCommand,
                onPvUpdate,
                onGoSent: null,
                updateIdleClock: true,
                abortToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            _logger.Error("Stockfish failed while searching.", ex);
            await StopProcessAsync(graceful: true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task<EngineSearchResult> SearchOrAdoptPonderAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        string? positionCommand = null,
        Action<CandidateMove>? onPvUpdate = null,
        CancellationToken cancellationToken = default)
    {
        ValidateFen(fen);
        cancellationToken.ThrowIfCancellationRequested();

        string resolvedPosition = ResolvePositionCommand(fen, positionCommand);
        int clampedMultiPv = Math.Clamp(multiPv, 1, 6);
        int clampedMoveTime = Math.Clamp(moveTimeMs, 1, 60_000);

        ActivePonderSession? adoptedSession = null;
        ActivePonderSession? mismatchSession = null;
        CompletedPonderEntry? completedEntry = null;
        CandidateMove? snapshotPv1 = null;
        bool immediateEarlyStop = false;

        lock (_ponderLock)
        {
            ThrowIfDisposed();

            if (_activePonder is { IsFinished: false } active)
            {
                if (string.Equals(active.PositionCommand, resolvedPosition, StringComparison.Ordinal)
                    && active.MultiPv == clampedMultiPv
                    && active.MoveTimeMs >= clampedMoveTime)
                {
                    lock (active.Sync)
                    {
                        if (!active.IsFinished)
                        {
                            active.Adopted = true;
                            active.OnPvUpdate = onPvUpdate;
                            snapshotPv1 = active.LatestPv1;

                            if (active.GoSent)
                            {
                                double elapsedMs = Stopwatch.GetElapsedTime(active.GoStartTimestamp).TotalMilliseconds;
                                int remainingMs = (int)Math.Ceiling(clampedMoveTime - elapsedMs);
                                if (remainingMs <= 0)
                                    immediateEarlyStop = true;
                                else if (!active.CtsDisposed)
                                    active.StopSearchCts.CancelAfter(remainingMs);
                            }
                            else
                            {
                                active.AdoptedTargetMoveTimeMs = clampedMoveTime;
                            }

                            adoptedSession = active;
                        }
                    }
                }
                else
                {
                    mismatchSession = active;
                    _activePonder = null;
                    _lastCompletedPonder = null;
                }
            }
            else if (_lastCompletedPonder is { } completed)
            {
                _lastCompletedPonder = null;
                if (string.Equals(completed.PositionCommand, resolvedPosition, StringComparison.Ordinal)
                    && completed.MultiPv == clampedMultiPv
                    && completed.MoveTimeMs >= clampedMoveTime)
                {
                    completedEntry = completed;
                }
            }
        }

        if (completedEntry is not null)
        {
            _lastUsedUtc = DateTime.UtcNow;
            CandidateMove? pv1 = completedEntry.Result.Candidates.FirstOrDefault(c => c.MultiPvIndex == 1);
            if (pv1 is not null)
                onPvUpdate?.Invoke(pv1);
            return completedEntry.Result with { Origin = EngineSearchOrigin.CompletedPonderHit };
        }

        if (adoptedSession is not null)
        {
            _lastUsedUtc = DateTime.UtcNow;
            if (snapshotPv1 is not null)
                onPvUpdate?.Invoke(snapshotPv1);
            if (immediateEarlyStop)
                adoptedSession.RequestEarlyStop();

            using CancellationTokenRegistration abortReg = cancellationToken.Register(() => adoptedSession.RequestAbort());
            EngineSearchResult adoptedResult = await adoptedSession.Completion.Task.ConfigureAwait(false);
            return adoptedResult with { Origin = EngineSearchOrigin.PonderAdopted };
        }

        mismatchSession?.RequestAbort();

        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await SearchCoreAsync(
                fen,
                clampedMoveTime,
                clampedMultiPv,
                resolvedPosition,
                onPvUpdate,
                onGoSent: null,
                updateIdleClock: true,
                abortToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            _logger.Error("Stockfish failed while searching.", ex);
            await StopProcessAsync(graceful: true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public bool TryStartPonder(
        string fen,
        int moveTimeMs,
        int multiPv,
        string? positionCommand,
        Action<EngineSearchResult>? onCompleted,
        CancellationToken cancellationToken)
    {
        ValidateFen(fen);
        if (cancellationToken.IsCancellationRequested)
            return false;

        string resolvedPosition = ResolvePositionCommand(fen, positionCommand);
        int clampedMoveTime = Math.Clamp(moveTimeMs, 1, 60_000);
        int clampedMultiPv = Math.Clamp(multiPv, 1, 6);

        ActivePonderSession? previousToCancel = null;
        ActivePonderSession session;

        lock (_ponderLock)
        {
            if (_disposed)
                return false;

            if (_activePonder is { IsFinished: false } existing)
            {
                if (string.Equals(existing.PositionCommand, resolvedPosition, StringComparison.Ordinal)
                    && existing.MultiPv == clampedMultiPv)
                {
                    return false;
                }

                previousToCancel = existing;
                _activePonder = null;
            }
            else if (_commandLock.CurrentCount == 0)
            {
                // Foreground command currently owns the engine; do not queue behind it.
                return false;
            }

            _lastCompletedPonder = null;
            session = new ActivePonderSession
            {
                Fen = fen,
                PositionCommand = resolvedPosition,
                MoveTimeMs = clampedMoveTime,
                MultiPv = clampedMultiPv,
                AbortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
                StopSearchCts = new CancellationTokenSource()
            };
            _activePonder = session;
        }

        previousToCancel?.RequestAbort();
        _ = Task.Run(() => ExecutePonderSessionAsync(session, onCompleted));
        return true;
    }

    public void CancelPonder()
    {
        ActivePonderSession? active;
        lock (_ponderLock)
        {
            active = _activePonder;
            _activePonder = null;
            _lastCompletedPonder = null;
        }

        active?.RequestAbort();
    }

    public async Task UnloadIfIdleAsync(TimeSpan maxIdle)
    {
        if (maxIdle <= TimeSpan.Zero)
            return;

        lock (_ponderLock)
        {
            if (_activePonder is { IsFinished: false })
                return;
        }

        await _commandLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            lock (_ponderLock)
            {
                if (_activePonder is { IsFinished: false })
                    return;
            }

            Process? process = _process;
            if (process == null || process.HasExited || DateTime.UtcNow - _lastUsedUtc < maxIdle)
                return;

            lock (_ponderLock)
                _lastCompletedPonder = null;

            await StopProcessAsync(graceful: true).ConfigureAwait(false);
            _logger.Info("Stockfish unloaded due to idle timeout.");
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        CancelPonder();
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _lastUsedUtc = DateTime.UtcNow;
            await StopProcessAsync(graceful: true).ConfigureAwait(false);
            await StartProcessAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancelPonder();
        await _commandLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopProcessAsync(graceful: true).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private async Task ExecutePonderSessionAsync(
        ActivePonderSession session,
        Action<EngineSearchResult>? onCompleted)
    {
        bool lockAcquired = false;
        try
        {
            await _commandLock.WaitAsync(session.AbortCts.Token).ConfigureAwait(false);
            lockAcquired = true;

            if (session.AbortCts.IsCancellationRequested || _disposed)
                throw new OperationCanceledException(session.AbortCts.Token);

            EngineSearchResult result = await SearchCoreAsync(
                session.Fen,
                session.MoveTimeMs,
                session.MultiPv,
                session.PositionCommand,
                onPvUpdate: candidate => HandlePonderPvUpdate(session, candidate),
                onGoSent: () => MarkPonderGoSent(session),
                updateIdleClock: true,
                abortToken: session.AbortCts.Token,
                earlyStopToken: session.StopSearchCts.Token).ConfigureAwait(false);

            bool shouldNotifyCompleted;
            lock (_ponderLock)
            {
                lock (session.Sync)
                {
                    session.IsFinished = true;
                    session.OnPvUpdate = null;
                }

                if (ReferenceEquals(_activePonder, session))
                    _activePonder = null;

                shouldNotifyCompleted = !session.Adopted;
                if (shouldNotifyCompleted)
                {
                    _lastCompletedPonder = new CompletedPonderEntry(
                        session.PositionCommand,
                        session.MultiPv,
                        session.MoveTimeMs,
                        result);
                }
            }

            if (shouldNotifyCompleted)
            {
                try
                {
                    onCompleted?.Invoke(result);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Ponder completion callback failed: {ex.Message}");
                }
            }

            session.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException oce)
        {
            CleanupFailedPonderSession(session);
            session.Completion.TrySetCanceled(oce.CancellationToken);
        }
        catch (Exception ex) when (IsEngineFailure(ex) || ex is ObjectDisposedException)
        {
            _logger.Warn($"Background ponder stopped due to engine error: {ex.Message}");
            if (lockAcquired)
            {
                try { await StopProcessAsync(graceful: true).ConfigureAwait(false); } catch { }
            }
            CleanupFailedPonderSession(session);
            session.Completion.TrySetException(ex);
        }
        catch (Exception ex)
        {
            _logger.Error("Unexpected error in background ponder session.", ex);
            CleanupFailedPonderSession(session);
            session.Completion.TrySetException(ex);
        }
        finally
        {
            if (lockAcquired)
                _commandLock.Release();
            session.DisposeTokenSources();
        }
    }

    private void CleanupFailedPonderSession(ActivePonderSession session)
    {
        lock (_ponderLock)
        {
            lock (session.Sync)
            {
                session.IsFinished = true;
                session.OnPvUpdate = null;
            }

            if (ReferenceEquals(_activePonder, session))
                _activePonder = null;
        }
    }

    private static void HandlePonderPvUpdate(ActivePonderSession session, CandidateMove candidate)
    {
        Action<CandidateMove>? callback;
        lock (session.Sync)
        {
            if (candidate.MultiPvIndex == 1
                && (session.LatestPv1 is null || candidate.Depth >= session.LatestPv1.Depth))
            {
                session.LatestPv1 = candidate;
            }

            callback = session.OnPvUpdate;
        }

        callback?.Invoke(candidate);
    }

    private static void MarkPonderGoSent(ActivePonderSession session)
    {
        lock (session.Sync)
        {
            session.GoSent = true;
            session.GoStartTimestamp = Stopwatch.GetTimestamp();
            if (session.AdoptedTargetMoveTimeMs is int targetMs
                && !session.IsFinished
                && !session.CtsDisposed)
            {
                session.StopSearchCts.CancelAfter(Math.Clamp(targetMs, 1, 60_000));
            }
        }
    }

    private async Task EnsureRunningCoreAsync(CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false })
            return;
        if (_process != null || _job != null)
            await StopProcessAsync(graceful: false).ConfigureAwait(false);
        await StartProcessAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StartProcessAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_executablePath))
            throw new FileNotFoundException("Stockfish executable was not found.", _executablePath);

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _executablePath,
                WorkingDirectory = Path.GetDirectoryName(_executablePath)!,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };
        ChildProcessJob? job = null;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Stockfish process did not start.");
            Interlocked.Increment(ref _processStartCount);
            job = new ChildProcessJob();
            job.Assign(process);
            _process = process;
            _job = job;
            _output = Channel.CreateBounded<string>(new BoundedChannelOptions(OutputChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            _outputReader = ReadOutputAsync(process, _output.Writer);
            _stdin = process.StandardInput;
            await WriteCommandAsync("uci", cancellationToken).ConfigureAwait(false);
            await WaitForLineAsync(line => line == "uciok", cancellationToken).ConfigureAwait(false);

            (int effectiveThreads, int effectiveHashMb, IReadOnlyList<string> startupOptions) =
                BuildStartupOptionCommands(_settings, Environment.ProcessorCount);
            foreach (string optionCmd in startupOptions)
                await WriteCommandAsync(optionCmd, cancellationToken).ConfigureAwait(false);
            _currentMultiPv = 1;

            await WriteCommandAsync("ucinewgame", cancellationToken).ConfigureAwait(false);
            await WriteCommandAsync("isready", cancellationToken).ConfigureAwait(false);
            await WaitForLineAsync(line => line == "readyok", cancellationToken).ConfigureAwait(false);
            _lastUsedUtc = DateTime.UtcNow;
            _logger.Info($"Stockfish started (fullStrength={_settings.FullStrength}) with {effectiveThreads} thread(s), {effectiveHashMb} MB hash.");
        }
        catch
        {
            if (_process == process)
                await StopProcessAsync(graceful: true).ConfigureAwait(false);
            else
            {
                job?.Dispose();
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception cleanupException) when (cleanupException is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    _logger.Error("Unable to clean up Stockfish after startup failure.", cleanupException);
                }
                finally
                {
                    process.Dispose();
                }
            }
            throw;
        }
    }

    private async Task<EngineSearchResult> SearchCoreAsync(
        string fen,
        int moveTimeMs,
        int multiPv,
        string? positionCommand,
        Action<CandidateMove>? onPvUpdate,
        Action? onGoSent,
        bool updateIdleClock,
        CancellationToken abortToken,
        CancellationToken earlyStopToken = default)
    {
        if (updateIdleClock)
            _lastUsedUtc = DateTime.UtcNow;

        await EnsureRunningCoreAsync(abortToken).ConfigureAwait(false);

        lock (_stdinLock)
        {
            ThrowIfDisposed();
            abortToken.ThrowIfCancellationRequested();
            _lifecycleState = SearchLifecycleState.Preparing;
        }

        try
        {
            bool isReadySent = false;
            try
            {
                abortToken.ThrowIfCancellationRequested();
                WriteCommandLocked("isready");
                isReadySent = true;
                await WaitForLineAsync(line => line == "readyok", abortToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (isReadySent && abortToken.IsCancellationRequested)
            {
                bool drainedReady = await TryDrainLineAsync(
                    line => line == "readyok",
                    TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                if (!drainedReady)
                {
                    _logger.Warn("Stockfish did not reply readyok within 250 ms after Preparing cancellation; resetting process.");
                    KillProcessNoLock();
                }
                throw;
            }

            DrainOutput();

            int targetMultiPv = Math.Clamp(multiPv, 1, 6);
            if (targetMultiPv != _currentMultiPv)
            {
                await WriteCommandAsync($"setoption name MultiPV value {targetMultiPv}", abortToken).ConfigureAwait(false);
                _currentMultiPv = targetMultiPv;
            }

            ValidateFen(fen);
            await WriteCommandAsync(ResolvePositionCommand(fen, positionCommand), abortToken).ConfigureAwait(false);

            if (OnBeforeGoHookForTests is not null)
                await OnBeforeGoHookForTests(abortToken).ConfigureAwait(false);

            int clampedMoveTime = Math.Clamp(moveTimeMs, 1, 60_000);
            var pvCandidates = new Dictionary<int, CandidateMove>();
            bool receivedBestMove = false;

            lock (_stdinLock)
            {
                ThrowIfDisposed();
                abortToken.ThrowIfCancellationRequested();
                if (_process is not { HasExited: false } || _stdin is null)
                    throw new InvalidOperationException("Stockfish process is not running.");

                _lifecycleState = SearchLifecycleState.Searching;
                _stdin.WriteLine($"go movetime {clampedMoveTime}");
                _stdin.Flush();
            }

            onGoSent?.Invoke();

            using CancellationTokenRegistration abortReg = abortToken.Register(TrySendStop);
            using CancellationTokenRegistration earlyStopReg = earlyStopToken.CanBeCanceled
                ? earlyStopToken.Register(TrySendStop)
                : default;

            string response;
            try
            {
                response = await WaitForLineAsync(
                        line => line.StartsWith("bestmove ", StringComparison.Ordinal),
                        abortToken,
                        line =>
                        {
                            if (line.StartsWith("bestmove ", StringComparison.Ordinal))
                            {
                                receivedBestMove = true;
                                return;
                            }

                            if (!TryParseInfoPvLine(line, out CandidateMove candidate))
                                return;

                            if (!pvCandidates.TryGetValue(candidate.MultiPvIndex, out CandidateMove? existing)
                                || candidate.Depth >= existing.Depth)
                            {
                                pvCandidates[candidate.MultiPvIndex] = candidate;
                            }

                            if (candidate.MultiPvIndex == 1 && !abortToken.IsCancellationRequested)
                                onPvUpdate?.Invoke(candidate);
                        },
                        GetSearchTimeoutMs(clampedMoveTime, _settings.CommandTimeoutMs))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!receivedBestMove)
                {
                    TrySendStop();
                    bool drained = await TryDrainLineAsync(
                        line => line.StartsWith("bestmove ", StringComparison.Ordinal),
                        TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                    if (!drained)
                    {
                        _logger.Warn("Stockfish did not finish search within 500 ms after stop; restarting process.");
                        KillProcessNoLock();
                    }
                }
                throw;
            }

            (string bestMove, string? ponderMove) = ParseBestMoveResponse(response);
            if (bestMove == "(none)")
                return new EngineSearchResult(bestMove, null, Array.Empty<CandidateMove>());

            IReadOnlyList<CandidateMove> candidates = OrderCandidatesWithAuthoritativeBestMove(
                bestMove,
                pvCandidates.Values,
                ponderMove);
            string? resolvedPonder = ponderMove ?? candidates.FirstOrDefault(c => c.MultiPvIndex == 1)?.PonderUci;
            return new EngineSearchResult(bestMove, resolvedPonder, candidates);
        }
        finally
        {
            lock (_stdinLock)
                _lifecycleState = SearchLifecycleState.Idle;
        }
    }

    internal static (string BestMove, string? PonderMove) ParseBestMoveResponse(string response)
    {
        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidDataException("Stockfish returned an empty bestmove response.");

        string[] parts = response.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "bestmove", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid Stockfish response: '{response}'.");

        string bestMove = parts[1];
        if (bestMove == "(none)")
            return (bestMove, null);
        if (!IsValidUciMove(bestMove))
            throw new InvalidDataException($"Invalid Stockfish bestmove: '{response}'.");

        string? ponderMove = null;
        if (parts.Length >= 4
            && string.Equals(parts[2], "ponder", StringComparison.Ordinal)
            && IsValidUciMove(parts[3]))
        {
            ponderMove = parts[3];
        }

        return (bestMove, ponderMove);
    }

    internal static (int Threads, int HashMb, IReadOnlyList<string> Commands) BuildStartupOptionCommands(
        AppSettings settings,
        int processorCount)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int configuredThreads = settings.EngineThreads == 0
            ? Math.Clamp(Math.Max(1, processorCount - 2), 1, 16)
            : settings.EffectiveEngineThreads;
        int threads = Math.Min(configuredThreads, Math.Max(1, processorCount / 2));
        int hashMb = settings.FullStrength
            ? Math.Max(settings.EngineHashMb, 256)
            : settings.EngineHashMb;

        var commands = new List<string>(7)
        {
            $"setoption name Threads value {threads}",
            $"setoption name Hash value {hashMb}",
            "setoption name MultiPV value 1",
            $"setoption name Move Overhead value {settings.MoveOverheadMs}"
        };
        if (!string.IsNullOrWhiteSpace(settings.SyzygyPath) && Directory.Exists(settings.SyzygyPath))
            commands.Add($"setoption name SyzygyPath value {settings.SyzygyPath}");

        if (settings.FullStrength)
        {
            commands.Add("setoption name UCI_LimitStrength value false");
            commands.Add("setoption name Skill Level value 20");
        }
        else
        {
            commands.Add("setoption name UCI_LimitStrength value true");
            commands.Add($"setoption name UCI_Elo value {settings.TargetElo}");
        }

        return (threads, hashMb, commands);
    }

    internal static IReadOnlyList<CandidateMove> OrderCandidatesWithAuthoritativeBestMove(
        string bestMove,
        IEnumerable<CandidateMove> parsedCandidates,
        string? authoritativePonder = null)
    {
        if (string.IsNullOrWhiteSpace(bestMove) || bestMove == "(none)")
            return Array.Empty<CandidateMove>();

        string? validPonder = !string.IsNullOrWhiteSpace(authoritativePonder) && IsValidUciMove(authoritativePonder)
            ? authoritativePonder
            : null;

        List<CandidateMove> all = parsedCandidates?.ToList() ?? new List<CandidateMove>();

        CandidateMove? matchedBest = all
            .Where(c => c.Uci.Equals(bestMove, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Depth)
            .ThenByDescending(c => c.EffectiveCp)
            .ThenBy(c => c.MultiPvIndex)
            .FirstOrDefault();

        CandidateMove primary = matchedBest is not null
            ? matchedBest with
            {
                MultiPvIndex = 1,
                PonderUci = matchedBest.PonderUci ?? validPonder
            }
            : new CandidateMove(bestMove, 0, false, 0, 1, 1, validPonder);

        var ordered = new List<CandidateMove>(Math.Max(1, all.Count)) { primary };
        int nextMultiPv = 2;
        foreach (CandidateMove alt in all
            .Where(c => !c.Uci.Equals(bestMove, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.EffectiveCp)
            .ThenByDescending(c => c.Depth)
            .ThenBy(c => c.MultiPvIndex))
        {
            ordered.Add(alt with { MultiPvIndex = nextMultiPv++ });
        }

        return ordered;
    }

    /// <summary>internal for unit testing bounded stdout overflow handling.</summary>
    internal async Task ReadOutputAsync(Process process, ChannelWriter<string> writer)
    {
        var lineReader = new BoundedStdoutReader(process.StandardOutput.BaseStream);
        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await lineReader.ReadLineAsync().ConfigureAwait(false);
                }
                catch (OutputLineOverflowException)
                {
                    Interlocked.Increment(ref _stdoutOverflowKillCount);
                    _logger.Error($"Stockfish stdout line exceeded {MaxLineLength} bytes without a newline; terminating the engine process.");
                    writer.TryComplete(new InvalidOperationException("Stockfish emitted an overlong stdout line without a newline."));
                    TerminateFloodedProcess(process);
                    return;
                }

                if (line == null)
                    break;
                if (line.StartsWith("info string CRITICAL ERROR", StringComparison.Ordinal))
                    _logger.Error(line);
                line = TruncateLine(line);
                if (!writer.TryWrite(line))
                {
                    Interlocked.Increment(ref _stdoutOverflowKillCount);
                    _logger.Error($"Stockfish stdout overflowed the bounded buffer ({OutputChannelCapacity} lines); terminating the engine process.");
                    writer.TryComplete(new InvalidOperationException("Stockfish flooded its stdout and exceeded the bounded output buffer."));
                    TerminateFloodedProcess(process);
                    return;
                }
            }
            CompleteOutputChannel(process, writer);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _logger.Error("Error while reading Stockfish output.", ex);
            writer.TryComplete(ex);
        }
    }

    internal static void CompleteOutputChannel(Process process, ChannelWriter<string> writer)
    {
        int? exitCode = null;
        try
        {
            if (process.HasExited)
                exitCode = process.ExitCode;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
        }

        writer.TryComplete(exitCode.HasValue
            ? new InvalidOperationException($"Stockfish exited with code {exitCode}.")
            : null);
    }

    internal static string TruncateLine(string line) =>
        string.IsNullOrEmpty(line) || line.Length <= MaxLineLength ? line : line[..MaxLineLength];

    internal sealed class OutputLineOverflowException : Exception
    {
        public OutputLineOverflowException()
            : base($"Stockfish stdout line exceeded {MaxLineLength} bytes without a newline.")
        {
        }
    }

    internal sealed class BoundedStdoutReader
    {
        private const int ChunkSize = 8192;
        private readonly Stream _stream;
        private readonly byte[] _carry = new byte[ChunkSize];
        private int _carryLength;
        private readonly byte[] _line = new byte[MaxLineLength + 1];
        private readonly byte[] _chunk = new byte[ChunkSize];
        private int _lineLength;

        public BoundedStdoutReader(Stream stream)
        {
            _stream = stream;
        }

        public async Task<string?> ReadLineAsync()
        {
            while (true)
            {
                for (int i = 0; i < _carryLength; i++)
                {
                    if (_carry[i] == (byte)'\n')
                    {
                        string completed = DecodeLine();
                        int rest = _carryLength - i - 1;
                        if (rest > 0)
                            Buffer.BlockCopy(_carry, i + 1, _carry, 0, rest);
                        _carryLength = rest;
                        return completed;
                    }

                    AppendByte(_carry[i]);
                }
                _carryLength = 0;

                int read = await _stream.ReadAsync(_chunk, 0, _chunk.Length).ConfigureAwait(false);
                if (read == 0)
                {
                    if (_lineLength > 0)
                        return DecodeLine();
                    return null;
                }

                Buffer.BlockCopy(_chunk, 0, _carry, 0, read);
                _carryLength = read;
            }
        }

        private void AppendByte(byte value)
        {
            if (_lineLength >= MaxLineLength)
                throw new OutputLineOverflowException();
            _line[_lineLength++] = value;
        }

        private string DecodeLine()
        {
            string text = Encoding.UTF8.GetString(_line, 0, _lineLength);
            _lineLength = 0;
            return text.EndsWith('\r') ? text[..^1] : text;
        }
    }

    private void TerminateFloodedProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.Error("Unable to terminate the flooding Stockfish process.", ex);
        }
    }

    private void WriteCommandLocked(string command)
    {
        lock (_stdinLock)
        {
            if (_process is { HasExited: false } && _stdin is not null)
            {
                _stdin.WriteLine(command);
                _stdin.Flush();
            }
        }
    }

    private Task WriteCommandAsync(string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteCommandLocked(command);
        return Task.CompletedTask;
    }

    private void TrySendStop()
    {
        lock (_stdinLock)
        {
            if (_lifecycleState != SearchLifecycleState.Searching)
                return;

            _lifecycleState = SearchLifecycleState.Stopping;
            if (_process is { HasExited: false } && _stdin is not null)
            {
                try
                {
                    _stdin.WriteLine("stop");
                    _stdin.Flush();
                    Interlocked.Increment(ref _stopCommandsSent);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<bool> TryDrainLineAsync(Func<string, bool> predicate, TimeSpan timeout)
    {
        using var drainCts = new CancellationTokenSource(timeout);
        try
        {
            await WaitForLineAsync(
                predicate,
                drainCts.Token,
                timeoutMs: (int)Math.Ceiling(timeout.TotalMilliseconds)).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void KillProcessNoLock()
    {
        Process? process;
        ChildProcessJob? job;
        lock (_stdinLock)
        {
            process = _process;
            job = _job;
            _process = null;
            _job = null;
            _outputReader = null;
            _output = null;
            _stdin = null;
            _lifecycleState = SearchLifecycleState.Idle;
        }

        if (process == null)
        {
            job?.Dispose();
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(250);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.Error("Error while killing Stockfish after failed stop.", ex);
        }
        finally
        {
            job?.Dispose();
            process.Dispose();
        }
    }

    private void DrainOutput()
    {
        ChannelReader<string>? reader = _output?.Reader;
        if (reader == null)
            return;
        while (reader.TryRead(out _))
        {
        }
    }

    internal static int GetSearchTimeoutMs(int moveTimeMs, int commandTimeoutMs) =>
        Math.Max(commandTimeoutMs, moveTimeMs + 1000);

    internal static string ResolvePositionCommand(string fen, string? positionCommand)
    {
        ValidateFen(fen);
        string fallback = $"position fen {fen}";
        if (string.IsNullOrWhiteSpace(positionCommand)
            || positionCommand.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return fallback;

        string[] tokens = positionCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int nextIndex;
        if (tokens.Length >= 2 && tokens[0] == "position" && tokens[1] == "startpos")
        {
            nextIndex = 2;
        }
        else if (tokens.Length >= 8 && tokens[0] == "position" && tokens[1] == "fen")
        {
            try
            {
                ValidateFen(string.Join(' ', tokens.Skip(2).Take(6)));
            }
            catch (ArgumentException)
            {
                return fallback;
            }
            nextIndex = 8;
        }
        else
        {
            return fallback;
        }

        if (tokens.Length == nextIndex)
            return positionCommand;
        if (tokens.Length == nextIndex + 1 || tokens[nextIndex] != "moves")
            return fallback;
        for (int i = nextIndex + 1; i < tokens.Length; i++)
            if (!IsValidUciMove(tokens[i]))
                return fallback;
        return positionCommand;
    }

    internal static void ValidateFen(string fen)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fen);
        if (fen.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("FEN must not contain newline or NUL characters.", nameof(fen));

        string[] fields = fen.Split(' ');
        if (fields.Length != 6 || fields.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("FEN must contain exactly 6 non-empty space-separated fields.", nameof(fen));
    }

    private static bool IsValidUciMove(string move)
    {
        if (move.Length is not (4 or 5))
            return false;
        for (int i = 0; i < 4; i += 2)
        {
            if (move[i] is < 'a' or > 'h' || move[i + 1] is < '1' or > '8')
                return false;
        }
        if (move.Length == 5)
        {
            char promotion = char.ToLowerInvariant(move[4]);
            if (promotion is not ('q' or 'r' or 'b' or 'n'))
                return false;
        }
        return true;
    }

    public static bool TryParseInfoPvLine(string line, out CandidateMove candidate)
    {
        candidate = null!;
        if (string.IsNullOrWhiteSpace(line)
            || !line.StartsWith("info ", StringComparison.Ordinal)
            || line.Contains(" lowerbound ", StringComparison.Ordinal)
            || line.Contains(" upperbound ", StringComparison.Ordinal))
        {
            return false;
        }

        string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int depth = -1;
        int multiPv = 1;
        int scoreCp = 0;
        int mateIn = 0;
        bool isMate = false;

        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "depth" && i + 1 < tokens.Length && int.TryParse(tokens[i + 1], out int parsedDepth))
                depth = parsedDepth;
            else if (tokens[i] == "multipv" && i + 1 < tokens.Length && int.TryParse(tokens[i + 1], out int parsedMultiPv))
                multiPv = Math.Max(1, parsedMultiPv);
            else if (tokens[i] == "score" && i + 2 < tokens.Length)
            {
                if (tokens[i + 1] == "cp" && int.TryParse(tokens[i + 2], out int parsedCp))
                    scoreCp = parsedCp;
                else if (tokens[i + 1] == "mate" && int.TryParse(tokens[i + 2], out int parsedMate))
                {
                    isMate = true;
                    mateIn = parsedMate;
                    scoreCp = 0;
                }
            }
        }

        int pvIndex = Array.IndexOf(tokens, "pv");
        if (depth < 0 || pvIndex < 0 || pvIndex + 1 >= tokens.Length)
            return false;

        string uci = tokens[pvIndex + 1];
        if (!IsValidUciMove(uci))
            return false;

        string? ponderUci = pvIndex + 2 < tokens.Length && IsValidUciMove(tokens[pvIndex + 2])
            ? tokens[pvIndex + 2]
            : null;

        candidate = new CandidateMove(uci, scoreCp, isMate, mateIn, depth, multiPv, ponderUci);
        return true;
    }

    private async Task<string> WaitForLineAsync(
        Func<string, bool> predicate,
        CancellationToken cancellationToken,
        Action<string>? observe = null,
        int? timeoutMs = null)
    {
        ChannelReader<string> reader = _output?.Reader ?? throw new InvalidOperationException("Stockfish output is unavailable.");
        int effectiveTimeoutMs = timeoutMs ?? _settings.CommandTimeoutMs;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(effectiveTimeoutMs);
        try
        {
            while (true)
            {
                string line = await reader.ReadAsync(timeout.Token)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeoutMs), cancellationToken)
                    .ConfigureAwait(false);
                observe?.Invoke(line);
                if (predicate(line))
                    return line;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Stockfish did not respond within {effectiveTimeoutMs} ms.");
        }
        catch (ChannelClosedException ex)
        {
            throw new InvalidOperationException("Stockfish closed its output stream.", ex);
        }
    }

    private async Task StopProcessAsync(bool graceful)
    {
        Process? process;
        ChildProcessJob? job;
        Task? outputReader;
        lock (_stdinLock)
        {
            process = _process;
            job = _job;
            outputReader = _outputReader;
            _process = null;
            _job = null;
            _outputReader = null;
            _output = null;
            _stdin = null;
            _lifecycleState = SearchLifecycleState.Idle;
        }

        if (process == null)
        {
            job?.Dispose();
            return;
        }

        try
        {
            if (!process.HasExited && graceful)
            {
                lock (_stdinLock)
                {
                    process.StandardInput.WriteLine("quit");
                    process.StandardInput.Flush();
                }
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.Warn("Stockfish did not exit after quit; terminating the process.");
                }
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException)
        {
            _logger.Error("Error while stopping Stockfish.", ex);
        }
        finally
        {
            if (outputReader != null)
            {
                try
                {
                    await outputReader.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    _logger.Error("Timed out while closing the Stockfish output reader.", ex);
                }
            }
            job?.Dispose();
            process.Dispose();
        }
    }

    private static bool IsEngineFailure(Exception exception) =>
        exception is TimeoutException or IOException or InvalidOperationException or InvalidDataException
            or System.ComponentModel.Win32Exception or ChannelClosedException;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class ActivePonderSession
    {
        public required string Fen { get; init; }
        public required string PositionCommand { get; init; }
        public required int MoveTimeMs { get; init; }
        public required int MultiPv { get; init; }
        public required CancellationTokenSource AbortCts { get; init; }
        public required CancellationTokenSource StopSearchCts { get; init; }

        public TaskCompletionSource<EngineSearchResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public readonly object Sync = new();
        public CandidateMove? LatestPv1;
        public Action<CandidateMove>? OnPvUpdate;
        public bool GoSent;
        public long GoStartTimestamp;
        public int? AdoptedTargetMoveTimeMs;
        public bool Adopted;
        public bool IsFinished;
        public bool CtsDisposed;

        public void RequestAbort()
        {
            lock (Sync)
            {
                if (IsFinished || CtsDisposed)
                    return;
                try { AbortCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void RequestEarlyStop()
        {
            lock (Sync)
            {
                if (IsFinished || CtsDisposed)
                    return;
                try { StopSearchCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void DisposeTokenSources()
        {
            lock (Sync)
            {
                if (CtsDisposed)
                    return;
                CtsDisposed = true;
                try { AbortCts.Dispose(); } catch { }
                try { StopSearchCts.Dispose(); } catch { }
            }
        }
    }

    private sealed record CompletedPonderEntry(
        string PositionCommand,
        int MultiPv,
        int MoveTimeMs,
        EngineSearchResult Result);
}
