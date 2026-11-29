using System.Diagnostics;
using System.Threading.Channels;
using ChGhost.Core.Contracts;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public class StockfishStdoutBoundedTests
{
    [Fact]
    public void TruncateLine_LimitsSingleLineToSixteenKilobytes()
    {
        string longLine = new string('x', StockfishEngine.MaxLineLength + 100);

        string truncated = StockfishEngine.TruncateLine(longLine);

        Assert.Equal(StockfishEngine.MaxLineLength, truncated.Length);
        Assert.Equal("short", StockfishEngine.TruncateLine("short"));
        Assert.Equal(string.Empty, StockfishEngine.TruncateLine(string.Empty));
    }

    [Fact]
    public async Task ReadOutput_FullBoundedChannelTerminatesTheFloodingProcess()
    {
        // A live process with a readable stdout (interactive cmd answers `echo`).
        string cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        Assert.True(File.Exists(cmdPath));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = cmdPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            }
        };
        Assert.True(process.Start());
        process.StandardInput.WriteLine("echo flood-probe");
        process.StandardInput.Flush();

        string missingEnginePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "stockfish.exe");
        var engine = new StockfishEngine(missingEnginePath, AppSettings.CreateDefaults(), new TestLogger());

        // Pre-fill the bounded channel to capacity: the very first line read from the
        // process cannot be written -> overflow path must kill the flooding process.
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(StockfishEngine.OutputChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        for (int i = 0; i < StockfishEngine.OutputChannelCapacity; i++)
            Assert.True(channel.Writer.TryWrite($"padding_{i}"));
        Assert.False(channel.Writer.TryWrite("overflow-before-read"));

        await engine.ReadOutputAsync(process, channel.Writer).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, engine.StdoutOverflowKillCount);
        // Kill is synchronous (TerminateProcess); HasExited avoids the known WaitForExit(timeout)
        // quirk with redirected stdout handles.
        Assert.True(process.HasExited, "The flooding process must be terminated on overflow.");
        Assert.Equal(-1, process.ExitCode);

        // The channel keeps its buffered items readable, then surfaces the overflow error.
        int drained = 0;
        while (channel.Reader.TryRead(out _))
            drained++;
        Assert.Equal(StockfishEngine.OutputChannelCapacity, drained);

        var readException = await Assert.ThrowsAsync<ChannelClosedException>(
            () => channel.Reader.ReadAsync().AsTask());
        Assert.IsType<InvalidOperationException>(readException.InnerException);
        Assert.Contains("bounded output buffer", readException.InnerException!.Message);
    }

    [Fact]
    public async Task CompleteOutputChannel_DisposedProcess_CompletesChannelWithoutReadingError()
    {
        // Штатная остановка может освободить Process до того, как читатель
        // дойдёт до завершения: доступ к HasExited/ExitCode бросает
        // ObjectDisposedException/InvalidOperationException, которые не должны
        // попадать в лог как «Error while reading Stockfish output.».
        var process = new Process();
        process.Dispose();

        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        StockfishEngine.CompleteOutputChannel(process, channel.Writer);

        Assert.True(channel.Reader.Completion.IsCompleted);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(
            () => channel.Reader.ReadAsync().AsTask());
        Assert.Null(closed.InnerException);
    }

    [Fact]
    public async Task CompleteOutputChannel_ExitedProcess_SurfacesExitCodeThroughChannel()
    {
        string cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        Assert.True(File.Exists(cmdPath));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = cmdPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            }
        };
        Assert.True(process.Start());
        process.StandardInput.WriteLine("exit");
        process.StandardInput.Flush();
        // Без синхронного WaitForExit: с перенаправленным stdout он известен дедлоком.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!process.HasExited && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(process.HasExited);

        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        StockfishEngine.CompleteOutputChannel(process, channel.Writer);

        var closed = await Assert.ThrowsAsync<ChannelClosedException>(
            () => channel.Reader.ReadAsync().AsTask());
        var failure = Assert.IsType<InvalidOperationException>(closed.InnerException);
        Assert.Contains("exited with code", failure.Message, StringComparison.Ordinal);
    }

    private sealed class TestLogger : IAppLogger
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }
}
