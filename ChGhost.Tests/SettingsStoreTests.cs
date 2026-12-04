using System.Text.Json;
using ChGhost.Core.Configuration;
using ChGhost.Core.Contracts;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public class SettingsStoreTests
{
    [Fact]
    public void MissingSettingsFileIsCreatedWithDefaults()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(path, new TestLogger());

        AppSettings settings = store.Load();

        Assert.True(File.Exists(path));
        Assert.Equal(4, settings.EngineThreads);
        Assert.Equal(4, settings.EffectiveEngineThreads);
        Assert.Equal(64, settings.EngineHashMb);
        Assert.Equal(35, settings.ScanIntervalBlitzMs);
        Assert.Equal(2600, settings.TargetElo);
        Assert.Equal("Auto", settings.RecognizerMode);
        Assert.Equal("models/pieces_48x48_tiny.onnx", settings.OnnxModelPath);
        Assert.True(settings.AntiDrawEnabled);
        Assert.Equal(3, settings.AntiDrawMultiPv);
        Assert.Equal(40, settings.MoveOverheadMs);
        Assert.Equal(string.Empty, settings.SyzygyPath);
        Assert.True(settings.StreamingPvEnabled);
        Assert.Equal(10, settings.StreamingMinDepth);
        Assert.Equal(40, settings.StreamingUiThrottleMs);
        Assert.Equal(25, settings.StreamingSwitchHysteresisCp);
        Assert.True(settings.PonderEnabled);
        Assert.True(settings.LazyAntiDrawMultiPv);
    }

    [Fact]
    public void SettingsCanBeSavedAndLoaded()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(path, new TestLogger());
        var settings = AppSettings.CreateDefaults();
        settings.EngineThreads = 8;
        settings.EngineHashMb = 1024;
        settings.FullStrength = false;
        settings.MoveTimeRapidMs = 900;
        settings.AntiDrawEnabled = false;
        settings.AntiDrawMultiPv = 5;
        settings.MoveOverheadMs = 55;
        settings.StreamingPvEnabled = false;
        settings.StreamingMinDepth = 14;
        settings.StreamingUiThrottleMs = 75;
        settings.PonderEnabled = false;
        settings.LazyAntiDrawMultiPv = false;
        string tablebases = Path.Combine(directory.Path, "tablebases");
        settings.SyzygyPath = tablebases;

        store.Save(settings);
        AppSettings loaded = store.Load();

        Assert.Equal(8, loaded.EngineThreads);
        Assert.Equal(1024, loaded.EngineHashMb);
        Assert.False(loaded.FullStrength);
        Assert.Equal(900, loaded.MoveTimeRapidMs);
        Assert.False(loaded.AntiDrawEnabled);
        Assert.Equal(5, loaded.AntiDrawMultiPv);
        Assert.Equal(55, loaded.MoveOverheadMs);
        Assert.False(loaded.StreamingPvEnabled);
        Assert.Equal(14, loaded.StreamingMinDepth);
        Assert.Equal(75, loaded.StreamingUiThrottleMs);
        Assert.False(loaded.PonderEnabled);
        Assert.False(loaded.LazyAntiDrawMultiPv);
        Assert.Equal(tablebases, loaded.SyzygyPath);
    }

    [Fact]
    public void InvalidJsonLogsAndRecoversToDefaults()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        File.WriteAllText(path, "{broken");
        var logger = new TestLogger();

        AppSettings settings = new SettingsStore(path, logger).Load();

        Assert.Equal(64, settings.EngineHashMb);
        Assert.Equal(2600, settings.TargetElo);
        Assert.NotEmpty(logger.Errors);
        Assert.True(JsonDocument.Parse(File.ReadAllText(path)).RootElement.ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public void InvalidResourceValuesAreClamped()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        File.WriteAllText(path, """
            {
              "EngineThreads": 500,
              "EngineHashMb": 1,
              "MoveTimeBlitzMs": -20,
              "MoveTimeRapidMs": 90000,
              "ScanIntervalBlitzMs": 1,
              "ScanIntervalRapidMs": 90000,
              "CommandTimeoutMs": 1
            }
            """);

        AppSettings settings = new SettingsStore(path, new TestLogger()).Load();

        Assert.Equal(16, settings.EngineThreads);
        Assert.Equal(16, settings.EngineHashMb);
        Assert.Equal(10, settings.MoveTimeBlitzMs);
        Assert.Equal(60_000, settings.MoveTimeRapidMs);
        Assert.Equal(20, settings.ScanIntervalBlitzMs);
        Assert.Equal(10_000, settings.ScanIntervalRapidMs);
        Assert.Equal(250, settings.CommandTimeoutMs);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(7, 6)]
    public void AntiDrawMultiPvIsClamped(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.AntiDrawMultiPv = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.AntiDrawMultiPv);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1001, 1000)]
    public void MoveOverheadIsClamped(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.MoveOverheadMs = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.MoveOverheadMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("tb\u0000bad")]
    [InlineData("tb\nquit")]
    public void InvalidSyzygyPathIsNormalizedToEmpty(string? configured)
    {
        var settings = AppSettings.CreateDefaults();
        settings.SyzygyPath = configured!;

        settings.Normalize();

        Assert.Equal(string.Empty, settings.SyzygyPath);
    }

    [Theory]
    [InlineData(-3, 1, 1)]
    [InlineData(500, 16, 16)]
    public void EngineThreadsAreClampedOrResolved(int configured, int expectedMinimum, int expectedMaximum)
    {
        var settings = AppSettings.CreateDefaults();
        settings.EngineThreads = configured;

        settings.Normalize();

        Assert.InRange(settings.EffectiveEngineThreads, expectedMinimum, expectedMaximum);
    }

    [Fact]
    public void ZeroEngineThreadsResolvesFromProcessorCountWithinLimits()
    {
        var settings = AppSettings.CreateDefaults();
        settings.EngineThreads = 0;

        Assert.Equal(Math.Clamp(Environment.ProcessorCount - 2, 1, 16), settings.EffectiveEngineThreads);
        Assert.Equal(0, settings.EngineThreads);
    }

    [Theory]
    [InlineData("auto", "Auto")]
    [InlineData("ONNX", "Onnx")]
    [InlineData(" Template ", "Template")]
    [InlineData("unknown", "Auto")]
    public void RecognizerModeIsNormalizedCaseInsensitively(string configured, string expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.RecognizerMode = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.RecognizerMode);
    }

    [Fact]
    public void OnnxModelPathFallsBackWhenBlank()
    {
        var settings = AppSettings.CreateDefaults();
        settings.OnnxModelPath = " ";

        settings.Normalize();

        Assert.Equal("models/pieces_48x48_tiny.onnx", settings.OnnxModelPath);
    }

    [Theory]
    [InlineData(1, 16)]
    [InlineData(5000, 4096)]
    public void EngineHashIsClampedToSafeMemoryRange(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.EngineHashMb = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.EngineHashMb);
    }

    [Theory]
    [InlineData(-50, 0)]
    [InlineData(0, 0)]
    [InlineData(45, 45)]
    [InlineData(300, 300)]
    [InlineData(301, 300)]
    [InlineData(2000, 300)]
    public void HumanMaxCpLossIsClampedToMaximum300(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.HumanMaxCpLoss = configured;

        settings.Normalize();

        Assert.InRange(settings.HumanMaxCpLoss, 0, 300);
        Assert.Equal(expected, settings.HumanMaxCpLoss);
    }

    [Theory]
    [InlineData("Auto", true)]
    [InlineData("Onnx", true)]
    [InlineData("Template", false)]
    public void UseOnnxRecognizerReflectsRecognizerMode(string recognizerMode, bool expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.RecognizerMode = recognizerMode;

        Assert.Equal(expected, settings.UseOnnxRecognizer);
    }

    [Fact]
    public void UseOnnxRecognizerTogglePersistsAcrossSaveAndLoad()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(path, new TestLogger());

        var settings = store.Load();
        Assert.True(settings.UseOnnxRecognizer);

        settings.UseOnnxRecognizer = false;
        store.Save(settings);

        AppSettings reloadedTemplate = store.Load();
        Assert.False(reloadedTemplate.UseOnnxRecognizer);
        Assert.Equal("Template", reloadedTemplate.RecognizerMode);

        reloadedTemplate.UseOnnxRecognizer = true;
        store.Save(reloadedTemplate);

        AppSettings reloadedOnnx = store.Load();
        Assert.True(reloadedOnnx.UseOnnxRecognizer);
        Assert.Equal("Onnx", reloadedOnnx.RecognizerMode);
        Assert.False(reloadedOnnx.CaptureTargetWindowDirect);

        reloadedOnnx.CaptureTargetWindowDirect = true;
        store.Save(reloadedOnnx);
        AppSettings reloadedDirect = store.Load();
        Assert.True(reloadedDirect.CaptureTargetWindowDirect);
    }

    [Fact]
    public void CorruptSettingsJsonIsBackedUpBeforeDefaultsRewrite()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "settings.json");
        const string corruptContent = "{broken-settings";
        File.WriteAllText(path, corruptContent);

        AppSettings settings = new SettingsStore(path, new TestLogger()).Load();

        Assert.Equal(64, settings.EngineHashMb);
        string backupPath = path + ".corrupt.bak";
        Assert.True(File.Exists(backupPath));
        Assert.Equal(corruptContent, File.ReadAllText(backupPath));
        // Исходный файл перезаписан валидными дефолтами.
        Assert.True(JsonDocument.Parse(File.ReadAllText(path)).RootElement.ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public void WriteAllTextAtomicOverwritesAndLeavesNoTmpFile()
    {
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "nested", "profile.json");

        SettingsStore.WriteAllTextAtomic(path, "{\"v\":1}");
        SettingsStore.WriteAllTextAtomic(path, "{\"v\":2}");

        Assert.Equal("{\"v\":2}", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(10, 10)]
    [InlineData(100, 40)]
    public void StreamingMinDepthIsClamped(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.StreamingMinDepth = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.StreamingMinDepth);
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(0, 0)]
    [InlineData(40, 40)]
    [InlineData(5000, 1000)]
    public void StreamingUiThrottleMsIsClamped(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.StreamingUiThrottleMs = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.StreamingUiThrottleMs);
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(0, 0)]
    [InlineData(25, 25)]
    [InlineData(300, 300)]
    [InlineData(500, 300)]
    public void StreamingSwitchHysteresisCpIsClamped(int configured, int expected)
    {
        var settings = AppSettings.CreateDefaults();
        settings.StreamingSwitchHysteresisCp = configured;

        settings.Normalize();

        Assert.Equal(expected, settings.StreamingSwitchHysteresisCp);
    }

    private sealed class TestLogger : IAppLogger
    {
        public List<string> Errors { get; } = new();
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) => Errors.Add(message);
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
