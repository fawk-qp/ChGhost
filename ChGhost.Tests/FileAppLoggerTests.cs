using ChGhost.Core.Diagnostics;

namespace ChGhost.Tests;

public class FileAppLoggerTests
{
    [Fact]
    public async Task ConcurrentWritesAreSerialized()
    {
        using var directory = new TemporaryDirectory();
        var logger = new FileAppLogger(directory.Path);

        await Task.WhenAll(Enumerable.Range(0, 40)
            .Select(index => Task.Run(() => logger.Info($"entry-{index}"))));

        string logPath = Path.Combine(directory.Path, "logs", "chghost.log");
        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(40, lines.Length);
        foreach (int index in Enumerable.Range(0, 40))
            Assert.Contains(lines, line => line.Contains($"entry-{index}", StringComparison.Ordinal));
    }

    [Fact]
    public void LogRotatesAfterExceedingTwoMegabytes()
    {
        using var directory = new TemporaryDirectory();
        var logger = new FileAppLogger(directory.Path);
        logger.Info(new string('x', 2 * 1024 * 1024));
        logger.Info("after-rotation");

        string logPath = Path.Combine(directory.Path, "logs", "chghost.log");
        Assert.True(File.Exists(logPath + ".1"));
        Assert.Contains("after-rotation", File.ReadAllText(logPath), StringComparison.Ordinal);
    }

    [Fact]
    public void LockedRotationTargetDoesNotBlockCurrentLogWrites()
    {
        using var directory = new TemporaryDirectory();
        var logger = new FileAppLogger(directory.Path);
        string logPath = Path.Combine(directory.Path, "logs", "chghost.log");
        string rotatedPath = logPath + ".1";

        // Два больших сообщения: второй вызов ротирует chghost.log в chghost.log.1.
        logger.Info(new string('x', 2 * 1024 * 1024));
        logger.Info("trigger-first-rotation");
        Assert.True(File.Exists(rotatedPath));

        // Блокируем .1 эксклюзивно, наполняем текущий лог и пишем маркер:
        // ротация упадёт на Delete(.1), но запись всё равно допишется в chghost.log.
        using (var locked = new FileStream(rotatedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            logger.Info(new string('y', 2 * 1024 * 1024));
            logger.Info("survived-locked-rotation");
        }

        // Запись продолжает дописываться в chghost.log, несмотря на занятый .1.
        Assert.Contains("survived-locked-rotation", File.ReadAllText(logPath), StringComparison.Ordinal);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
