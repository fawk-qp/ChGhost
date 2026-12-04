using System.Drawing;
using ChGhost.Core.Configuration;
using ChGhost.Core.Contracts;
using ChGhost.Core.Models;
using ChGhost.Core.Native;
using ChGhost.Core.Tracking;
using ChGhost.Core.Vision;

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
    public void InvalidKingCountWarningIsDedupedAndRearmedByValidFrame()
    {
        (int White, int Black)? lastInvalid = null;

        Assert.True(MainWindow.ShouldLogInvalidKingCount(0, 1, ref lastInvalid));
        for (int tick = 0; tick < 20; tick++)
            Assert.False(MainWindow.ShouldLogInvalidKingCount(0, 1, ref lastInvalid));

        Assert.False(MainWindow.ShouldLogInvalidKingCount(1, 1, ref lastInvalid));
        Assert.Null(lastInvalid);
        Assert.True(MainWindow.ShouldLogInvalidKingCount(0, 1, ref lastInvalid));
        Assert.False(MainWindow.ShouldLogInvalidKingCount(0, 1, ref lastInvalid));
        Assert.True(MainWindow.ShouldLogInvalidKingCount(1, 0, ref lastInvalid));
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

    [Fact]
    public void DecideRecognizerToggle_ProtectsActiveOnnxAndDoesNotOverwriteSettingsWithTemplate()
    {
        using var directory = new TemporaryDirectory();
        string settingsPath = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(settingsPath, new NullLogger());
        var settings = AppSettings.CreateDefaults();
        settings.RecognizerMode = "Onnx";
        store.Save(settings);

        bool ensureCalled = false;
        var decision = MainWindow.DecideRecognizerToggle(
            isUsingOnnx: true,
            isOnnxReady: true,
            modelFileAvailable: true,
            tryEnsureOnnx: () => { ensureCalled = true; return true; });

        bool persisted = MainWindow.TryApplyRecognizerToggleSettings(
            decision,
            settings,
            () => store.Save(settings));

        Assert.Equal(MainWindow.RecognizerToggleDecision.KeepOnnxProtected, decision);
        Assert.False(ensureCalled);
        Assert.False(persisted);

        AppSettings reloaded = store.Load();
        Assert.Equal("Onnx", reloaded.RecognizerMode);
        Assert.True(reloaded.UseOnnxRecognizer);
    }

    [Fact]
    public void DecideRecognizerToggle_FallsBackToTemplateOnlyWhenOnnxIsUnavailableWithoutSavingTemplate()
    {
        using var directory = new TemporaryDirectory();
        string settingsPath = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(settingsPath, new NullLogger());
        var settings = AppSettings.CreateDefaults();
        settings.RecognizerMode = "Onnx";
        store.Save(settings);

        var decisionWhenMissingModel = MainWindow.DecideRecognizerToggle(
            isUsingOnnx: true,
            isOnnxReady: true,
            modelFileAvailable: false,
            tryEnsureOnnx: () => false);
        var decisionWhenNotReady = MainWindow.DecideRecognizerToggle(
            isUsingOnnx: true,
            isOnnxReady: false,
            modelFileAvailable: true,
            tryEnsureOnnx: () => false);

        Assert.Equal(MainWindow.RecognizerToggleDecision.FallbackToTemplate, decisionWhenMissingModel);
        Assert.Equal(MainWindow.RecognizerToggleDecision.FallbackToTemplate, decisionWhenNotReady);
        Assert.False(MainWindow.TryApplyRecognizerToggleSettings(decisionWhenMissingModel, settings, () => store.Save(settings)));
        Assert.Equal("Onnx", store.Load().RecognizerMode);
    }

    [Fact]
    public void DecideRecognizerToggle_SwitchesTemplateToOnnxAndPersistsWhenAvailable()
    {
        using var directory = new TemporaryDirectory();
        string settingsPath = Path.Combine(directory.Path, "settings.json");
        var store = new SettingsStore(settingsPath, new NullLogger());
        var settings = AppSettings.CreateDefaults();
        settings.RecognizerMode = "Template";
        store.Save(settings);

        var unavailable = MainWindow.DecideRecognizerToggle(
            isUsingOnnx: false,
            isOnnxReady: false,
            modelFileAvailable: false,
            tryEnsureOnnx: () => false);
        Assert.Equal(MainWindow.RecognizerToggleDecision.KeepTemplateOnnxUnavailable, unavailable);
        Assert.False(MainWindow.TryApplyRecognizerToggleSettings(unavailable, settings, () => store.Save(settings)));
        Assert.Equal("Template", store.Load().RecognizerMode);

        var switchToOnnx = MainWindow.DecideRecognizerToggle(
            isUsingOnnx: false,
            isOnnxReady: false,
            modelFileAvailable: true,
            tryEnsureOnnx: () => true);
        Assert.Equal(MainWindow.RecognizerToggleDecision.SwitchToOnnx, switchToOnnx);
        Assert.True(MainWindow.TryApplyRecognizerToggleSettings(switchToOnnx, settings, () => store.Save(settings)));

        AppSettings reloaded = store.Load();
        Assert.Equal("Onnx", reloaded.RecognizerMode);
        Assert.True(reloaded.UseOnnxRecognizer);
    }

    [Fact]
    public void ShouldDeferScanForPendingOppositeFlip_BlocksEvenDuringForceCalculateLogic()
    {
        Assert.True(MainWindow.ShouldDeferScanForPendingOppositeFlip(
            confirmedAutoFlip: false,
            pendingFlip: true,
            currentPlayAsBlack: false));
        Assert.True(MainWindow.ShouldDeferScanForPendingOppositeFlip(
            confirmedAutoFlip: false,
            pendingFlip: false,
            currentPlayAsBlack: true));

        Assert.False(MainWindow.ShouldDeferScanForPendingOppositeFlip(
            confirmedAutoFlip: true,
            pendingFlip: true,
            currentPlayAsBlack: false));
        Assert.False(MainWindow.ShouldDeferScanForPendingOppositeFlip(
            confirmedAutoFlip: false,
            pendingFlip: false,
            currentPlayAsBlack: false));
        Assert.False(MainWindow.ShouldDeferScanForPendingOppositeFlip(
            confirmedAutoFlip: false,
            pendingFlip: null,
            currentPlayAsBlack: false));
    }

    [Fact]
    public void PrepareExplicitFullRescan_InvalidatesOnnxCacheSoIdenticalFrameReRunsInference()
    {
        var steps = new List<string>();
        MainWindow.PrepareExplicitFullRescan(
            () => steps.Add("invalidateScan"),
            () => steps.Add("invalidateOnnx"),
            () => steps.Add("resetTracking"),
            () => steps.Add("resetOverlay"));
        Assert.Equal(["invalidateScan", "invalidateOnnx", "resetTracking", "resetOverlay"], steps);

        string? modelPath = FindTinyModel();
        if (modelPath is null)
            return;

        using var recognizer = new OnnxBoardRecognizer(modelPath);
        using var board = CreateCheckerboardBitmap(256);
        recognizer.Recognize(board, playAsBlack: false);
        recognizer.Recognize(board, playAsBlack: false);
        Assert.True(recognizer.LastFrameFastPathed);

        MainWindow.PrepareExplicitFullRescan(
            () => { },
            recognizer.InvalidateCache,
            () => { },
            () => { });

        recognizer.Recognize(board, playAsBlack: false);
        Assert.False(recognizer.LastFrameFastPathed);
        Assert.Equal(64, recognizer.LastDirtySquareCount);
    }

    [Fact]
    public void BuildFullFen_UsesTrackedWhiteToMoveWithSideFallback()
    {
        var grid = new char[8, 8];
        var asBlackStart = new TrackingUpdate
        {
            Grid = grid,
            StableFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR",
            CastlingRights = "KQkq",
            WhiteToMove = true
        };
        Assert.Equal(
            "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1",
            MainWindow.BuildFullFen(asBlackStart, playAsBlack: true));

        var waitingEpAsWhite = new TrackingUpdate
        {
            Grid = grid,
            StableFen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR",
            CastlingRights = "KQkq",
            EnPassantTarget = "e3",
            HalfmoveClock = 0,
            FullmoveNumber = 1,
            WhiteToMove = false
        };
        Assert.Equal(
            "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1",
            MainWindow.BuildFullFen(waitingEpAsWhite, playAsBlack: false));

        var unknownMidgameAsBlack = new TrackingUpdate
        {
            Grid = grid,
            StableFen = "4k3/8/8/8/8/8/8/4K3",
            CastlingRights = "-",
            WhiteToMove = null
        };
        Assert.Equal("4k3/8/8/8/8/8/8/4K3 b - - 0 1", MainWindow.BuildFullFen(unknownMidgameAsBlack, playAsBlack: true));
    }

    [Fact]
    public void ValidateTrackingBeforeCommit_AndClearHintFields_PreventStaleArrowAndDirtyState()
    {
        var illegalGrid = new char[8, 8];
        for (int r = 0; r < 8; r++)
            for (int c = 0; c < 8; c++)
                illegalGrid[r, c] = '1';
        illegalGrid[7, 4] = 'K';
        illegalGrid[0, 4] = 'k';
        illegalGrid[1, 4] = 'R'; // Opponent king left in check while White is to move -> illegal

        var forcedIllegal = new TrackingUpdate
        {
            Grid = illegalGrid,
            StableFen = "4k3/4R3/8/8/8/8/8/4K3",
            CastlingRights = "-",
            IsValid = true,
            IsIllegalPosition = false,
            WhiteKings = 1,
            BlackKings = 1,
            WhiteToMove = null
        };

        var validation = MainWindow.ValidateTrackingBeforeCommit(forcedIllegal, playAsBlack: false);
        Assert.False(validation.IsLegal);
        Assert.False(string.IsNullOrWhiteSpace(validation.Reason));

        var advisorMoves = new List<string> { "d2d4", "g1f3" };
        string bestMove = "e2e4";
        string rusText = "Пешка e2 -> e4";
        bool isCastling = true;
        string? activeFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

        MainWindow.ClearHintFields(advisorMoves, ref bestMove, ref rusText, ref isCastling, ref activeFen);

        Assert.Empty(advisorMoves);
        Assert.Equal("", bestMove);
        Assert.Equal("", rusText);
        Assert.False(isCastling);
        Assert.Null(activeFen);
    }

    [Fact]
    public void XRayOverlayStaticResources_AreFrozenConsolas()
    {
        Assert.True(MainWindow.XRayBadgeBackground.IsFrozen);
        Assert.True(MainWindow.XRayWhiteForeground.IsFrozen);
        Assert.True(MainWindow.XRayBlackForeground.IsFrozen);
        Assert.Equal("Consolas", MainWindow.XRayFontFamily.Source);
    }

    [Fact]
    public void HasValidKingCount_RejectsMissingOrExtraKings()
    {
        static char[,] EmptyBoard()
        {
            var g = new char[8, 8];
            for (int r = 0; r < 8; r++)
                for (int c = 0; c < 8; c++)
                    g[r, c] = '1';
            return g;
        }

        char[,] valid = EmptyBoard();
        valid[7, 4] = 'K';
        valid[0, 4] = 'k';
        Assert.True(MainWindow.HasValidKingCount(valid));

        char[,] missingWhite = EmptyBoard();
        missingWhite[0, 4] = 'k';
        Assert.False(MainWindow.HasValidKingCount(missingWhite));

        char[,] extraBlack = EmptyBoard();
        extraBlack[7, 4] = 'K';
        extraBlack[0, 4] = 'k';
        extraBlack[1, 4] = 'k';
        Assert.False(MainWindow.HasValidKingCount(extraBlack));
    }

    private static string? FindTinyModel()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "models", "pieces_48x48_tiny.onnx");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent!;
        }
        return null;
    }

    private static Bitmap CreateCheckerboardBitmap(int size)
    {
        var bitmap = new Bitmap(size, size);
        using Graphics g = Graphics.FromImage(bitmap);
        int tile = size / 8;
        for (int sr = 0; sr < 8; sr++)
        for (int sc = 0; sc < 8; sc++)
        {
            using var brush = new SolidBrush(((sr + sc) & 1) == 0
                ? System.Drawing.Color.FromArgb(235, 235, 235)
                : System.Drawing.Color.FromArgb(60, 60, 60));
            g.FillRectangle(brush, sc * tile, sr * tile, tile, tile);
        }
        return bitmap;
    }

    private sealed class NullLogger : IAppLogger
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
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
