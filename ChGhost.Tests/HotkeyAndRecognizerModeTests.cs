using ChGhost.Core.Native;

namespace ChGhost.Tests;

public class HotkeyAndRecognizerModeTests
{
    [Fact]
    public void ModNoRepeatConstantMatchesWin32Specification()
    {
        Assert.Equal(0x4000u, Win32Interop.ModNoRepeat);
        Assert.Equal(Win32Interop.ModNoRepeat, Win32Interop.MOD_NOREPEAT);
    }

    [Fact]
    public void HotkeyDefinitionsIncludeUniqueAltQAndAltM()
    {
        var hotkeys = MainWindow.GetHotkeyDefinitions();

        Assert.Equal(hotkeys.Length, hotkeys.Select(h => h.Id).Distinct().Count());
        Assert.Equal(hotkeys.Length, hotkeys.Select(h => h.Key).Distinct().Count());
        Assert.Contains(hotkeys, h => h.Id == 9 && h.Key == 0x51 && h.Name == "Alt+Q");
        Assert.Contains(hotkeys, h => h.Id == 13 && h.Key == 0x56 && h.Name == "Alt+V");
        Assert.Contains(hotkeys, h => h.Id == 18 && h.Key == 0x4D && h.Name == "Alt+M");
    }

    [Fact]
    public void OverlayHotkeyRegistrationFallsBackToAltX()
    {
        var attemptedKeys = new List<uint>();

        var result = MainWindow.RegisterHotKeyWithFallback(
            (13, 0x56, "Alt+V"),
            (0x58, "Alt+X"),
            (uint key, out int errorCode) =>
            {
                attemptedKeys.Add(key);
                errorCode = 1409;
                return key == 0x58;
            });

        Assert.True(result.Success);
        Assert.True(result.UsedFallback);
        Assert.Equal("Alt+X", result.Name);
        Assert.Equal(new uint[] { 0x56, 0x58 }, attemptedKeys);
    }

    [Fact]
    public void BuildHotkeyRegistrationWarningIncludesAltF4HintWhenAltQFails()
    {
        Assert.Equal(string.Empty, MainWindow.BuildHotkeyRegistrationWarning(Array.Empty<string>()));

        string nonExitWarning = MainWindow.BuildHotkeyRegistrationWarning(new[] { "Alt+V" });
        Assert.Contains("Alt+V", nonExitWarning);
        Assert.DoesNotContain("Alt+F4", nonExitWarning);

        string exitWarning = MainWindow.BuildHotkeyRegistrationWarning(new[] { "Alt+V", "Alt+Q" });
        Assert.Contains("Alt+V", exitWarning);
        Assert.Contains("Alt+Q", exitWarning);
        Assert.Contains("Alt+F4", exitWarning);
    }

    [Theory]
    [InlineData(true, false, true, 250, false)]   // RecoveryJustCompleted: instant restore, no replayed delay
    [InlineData(false, false, true, 250, true)]  // Ordinary cache hit: pacing delay replayed (Alt+T contract)
    [InlineData(false, true, true, 250, false)]   // Alt+R force recalculation: instant
    [InlineData(false, false, false, 250, false)] // Pacing disabled
    [InlineData(false, false, true, 0, false)]    // No delay was applied for the cached result
    public void ShouldReplayCachedPacingDelay_OnlyForNonRecoveryNonForcedCacheHits(
        bool recoveryJustCompleted,
        bool forceCalculate,
        bool humanPacingEnabled,
        int appliedDelayMs,
        bool expected)
    {
        bool actual = MainWindow.ShouldReplayCachedPacingDelay(
            recoveryJustCompleted,
            forceCalculate,
            humanPacingEnabled,
            appliedDelayMs);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, 450, 450, 450)]  // Rapid preset above the floor keeps its interval
    [InlineData(true, 120, 450, 400)]   // Blitz backs off to the 400 ms floor
    [InlineData(false, 200, 200, 400)]  // User-lowered intervals never speed up during occlusion
    public void ComputeOcclusionScanInterval_NeverSpeedsUpTheScan(bool isBlitzTurboMode, int blitzMs, int rapidMs, int expectedMs)
    {
        int actual = MainWindow.ComputeOcclusionScanIntervalMs(isBlitzTurboMode, blitzMs, rapidMs);

        Assert.Equal(expectedMs, actual);
    }

    [Fact]
    public void ResolveOnnxModelPathPrefersPrimaryThenFallbackThenReturnsMissingPrimary()
    {
        using var directory = new TemporaryDirectory();
        string modelsDir = Path.Combine(directory.Path, "models");
        Directory.CreateDirectory(modelsDir);

        string primaryPath = Path.Combine(modelsDir, "pieces_48x48_tiny.onnx");
        string fallbackPath = Path.Combine(modelsDir, "pieces_64x64.onnx");

        var missing = MainWindow.ResolveOnnxModelPath("models/pieces_48x48_tiny.onnx", directory.Path);
        Assert.Equal(primaryPath, missing.Path);
        Assert.False(missing.UsedFallback);

        File.WriteAllBytes(fallbackPath, [0x08, 0x01]);
        var fallback = MainWindow.ResolveOnnxModelPath("models/pieces_48x48_tiny.onnx", directory.Path);
        Assert.Equal(fallbackPath, fallback.Path);
        Assert.True(fallback.UsedFallback);

        File.WriteAllBytes(primaryPath, [0x08, 0x01]);
        var primary = MainWindow.ResolveOnnxModelPath("models/pieces_48x48_tiny.onnx", directory.Path);
        Assert.Equal(primaryPath, primary.Path);
        Assert.False(primary.UsedFallback);
    }

    [Theory]
    [InlineData(false, false, false, true, 2600, true, "ChGhost · Белые · Пауза · Рапид · ONNX")]
    [InlineData(true, true, true, false, 2100, false, "ChGhost · Чёрные · Анализ · Блиц · 2100 · Шаблоны")]
    public void FormatOverlayHeaderReflectsActiveRecognizerMode(
        bool playAsBlack,
        bool isRunning,
        bool isBlitz,
        bool fullStrength,
        int targetElo,
        bool usingOnnx,
        string expected)
    {
        string header = MainWindow.FormatOverlayHeader(playAsBlack, isRunning, isBlitz, fullStrength, targetElo, usingOnnx);
        Assert.Equal(expected, header);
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
