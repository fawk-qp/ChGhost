using ChGhost.Core.Contracts;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public class StockfishEngineTests
{
    [Fact]
    public async Task MissingExecutableFailsExplicitly()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "stockfish.exe");
        await using var engine = new StockfishEngine(missingPath, AppSettings.CreateDefaults(), new TestLogger());

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            engine.EnsureRunningAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CancellationIsObservedDuringProtocolInitialization()
    {
        string commandProcessor = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        Assert.True(File.Exists(commandProcessor));
        await using var engine = new StockfishEngine(commandProcessor, AppSettings.CreateDefaults(), new TestLogger());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.EnsureRunningAsync(cancellation.Token));
    }

    [Fact]
    public async Task CancellationDuringActiveSearchStopsEngineAndNextSearchSucceeds()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        Task<IReadOnlyList<CandidateMove>> search = engine.GetTopMovesAsync(fen, 30_000, 2, cancellation.Token);
        await Task.Delay(800);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await search;
        });

        IReadOnlyList<CandidateMove> moves = await engine
            .GetTopMovesAsync(fen, 200, 2, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEmpty(moves);
    }

    [Fact]
    public void TryParseInfoPvLine_ExtractsPv0AndOptionalPv1PonderMove()
    {
        Assert.True(StockfishEngine.TryParseInfoPvLine(
            "info depth 14 seldepth 19 multipv 2 score cp 34 pv d2d4 d7d5 c2c4",
            out CandidateMove withPonder));
        Assert.Equal("d2d4", withPonder.Uci);
        Assert.Equal("d7d5", withPonder.PonderUci);
        Assert.Equal(14, withPonder.Depth);
        Assert.Equal(2, withPonder.MultiPvIndex);

        Assert.True(StockfishEngine.TryParseInfoPvLine(
            "info depth 10 multipv 1 score mate 2 pv e1g1",
            out CandidateMove singleMove));
        Assert.Equal("e1g1", singleMove.Uci);
        Assert.Null(singleMove.PonderUci);
        Assert.True(singleMove.IsMate);
    }

    [Theory]
    [InlineData("bestmove e2e4 ponder c7c5", "e2e4", "c7c5")]
    [InlineData("bestmove e2e4", "e2e4", null)]
    [InlineData("bestmove e7e8q ponder invalid!", "e7e8q", null)]
    [InlineData("bestmove (none)", "(none)", null)]
    public void ParseBestMoveResponse_ExtractsBestMoveAndValidPonder(
        string response,
        string expectedBest,
        string? expectedPonder)
    {
        (string best, string? ponder) = StockfishEngine.ParseBestMoveResponse(response);
        Assert.Equal(expectedBest, best);
        Assert.Equal(expectedPonder, ponder);
    }

    [Fact]
    public async Task CancellationDuringPreparingDoesNotSendStopOrKillProcessAndNextSearchSucceeds()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal(1, engine.ProcessStartCount);

        using var preparingCts = new CancellationTokenSource();
        engine.OnBeforeGoHookForTests = _ =>
        {
            preparingCts.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.SearchAsync(fen, 200, 1, preparingCts.Token));

        engine.OnBeforeGoHookForTests = null;
        Assert.Equal(0, engine.StopCommandsSent);
        Assert.Equal(SearchLifecycleState.Idle, engine.LifecycleState);
        Assert.Equal(1, engine.ProcessStartCount);

        EngineSearchResult followUp = await engine
            .SearchAsync(fen, 120, 1, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual("(none)", followUp.BestMove);
        Assert.Equal(1, engine.ProcessStartCount);
    }

    [Fact]
    public async Task PonderAdopt_StreamsLatestPv1ImmediatelyAndCompletesPostSearch()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string posCmd = "position startpos moves e2e4";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        Assert.True(engine.TryStartPonder(fen, 2000, 1, posCmd, onCompleted: null, CancellationToken.None));
        await Task.Delay(180);

        var adoptedUpdates = new List<CandidateMove>();
        EngineSearchResult result = await engine.SearchOrAdoptPonderAsync(
            fen,
            moveTimeMs: 120,
            multiPv: 1,
            positionCommand: posCmd,
            onPvUpdate: c => { lock (adoptedUpdates) adoptedUpdates.Add(c); },
            cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual("(none)", result.BestMove);
        Assert.Equal(EngineSearchOrigin.PonderAdopted, result.Origin);
        Assert.NotEmpty(adoptedUpdates);
        Assert.Equal(SearchLifecycleState.Idle, engine.LifecycleState);
        Assert.False(engine.IsPonderActive);
    }

    [Fact]
    public async Task PonderAdopt_DoesNotInvokeOnCompletedCallbackForAdoptedSession()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string posCmd = "position startpos moves e2e4";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        int completedCallbacks = 0;
        Assert.True(engine.TryStartPonder(
            fen,
            moveTimeMs: 1500,
            multiPv: 1,
            posCmd,
            onCompleted: _ => Interlocked.Increment(ref completedCallbacks),
            CancellationToken.None));
        await Task.Delay(120);

        EngineSearchResult result = await engine.SearchOrAdoptPonderAsync(
            fen,
            moveTimeMs: 100,
            multiPv: 1,
            positionCommand: posCmd,
            onPvUpdate: null,
            cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await Task.Delay(50);
        Assert.Equal(EngineSearchOrigin.PonderAdopted, result.Origin);
        Assert.Equal(0, Volatile.Read(ref completedCallbacks));
    }

    [Fact]
    public async Task CompletedPonder_ReturnsCompletedPonderHitOriginOnMatchingSearch()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string posCmd = "position startpos moves e2e4";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        var completedTcs = new TaskCompletionSource<EngineSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(engine.TryStartPonder(fen, 80, 1, posCmd, res => completedTcs.TrySetResult(res), CancellationToken.None));
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        EngineSearchResult result = await engine.SearchOrAdoptPonderAsync(
            fen,
            moveTimeMs: 80,
            multiPv: 1,
            positionCommand: posCmd,
            onPvUpdate: null,
            cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEqual("(none)", result.BestMove);
        Assert.Equal(EngineSearchOrigin.CompletedPonderHit, result.Origin);
    }

    [Fact]
    public async Task PonderAdopt_FeedsStreamingArrowGateImmediatelyAndStopsWhenElapsedExceedsBudget()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string posCmd = "position startpos moves e2e4";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        // Start a long ponder (5000ms) and wait ~220ms so depth >= 10 is already accumulated.
        Assert.True(engine.TryStartPonder(fen, 5000, 1, posCmd, onCompleted: null, CancellationToken.None));
        await Task.Delay(220);

        long generationId = 1;
        var gate = new StreamingArrowGate(
            generationId,
            () => generationId,
            enabled: true,
            minDepth: 6,
            throttleMs: 40,
            suppressForPacing: false,
            antiDrawActive: true,
            position: null,
            twiceSeenRepetitionKeys: null);

        var immediateDecisions = new List<StreamingArrowDecision>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EngineSearchResult result = await engine.SearchOrAdoptPonderAsync(
            fen,
            moveTimeMs: 100, // Already elapsed (~220ms >= 100ms) -> must trigger immediate stop.
            multiPv: 1,
            positionCommand: posCmd,
            onPvUpdate: c =>
            {
                StreamingArrowDecision decision = gate.TryAccept(c);
                if (decision.ShouldDisplay)
                {
                    lock (immediateDecisions)
                        immediateDecisions.Add(decision);
                }
            },
            cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        sw.Stop();

        Assert.NotEqual("(none)", result.BestMove);
        Assert.NotEmpty(immediateDecisions);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast stop after adopt, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task UnloadIfIdleAsync_SkipsWhilePonderIsActive()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        Assert.True(engine.TryStartPonder(fen, 1500, 1, "position startpos moves e2e4", onCompleted: null, CancellationToken.None));
        await Task.Delay(50);
        Assert.True(engine.IsPonderActive);

        // Even with a tiny idle threshold, UnloadIfIdleAsync must not interrupt active ponder.
        await engine.UnloadIfIdleAsync(TimeSpan.FromMilliseconds(1));
        Assert.True(engine.IsPonderActive);
        Assert.Equal(1, engine.ProcessStartCount);

        engine.CancelPonder();
        await Task.Delay(120);
        Assert.False(engine.IsPonderActive);

        // Once ponder is inactive and idle threshold elapses, engine unloads cleanly.
        await engine.UnloadIfIdleAsync(TimeSpan.FromMilliseconds(1));
        EngineSearchResult restarted = await engine.SearchAsync(fen, 80, 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual("(none)", restarted.BestMove);
        Assert.Equal(2, engine.ProcessStartCount);
    }

    [Fact]
    public async Task PonderMiss_PreemptsActivePonderCleanlyAndSearchesNewPosition()
    {
        string? enginePath = FindStockfishExecutable();
        if (enginePath is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CHGHOST_REQUIRE_STOCKFISH"), "1", StringComparison.Ordinal))
                Assert.Fail("CHGHOST_REQUIRE_STOCKFISH=1 is set, but stockfish.exe was not found.");
            return;
        }

        const string ponderFen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string actualFen = "rnbqkbnr/pppppppp/8/8/3P4/8/PPP1PPPP/RNBQKBNR b KQkq - 0 1";
        await using var engine = new StockfishEngine(enginePath, AppSettings.CreateDefaults(), new TestLogger());
        await engine.EnsureRunningAsync(CancellationToken.None);

        Assert.True(engine.TryStartPonder(ponderFen, 5000, 1, "position startpos moves e2e4", onCompleted: null, CancellationToken.None));
        await Task.Delay(120);

        EngineSearchResult result = await engine.SearchOrAdoptPonderAsync(
            actualFen,
            moveTimeMs: 120,
            multiPv: 1,
            positionCommand: "position startpos moves d2d4",
            onPvUpdate: null,
            cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual("(none)", result.BestMove);
        Assert.Equal(EngineSearchOrigin.FreshSearch, result.Origin);
        Assert.Equal(1, engine.ProcessStartCount);
        Assert.Equal(SearchLifecycleState.Idle, engine.LifecycleState);
    }

    [Fact]
    public async Task DisposeAsyncCompletesWithoutAStartedProcess()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "stockfish.exe");
        var engine = new StockfishEngine(missingPath, AppSettings.CreateDefaults(), new TestLogger());

        await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1\nquit")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1\rstop")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1\0")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1 extra")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq -  0 1")]
    [InlineData(" ")]
    public async Task InvalidFenIsRejectedWithArgumentException(string invalidFen)
    {
        string missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "stockfish.exe");
        await using var engine = new StockfishEngine(missingPath, AppSettings.CreateDefaults(), new TestLogger());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.GetBestMoveAsync(invalidFen, 100, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.GetTopMovesAsync(invalidFen, 100, 2, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, "position fen rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1")]
    [InlineData("position startpos moves e2e4", "position startpos moves e2e4")]
    [InlineData("position startpos\nisready", "position fen rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1")]
    [InlineData("go movetime 100", "position fen rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1")]
    public void ResolvePositionCommandAcceptsOnlySafePositionCommands(string? supplied, string expected)
    {
        const string fen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

        Assert.Equal(expected, StockfishEngine.ResolvePositionCommand(fen, supplied));
    }

    [Fact]
    public void OrderCandidatesWithAuthoritativeBestMove_KeepsBestMoveFirstEvenWhenOtherLineHasHigherCp()
    {
        Assert.True(StockfishEngine.TryParseInfoPvLine("info depth 20 multipv 1 score cp 20 pv e2e4", out CandidateMove pv1));
        Assert.True(StockfishEngine.TryParseInfoPvLine("info depth 21 multipv 2 score cp 35 pv d2d4", out CandidateMove pv2));

        IReadOnlyList<CandidateMove> ordered = StockfishEngine.OrderCandidatesWithAuthoritativeBestMove(
            "e2e4",
            new[] { pv1, pv2 });

        Assert.Equal(2, ordered.Count);
        Assert.Equal("e2e4", ordered[0].Uci);
        Assert.Equal(1, ordered[0].MultiPvIndex);
        Assert.Equal("d2d4", ordered[1].Uci);
        Assert.Equal(2, ordered[1].MultiPvIndex);
    }

    [Fact]
    public void OrderCandidatesWithAuthoritativeBestMove_SynthesizesMissingBestMoveFirstAndPreservesAlternatives()
    {
        Assert.True(StockfishEngine.TryParseInfoPvLine("info depth 20 multipv 1 score cp 20 pv e2e4", out CandidateMove pv1));
        Assert.True(StockfishEngine.TryParseInfoPvLine("info depth 21 multipv 2 score cp 35 pv d2d4", out CandidateMove pv2));

        IReadOnlyList<CandidateMove> ordered = StockfishEngine.OrderCandidatesWithAuthoritativeBestMove(
            "g1f3",
            new[] { pv1, pv2 });

        Assert.Equal(3, ordered.Count);
        Assert.Equal("g1f3", ordered[0].Uci);
        Assert.Equal(1, ordered[0].MultiPvIndex);
        Assert.Equal("d2d4", ordered[1].Uci);
        Assert.Equal("e2e4", ordered[2].Uci);
    }

    [Theory]
    [InlineData(180, 3500, 3500)]
    [InlineData(3000, 3500, 4000)]
    [InlineData(60_000, 3500, 61_000)]
    public void SearchTimeoutCoversMoveTimePlusResponseMargin(int moveTimeMs, int commandTimeoutMs, int expected)
    {
        Assert.Equal(expected, StockfishEngine.GetSearchTimeoutMs(moveTimeMs, commandTimeoutMs));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 2)]
    [InlineData(12, 6)]
    [InlineData(20, 10)]
    public void BuildStartupOptionCommands_FullStrengthUsesConfiguredThreadsCappedByHalfProcessors(int processorCount, int expectedThreads)
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.FullStrength = true;
        settings.EngineThreads = 12;
        settings.EngineHashMb = 64;

        (int threads, int hashMb, IReadOnlyList<string> commands) =
            StockfishEngine.BuildStartupOptionCommands(settings, processorCount);

        Assert.Equal(expectedThreads, threads);
        Assert.Equal(256, hashMb);
        Assert.Contains($"setoption name Threads value {expectedThreads}", commands);
        Assert.Contains("setoption name Hash value 256", commands);
        Assert.Contains("setoption name MultiPV value 1", commands);
        Assert.Contains("setoption name Move Overhead value 40", commands);
        Assert.Contains("setoption name UCI_LimitStrength value false", commands);
        Assert.Contains("setoption name Skill Level value 20", commands);
        Assert.DoesNotContain(commands, c => c.Contains("UCI_Elo", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildStartupOptionCommands_LimitedStrengthRespectsTargetEloAndConfiguredResources()
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.FullStrength = false;
        settings.TargetElo = 1850;
        settings.EngineThreads = 2;
        settings.EngineHashMb = 64;

        (int threads, int hashMb, IReadOnlyList<string> commands) =
            StockfishEngine.BuildStartupOptionCommands(settings, processorCount: 16);

        Assert.Equal(2, threads);
        Assert.Equal(64, hashMb);
        Assert.Contains("setoption name Threads value 2", commands);
        Assert.Contains("setoption name Hash value 64", commands);
        Assert.Contains("setoption name UCI_LimitStrength value true", commands);
        Assert.Contains("setoption name UCI_Elo value 1850", commands);
    }

    [Fact]
    public void BuildStartupOptionCommands_AutoThreadsAreCappedByHalfProcessors()
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.EngineThreads = 0;

        (int threads, _, IReadOnlyList<string> commands) =
            StockfishEngine.BuildStartupOptionCommands(settings, processorCount: 16);

        Assert.Equal(8, threads);
        Assert.Contains("setoption name Threads value 8", commands);
    }

    [Fact]
    public void BuildStartupOptionCommands_EmitsSyzygyOnlyForExistingDirectory()
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.SyzygyPath = AppContext.BaseDirectory;

        (_, _, IReadOnlyList<string> existingPathCommands) =
            StockfishEngine.BuildStartupOptionCommands(settings, processorCount: 16);
        Assert.Contains($"setoption name SyzygyPath value {AppContext.BaseDirectory}", existingPathCommands);

        settings.SyzygyPath = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        (_, _, IReadOnlyList<string> missingPathCommands) =
            StockfishEngine.BuildStartupOptionCommands(settings, processorCount: 16);
        Assert.DoesNotContain(missingPathCommands, command => command.StartsWith("setoption name SyzygyPath ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BoundedStdoutReader_ReadsLinesAcrossChunkBoundaries()
    {
        // Строки длиннее одного 8KB-чунка и с \r\n-завершением.
        string longToken = new('a', StockfishEngine.MaxLineLength - 10);
        string payload = $"info depth 1 seldepth 2\r\n{longToken}\r\nbestmove e2e4";
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
        var reader = new StockfishEngine.BoundedStdoutReader(stream);

        Assert.Equal("info depth 1 seldepth 2", await reader.ReadLineAsync());
        Assert.Equal(longToken, await reader.ReadLineAsync());
        Assert.Equal("bestmove e2e4", await reader.ReadLineAsync());
        Assert.Null(await reader.ReadLineAsync());
    }

    [Fact]
    public async Task BoundedStdoutReader_AllowsLineOfExactlyMaxLength()
    {
        string maxLine = new('x', StockfishEngine.MaxLineLength);
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(maxLine + "\nnext\n"));
        var reader = new StockfishEngine.BoundedStdoutReader(stream);

        Assert.Equal(maxLine, await reader.ReadLineAsync());
        Assert.Equal("next", await reader.ReadLineAsync());
        Assert.Null(await reader.ReadLineAsync());
    }

    [Fact]
    public async Task BoundedStdoutReader_ThrowsOnLineLongerThanMaxWithoutNewline()
    {
        string oversized = new('y', StockfishEngine.MaxLineLength + 1);
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(oversized));
        var reader = new StockfishEngine.BoundedStdoutReader(stream);

        await Assert.ThrowsAsync<StockfishEngine.OutputLineOverflowException>(() => reader.ReadLineAsync());
    }

    [Fact]
    public async Task BoundedStdoutReader_ThrowsOnEndlessLineAcrossMultipleReads()
    {
        // 3 x MaxLineLength байт без '\n' — переполнение должно сработать до EOF.
        var payload = new byte[StockfishEngine.MaxLineLength * 3];
        Array.Fill(payload, (byte)'z');
        await using var stream = new MemoryStream(payload);
        var reader = new StockfishEngine.BoundedStdoutReader(stream);

        await Assert.ThrowsAsync<StockfishEngine.OutputLineOverflowException>(() => reader.ReadLineAsync());
    }

    private static string? FindStockfishExecutable()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "Release_Build", "stockfish.exe");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }
        return null;
    }

    private sealed class TestLogger : IAppLogger
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }
}
