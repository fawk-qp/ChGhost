using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ChGhost.Core.Chess;
using ChGhost.Core.Configuration;
using ChGhost.Core.Contracts;
using ChGhost.Core.Diagnostics;
using ChGhost.Core.Engine;
using ChGhost.Core.Models;
using ChGhost.Core.Native;
using ChGhost.Core.Tracking;
using ChGhost.Core.Vision;
using Microsoft.ML.OnnxRuntime;
using Color = System.Drawing.Color;
using Point = System.Drawing.Point;

namespace ChGhost
{
    public partial class MainWindow : Window
    {
        private const int PROFILE_COUNT = 3;

        private readonly IAppLogger _logger;
        private readonly SettingsStore _settingsStore;
        private readonly AppSettings _settings;
        private readonly string _enginePath;
        private readonly IChessEngine _engine;
        private readonly CancellationTokenSource _appLifetimeCts = new();
        private readonly Random _rng = new();
        private int _activeProfile = 1;
        private readonly TemplateRecognizer _templateRecognizer = new();
        private OnnxBoardRecognizer? _onnxRecognizer;
        private readonly DeferredDisposer<OnnxBoardRecognizer> _retiredRecognizers;
        private readonly EngineResultCache _engineResultCache = new();
        private readonly SpeculativePonderCache _speculativePonderCache = new();
        private readonly BoardFrameChangeDetector _frameChangeDetector = new();
        private bool _useOnnxActive;
        private readonly IBoardDetector _boardDetector = new ManualBoardDetector();
        private readonly AutoBoardDetector _autoBoardDetector;
        private readonly WindowBoardTracker _windowTracker = new();
        private readonly GameStateTracker _gameStateTracker = new(
            TimeProvider.System,
            GameStateTracker.DefaultRequiredStableFrames,
            GameStateTracker.DefaultMinTransitionDwell);
        private readonly ScanStabilityGuard _stabilityGuard = new();
        private readonly GameHistorySession _gameHistory = new();
        private int _evaluationHistoryGeneration = -1;
        private int? _lastRawPv1WhiteCp;
        private int? _lastEvaluationSwingCp;
        private string _lastAntiDrawLogKey = "";

        private readonly (char fen, string name)[] _manualFixOrder =
        {
            ('P', "Белая пешка"), ('N', "Белый конь"), ('B', "Белый слон"),
            ('R', "Белая ладья"), ('Q', "Белый ферзь"), ('K', "Белый король"),
            ('p', "Чёрная пешка"), ('n', "Чёрный конь"), ('b', "Чёрный слон"),
            ('r', "Чёрная ладья"), ('q', "Чёрный ферзь"), ('k', "Чёрный король")
        };
        private int _fixIndex = 0;

        private Point? _topLeft
        {
            get => _boardDetector.TopLeft;
            set
            {
                if (value.HasValue)
                    _boardDetector.SetTopLeft(value.Value.X, value.Value.Y);
            }
        }

        private Point? _bottomRight
        {
            get => _boardDetector.BottomRight;
            set
            {
                if (value.HasValue)
                    _boardDetector.SetBottomRight(value.Value.X, value.Value.Y);
            }
        }

        private bool _isRunning = false;
        private bool _playAsBlack = false;
        private bool _isHidden = false;
        private bool _showDebugOverlay = false;
        private bool _isBlitzTurboMode = true;
        private string _startupWarning = "";
        private readonly HashSet<int> _registeredHotkeys = new();
        private long _stateVersion;
        private bool _shutdownStarted;
        private bool _readyToClose;
        private bool _exitRequested;
        private Task? _activeScanTask;
        private Task? _activeCalibrationTask;
        private CancellationTokenSource? _scanCts;
        private int _rescanRequested;
        private int _rescanForce;
        private System.Drawing.Rectangle _overlayMonitorBounds = System.Drawing.Rectangle.Empty;
        private IntPtr _overlayHwnd;
        private bool _isAutoDetecting;
        private bool _isCalibrating;
        private bool _occlusionBackoffActive;

        private readonly DispatcherTimer _scanTimer = new();
        private readonly DispatcherTimer _profileSaveDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly ProfileSaveDebounce _profileSaveDebounce = new();
        private string _lastBestMove = "";
        private string _lastMoveRussianText = "";
        private bool _lastMoveIsCastling = false;
        private string _debugInfo = "";
        private bool _lastBoardVisible = true;
        private string _lastIllegalFen = "";
        private (int White, int Black)? _lastInvalidKingCount;
        private string? _activeFen = null;
        private string? _lastStableFullFen = null;
        private string? _lastRenderedStateKey = null;
        private bool _hasLastMoveTelemetry;
        private double _lastTelemetrySearchMs;
        private int _lastTelemetryDepth;
        private string _lastTelemetryPonder = "off";
        private string? _lastStrengthUiKey;
        private string? _lastTelemetryUiKey;

        private char[,]? _currentGrid = null;
        private bool _isScanning = false;
        private Bitmap? _captureBitmap;
        private Bitmap? _directCaptureWindowBitmap;
        private CancellationTokenSource? _humanDelayCts;
        private readonly List<string> _advisorMoves = new();
        private long _searchGenerationId;
        private string _streamingPreviewMove = "";
        private bool _streamingPreviewIsCastling;
        private ChessPosition? _expectedPostOurMovePosition;
        private string? _lastPonderCandidateReplyMove;
        private readonly StreamingPonderFallback _streamingPonderFallback = new();
        private StartedPonderMeta? _lastStartedPonderMeta;
        private bool _needsMoveRecalculation;

        internal sealed record StartedPonderMeta(
            string PositionCommand,
            string RepetitionKey,
            int MultiPv,
            int BudgetMs);

        public MainWindow()
        {
            _logger = new FileAppLogger();
            _retiredRecognizers = new DeferredDisposer<OnnxBoardRecognizer>(
                TimeSpan.FromSeconds(10),
                DisposeOnnxRecognizerSafely,
                _logger);
            _autoBoardDetector = new AutoBoardDetector(_logger, CaptureVirtualScreen);
            _settingsStore = new SettingsStore(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json"), _logger);
            _settings = _settingsStore.Load();
            _useOnnxActive = _settings.UseOnnxRecognizer && TryEnsureOnnxRecognizer(out _);
            _enginePath = ResolveEnginePath(_settings.EngineExecutablePath);
            _engine = new StockfishEngine(_enginePath, _settings, _logger);
            InitializeComponent();
            LoadConfig();
            ResetMoveTelemetry();
            UpdateUI();

            ApplySpeedPreset();
            _scanTimer.Tick += (_, _) => _ = RunScanAndSuggestAsync();
            _profileSaveDebounceTimer.Tick += (_, _) =>
            {
                _profileSaveDebounceTimer.Stop();
                if (_profileSaveDebounce.TryTakePending())
                    SaveConfig();
            };
            Loaded += (_, _) =>
            {
                ApplyOverlayMonitorForBoard();
                RedrawOverlay();
            };
        }

        internal static (string Path, bool UsedFallback, bool ConfiguredInvalid) ResolveOnnxModelPath(string configuredPath, string baseDirectory)
        {
            string configured = string.IsNullOrWhiteSpace(configuredPath)
                ? OnnxBoardRecognizer.DefaultModelRelativePath
                : configuredPath.Trim();

            // NUL-байты/недопустимые символы/чрезмерная длина: откат к выбору модели по умолчанию без падения запуска.
            bool configuredInvalid = OnnxBoardRecognizer.ContainsInvalidPathText(configured);
            if (configuredInvalid)
                configured = OnnxBoardRecognizer.DefaultModelRelativePath;

            string configuredResolved = SafeGetFullPath(configured, baseDirectory);
            string resolved = SafeGetFullPath(OnnxBoardRecognizer.ResolveModelPath(configured, baseDirectory), baseDirectory);
            bool usedFallback = configuredInvalid
                || !string.Equals(resolved, configuredResolved, StringComparison.OrdinalIgnoreCase);
            return (resolved, usedFallback, configuredInvalid);
        }

        private static string SafeGetFullPath(string pathOrRelative, string baseDirectory)
        {
            try
            {
                if (OnnxBoardRecognizer.ContainsInvalidPathText(pathOrRelative))
                    return pathOrRelative;

                string combined = System.IO.Path.IsPathRooted(pathOrRelative)
                    ? pathOrRelative
                    : System.IO.Path.Combine(baseDirectory, pathOrRelative);
                return System.IO.Path.GetFullPath(combined);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                or System.Security.SecurityException or IOException)
            {
                return pathOrRelative;
            }
        }

        private bool TryEnsureOnnxRecognizer(out string? errorReason)
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            var (modelPath, usedFallback, configuredInvalid) = ResolveOnnxModelPath(_settings.OnnxModelPath, baseDirectory);
            if (configuredInvalid)
                _logger.Warn($"Invalid OnnxModelPath '{_settings.OnnxModelPath}'; falling back to '{modelPath}'.");
            else if (usedFallback)
                _logger.Info($"ONNX model resolved to {modelPath} (configured: '{_settings.OnnxModelPath}').");

            try
            {
                if (_onnxRecognizer != null)
                {
                    if (!File.Exists(modelPath)
                        || string.Equals(_onnxRecognizer.ModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
                    {
                        errorReason = null;
                        return true;
                    }

                    _logger.Info($"ONNX model changed: {_onnxRecognizer.ModelPath} -> {modelPath}. Reloading recognizer.");
                    // Потокобезопасный lifetime: старый recognizer уходит в отставку и освобождается
                    // строго ПОСЛЕ завершения активных задач скана/калибровки, удерживающих его snapshot.
                    RetireOnnxRecognizer(_onnxRecognizer);
                    _onnxRecognizer = null;
                }

                _onnxRecognizer = new OnnxBoardRecognizer(modelPath, _logger);
                errorReason = null;
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or OnnxRuntimeException or DllNotFoundException or BadImageFormatException or TypeInitializationException)
            {
                _logger.Warn($"ONNX recognizer could not be initialized: {ex.Message}. Falling back to TemplateRecognizer.");
                errorReason = ex.Message;
                return false;
            }
        }

        private static void DisposeOnnxRecognizerSafely(OnnxBoardRecognizer recognizer)
        {
            try
            {
                recognizer.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"Unable to dispose retired ONNX recognizer: {ex}");
            }
        }

        private void RetireOnnxRecognizer(OnnxBoardRecognizer retired)
        {
            _retiredRecognizers.Retire(retired);
            // Асинхронное освобождение после завершения in-flight задач скана/калибровки.
            // Никаких .Wait()/.Result на UI-потоке: fire-and-forget await с внутренним таймаутом.
            _ = DrainRetiredRecognizersAsync();
        }

        private async Task DrainRetiredRecognizersAsync()
        {
            try
            {
                await _retiredRecognizers.DisposeRetiredWhenIdleAsync(
                    () => Task.WhenAll(
                        _activeScanTask ?? Task.CompletedTask,
                        _activeCalibrationTask ?? Task.CompletedTask));
            }
            catch (Exception ex)
            {
                _logger.Warn($"Retired ONNX recognizer disposal deferred: {ex.Message}");
            }
        }

        private bool IsUsingOnnxRecognizer => _useOnnxActive && _onnxRecognizer != null;

        private IBoardRecognizer ActiveRecognizer =>
            IsUsingOnnxRecognizer ? _onnxRecognizer! : _templateRecognizer;

        private ICalibratableRecognizer? CalibratableRecognizer =>
            IsUsingOnnxRecognizer ? null : _templateRecognizer;

        private void InvalidateOnnxCache()
        {
            _frameChangeDetector.Reset();
            _onnxRecognizer?.InvalidateCache();
        }

        private string GetActiveDbFileName() => $"board_auto_v13_p{_activeProfile}.json";

        internal static (string Path, bool UsedFallback) ResolveEnginePathSafe(string configured, string baseDirectory)
        {
            const string defaultEngineRelativePath = "stockfish.exe";
            try
            {
                if (string.IsNullOrWhiteSpace(configured) || configured.Contains('\0')
                    || configured.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
                {
                    return (System.IO.Path.Combine(baseDirectory, defaultEngineRelativePath), UsedFallback: true);
                }

                string combined = System.IO.Path.IsPathRooted(configured)
                    ? configured
                    : System.IO.Path.Combine(baseDirectory, configured);
                return (System.IO.Path.GetFullPath(combined), UsedFallback: false);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                or System.Security.SecurityException or IOException)
            {
                // Битый путь к движку: откат к stockfish.exe рядом с приложением без падения запуска.
                return (System.IO.Path.Combine(baseDirectory, defaultEngineRelativePath), UsedFallback: true);
            }
        }

        private string ResolveEnginePath(string configured)
        {
            var (resolvedPath, usedFallback) = ResolveEnginePathSafe(configured, AppDomain.CurrentDomain.BaseDirectory);
            if (usedFallback && !string.IsNullOrWhiteSpace(configured))
                _logger.Warn($"Invalid EngineExecutablePath '{configured}'; falling back to '{resolvedPath}'.");
            return resolvedPath;
        }

        /// <summary>Интервал сканирования во время [OCCLUSION]: сниженная частота вместо обычных 120/450 мс.</summary>
        private const int OcclusionBackoffIntervalMs = 400;

        /// <summary>
        /// Интервал сканирования при перекрытии: не меньше обычного пресета, чтобы
        /// backoff никогда не ускорял скан (Rapid 450 мс) и не игнорировал пользовательские значения.
        /// </summary>
        internal static int ComputeOcclusionScanIntervalMs(bool isBlitzTurboMode, int blitzMs, int rapidMs) =>
            Math.Max(isBlitzTurboMode ? blitzMs : rapidMs, OcclusionBackoffIntervalMs);

        /// <summary>
        /// Реплей pacing-delay (Alt+T) при попадании в кэш Stockfish. После [OCCLUSION]-recovery
        /// подсказка уже была показана до Alt+Tab и восстанавливается мгновенно (0 мс);
        /// обычный не-recovery cache-hit сохраняет контракт pre-hint delay.
        /// Alt+R (forceCalculate) — всегда мгновенно.
        /// </summary>
        internal static bool ShouldSkipStaticConfirmedFrame(
            BoardFrameCheckOutcome frameOutcome,
            string? lastStableFullFen,
            bool needsMoveRecalculation) =>
            frameOutcome == BoardFrameCheckOutcome.SkipStaticConfirmed
            && !string.IsNullOrEmpty(lastStableFullFen)
            && !needsMoveRecalculation;

        internal enum UnchangedFrameAction { KeepDisplay, Recalculate, RestoreWaitingStatus }

        internal static UnchangedFrameAction ResolveUnchangedFrame(
            bool recoveryJustCompleted,
            bool needsMoveRecalculation,
            bool isWaitingForOpponent,
            string? lastBestMove)
        {
            if (!recoveryJustCompleted && !needsMoveRecalculation)
                return UnchangedFrameAction.KeepDisplay;
            if (isWaitingForOpponent)
                return UnchangedFrameAction.RestoreWaitingStatus;
            return string.IsNullOrEmpty(lastBestMove)
                ? UnchangedFrameAction.Recalculate
                : UnchangedFrameAction.KeepDisplay;
        }

        internal static bool IsInvalidKingFrame(TrackingUpdate tracking, bool rawKingsValid) =>
            tracking.IsDebounced ? !rawKingsValid : !tracking.IsValid;

        internal static void InvalidateDisplayedPosition(
            BoardFrameChangeDetector detector, ref bool needsMoveRecalculation, Action clearDisplayedHint)
        {
            detector.ResetConfirmed();
            needsMoveRecalculation = true;
            clearDisplayedHint();
        }

        internal static void AcceptDisplayedPosition(string fullFen, ref string? lastStableFullFen, Action discardHint)
        {
            if (lastStableFullFen != null && !string.Equals(lastStableFullFen, fullFen, StringComparison.Ordinal))
                discardHint();
            lastStableFullFen = fullFen;
        }

        internal static void HandleSearchFailure(BoardFrameChangeDetector detector, bool enginePresent, ref bool needsMoveRecalculation)
        {
            if (!enginePresent)
                needsMoveRecalculation = false;
            else if (needsMoveRecalculation)
                detector.ResetConfirmed();
        }

        internal static bool ShouldReplayCachedPacingDelay(
            bool recoveryJustCompleted,
            bool forceCalculate,
            bool humanPacingEnabled,
            int appliedDelayMs) =>
            !recoveryJustCompleted && !forceCalculate && humanPacingEnabled && appliedDelayMs > 0;

        private TimeSpan GetOcclusionBackoffInterval() =>
            TimeSpan.FromMilliseconds(ComputeOcclusionScanIntervalMs(
                _isBlitzTurboMode,
                _settings.ScanIntervalBlitzMs,
                _settings.ScanIntervalRapidMs));

        private void ApplySpeedPreset()
        {
            _occlusionBackoffActive = false;
            _scanTimer.Interval = _isBlitzTurboMode
                ? TimeSpan.FromMilliseconds(_settings.ScanIntervalBlitzMs)
                : TimeSpan.FromMilliseconds(_settings.ScanIntervalRapidMs);
            _gameStateTracker.SetRequiredStableFrames(
                GameStateTracker.GetRequiredStableFrames(_isBlitzTurboMode));
            _gameStateTracker.SetMinTransitionDwell(
                GameStateTracker.GetMinTransitionDwell(_isBlitzTurboMode));
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            _overlayHwnd = hwnd;

            int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GwlExStyle);
            if (!Win32Interop.TrySetWindowLong(
                    hwnd,
                    Win32Interop.GwlExStyle,
                    exStyle | Win32Interop.WsExLayered | Win32Interop.WsExTransparent,
                    out int styleError))
                _logger.Warn($"SetWindowLong failed with Win32 error {styleError}.");
            Win32Interop.ApplyNoActivateToolStyle(hwnd);

            if (_settings.ExcludeFromCapture)
            {
                if (!Win32Interop.TrySetExcludeFromCapture(hwnd, true))
                    _logger.Warn("SetWindowDisplayAffinity exclude-from-capture failed.");
            }
            else
            {
                _logger.Warn("ExcludeFromCapture disabled in settings; overlay may appear in screenshots.");
                Win32Interop.TrySetExcludeFromCapture(hwnd, false);
            }

            RegisterHotKeys(hwnd);

            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            ApplyOverlayMonitorForBoard();
            UpdateUI();
        }

        internal static (int Id, uint Key, string Name)[] GetHotkeyDefinitions() =>
        [
            (1, 0x31, "Alt+1"), (2, 0x32, "Alt+2"), (3, 0x33, "Alt+3"),
            (4, 0x34, "Alt+4"), (5, 0x35, "Alt+5"), (6, 0x53, "Alt+S"),
            (7, 0x43, "Alt+C"), (8, 0x48, "Alt+H"), (9, 0x51, "Alt+Q"),
            (10, 0x52, "Alt+R"), (11, 0x44, "Alt+D"), (12, 0x46, "Alt+F"),
            (13, 0x56, "Alt+V"), (14, 0x42, "Alt+B"), (15, 0x45, "Alt+E"),
            (16, 0x50, "Alt+P"), (17, 0x54, "Alt+T"), (18, 0x4D, "Alt+M")
        ];

        internal delegate bool TryRegisterHotKey(uint key, out int errorCode);

        internal readonly record struct HotkeyRegistrationResult(
            bool Success,
            bool UsedFallback,
            string Name,
            int PrimaryErrorCode,
            int FallbackErrorCode);

        internal static HotkeyRegistrationResult RegisterHotKeyWithFallback(
            (int Id, uint Key, string Name) hotkey,
            (uint Key, string Name) fallback,
            TryRegisterHotKey tryRegister)
        {
            if (tryRegister(hotkey.Key, out int primaryErrorCode))
                return new HotkeyRegistrationResult(true, false, hotkey.Name, 0, 0);

            if (tryRegister(fallback.Key, out int fallbackErrorCode))
                return new HotkeyRegistrationResult(true, true, fallback.Name, primaryErrorCode, 0);

            return new HotkeyRegistrationResult(false, false, hotkey.Name, primaryErrorCode, fallbackErrorCode);
        }

        internal static string BuildHotkeyRegistrationWarning(IReadOnlyList<string> failedHotkeys)
        {
            if (failedHotkeys.Count == 0)
                return string.Empty;

            bool exitFailed = failedHotkeys.Any(k => string.Equals(k, "Alt+Q", StringComparison.OrdinalIgnoreCase));
            string list = string.Join(", ", failedHotkeys);
            return exitFailed
                ? $"Не зарегистрированы горячие клавиши: {list}. Для выхода используйте Alt+F4."
                : $"Не зарегистрированы горячие клавиши: {list}.";
        }

        private void RegisterHotKeys(IntPtr hwnd)
        {
            var failed = new List<string>();
            foreach (var hotkey in GetHotkeyDefinitions())
            {
                if (hotkey.Id == 13)
                {
                    var registration = RegisterHotKeyWithFallback(
                        hotkey,
                        (0x58, "Alt+X"),
                        (uint key, out int errorCode) => Win32Interop.TryRegisterHotKey(
                            hwnd,
                            hotkey.Id,
                            Win32Interop.ModAlt | Win32Interop.MOD_NOREPEAT,
                            key,
                            out errorCode));

                    if (registration.Success)
                    {
                        _registeredHotkeys.Add(hotkey.Id);
                        if (registration.UsedFallback)
                            _logger.Info($"RegisterHotKey failed for {hotkey.Name}; Win32 error {registration.PrimaryErrorCode}. Using fallback {registration.Name}.");
                        continue;
                    }

                    failed.Add($"{hotkey.Name}/Alt+X");
                    _logger.Warn($"RegisterHotKey failed for {hotkey.Name} and Alt+X; Win32 errors {registration.PrimaryErrorCode} and {registration.FallbackErrorCode}.");
                    continue;
                }

                if (Win32Interop.TryRegisterHotKey(
                        hwnd,
                        hotkey.Id,
                        Win32Interop.ModAlt | Win32Interop.MOD_NOREPEAT,
                        hotkey.Key,
                        out int errorCode))
                {
                    _registeredHotkeys.Add(hotkey.Id);
                    continue;
                }

                failed.Add(hotkey.Name);
                if (hotkey.Id == 9)
                    _logger.Error($"RegisterHotKey failed for Alt+Q; Win32 error {errorCode}. Fallback: Alt+F4.");
                else
                    _logger.Warn($"RegisterHotKey failed for {hotkey.Name}; Win32 error {errorCode}.");
            }

            string warning = BuildHotkeyRegistrationWarning(failed);
            if (!string.IsNullOrEmpty(warning))
                _startupWarning = warning;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Win32Interop.WmDpiChanged)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    ApplyOverlayMonitorForBoard();
                    RedrawOverlay();
                });
                return IntPtr.Zero;
            }

            if (msg == Win32Interop.WmHotkey)
            {
                int id = wParam.ToInt32();
                Point cursor;
                try
                {
                    cursor = Win32Interop.GetCursorPosition();
                }
                catch (Exception ex)
                {
                    _logger.Error("Unable to read cursor position for hotkey.", ex);
                    UpdateUI("Не удалось получить позицию курсора.");
                    handled = true;
                    return IntPtr.Zero;
                }

                switch (id)
                {
                    case 1:
                        _topLeft = cursor;
                        SaveConfig();
                        ApplyOverlayMonitorBounds(new System.Drawing.Rectangle(cursor.X, cursor.Y, 1, 1));
                        if (_boardDetector.Detect() is { IsValid: true } bounds1)
                            TryAttachTargetWindowToBoard(bounds1);
                        else
                            _windowTracker.Reset();
                        _stabilityGuard.Reset();
                        DrawCalibrationGrid();
                        InvalidateOnnxCache();
                        _logger.Info($"[П{_activeProfile}] Угол A8 задан ({_topLeft!.Value.X}, {_topLeft.Value.Y})");
                        UpdateUI("Верхний угол задан. Наведите на нижний угол и нажмите Alt+2.");
                        InvalidateScanState(requestRescan: _isRunning);
                        break;

                    case 2:
                        _bottomRight = cursor;
                        SaveConfig();
                        BoardRect? bounds = _boardDetector.Detect();
                        if (bounds.HasValue)
                        {
                            ApplyOverlayMonitorBounds(new System.Drawing.Rectangle(bounds.Value.Left, bounds.Value.Top, bounds.Value.Width, bounds.Value.Height));
                            if (bounds.Value.IsValid)
                                TryAttachTargetWindowToBoard(bounds.Value);
                            else
                                _windowTracker.Reset();
                        }
                        else
                        {
                            _windowTracker.Reset();
                        }
                        _stabilityGuard.Reset();
                        DrawCalibrationGrid();
                        InvalidateOnnxCache();
                        _logger.Info($"[П{_activeProfile}] Углы доски заданы.");
                        UpdateUI("Углы доски заданы. Нажмите Alt+3 для анализа.");
                        InvalidateScanState(requestRescan: _isRunning);
                        break;

                    case 3:
                        TrackCalibrationTask(SmartAlt3ActionAsync());
                        break;

                    case 4:
                        if (CalibratableRecognizer == null)
                        {
                            UpdateUI("Калибровка фигур не требуется. Автопоиск доски: Alt+F.");
                        }
                        else
                        {
                            _fixIndex = (_fixIndex + 1) % _manualFixOrder.Length;
                            UpdateUI($"Правка эталона ({_fixIndex + 1}/12): {_manualFixOrder[_fixIndex].name}. Наведите и нажмите Alt+F.");
                        }
                        break;

                    case 5:
                        ResetAllCalibration();
                        break;

                    case 6:
                        ToggleEngine();
                        break;

                    case 7:
                        _playAsBlack = !_playAsBlack;
                        InvalidateOnnxCache();
                        ResetBoardTracking();
                        RedrawOverlay();
                        UpdateUI();
                        InvalidateScanState(requestRescan: _isRunning, forceCalculate: true);
                        break;

                    case 8:
                        _settings.StealthHumanize = !_settings.StealthHumanize;
                        try
                        {
                            _settingsStore.Save(_settings);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                        {
                            _logger.Error("Unable to save settings after changing advisor mode.", ex);
                            _startupWarning = "Не удалось сохранить настройки.";
                        }
                        _logger.Info($"StealthHumanize={_settings.StealthHumanize}");
                        if (!_settings.StealthHumanize)
                        {
                            _advisorMoves.Clear();
                            RedrawOverlayIfNeeded(_lastStableFullFen);
                        }
                        UpdateUI($"Режим подсказок: {(_settings.StealthHumanize ? "вкл." : "выкл.")}");
                        InvalidateScanState(requestRescan: _isRunning, forceCalculate: true);
                        break;

                    case 9:
                        if (!_exitRequested)
                        {
                            _exitRequested = true;
                            _logger.Info("Exit requested via Alt+Q.");
                            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(CloseFromHotkey));
                        }
                        break;

                    case 17:
                        _settings.HumanPacingEnabled = !_settings.HumanPacingEnabled;
                        try
                        {
                            _settingsStore.Save(_settings);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                        {
                            _logger.Error("Unable to save settings after changing human pacing.", ex);
                            _startupWarning = "Не удалось сохранить настройки.";
                        }
                        _logger.Info($"HumanPacingEnabled={_settings.HumanPacingEnabled}");
                        UpdateUI($"Задержка перед подсказкой: {(_settings.HumanPacingEnabled ? "вкл." : "выкл.")}");
                        InvalidateScanState(requestRescan: _isRunning, forceCalculate: true);
                        break;

                    case 10:
                        PrepareExplicitFullRescan(
                            () => InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning),
                            InvalidateOnnxCache,
                            ResetBoardTracking,
                            () => RedrawOverlay());
                        _ = RunScanAndSuggestAsync(forceCalculate: true);
                        break;

                    case 11:
                        _showDebugOverlay = !_showDebugOverlay;
                        RedrawOverlay();
                        UpdateUI();
                        break;

                    case 12:
                        if (CalibratableRecognizer == null || !HasValidBoardBounds())
                            TrackCalibrationTask(TryAutoDetectBoardAsync());
                        else
                            ManualFixPieceAtCursor(cursor);
                        break;

                    case 13:
                        _isHidden = !_isHidden;
                        OverlayCanvas.Visibility = _isHidden ? Visibility.Hidden : Visibility.Visible;
                        break;

                    case 14:
                        _isBlitzTurboMode = !_isBlitzTurboMode;
                        ApplySpeedPreset();
                        RefreshTelemetryStrengthOnly();
                        UpdateUI();
                        break;

                    case 15:
                        _settings.FullStrength = !_settings.FullStrength;
                        try
                        {
                            _settingsStore.Save(_settings);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _logger.Error("Unable to save settings after changing engine strength.", ex);
                            _startupWarning = "Не удалось сохранить настройки движка.";
                        }
                        _ = RestartEngineAsync();
                        RefreshTelemetryStrengthOnly();
                        UpdateUI();
                        if (_isRunning) _ = RunScanAndSuggestAsync(forceCalculate: true);
                        break;

                    case 16:
                        SwitchProfile();
                        break;

                    case 18:
                        ToggleRecognizerMode();
                        break;
                }
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void SwitchProfile()
        {
            // Флашим отложенное сохранение ДО смены _activeProfile: иначе
            // отложенный тик дебаунса записал бы данные старого профиля
            // в файл нового (board_auto_v13_p{N+1}.json).
            FlushPendingProfileSave();
            InvalidateScanState(requestRescan: _isRunning, forceCalculate: true);
            _activeProfile = (_activeProfile % PROFILE_COUNT) + 1;
            _boardDetector.Reset();
            _windowTracker.Reset();
            _templateRecognizer.ResetCalibration();
            InvalidateOnnxCache();
            ResetBoardTracking();
            ClearGraphics();
            LoadConfig();
            ApplyOverlayMonitorForBoard();

            if (HasValidBoardBounds() && HasValidSignatures())
            {
                UpdateUI($"Профиль {_activeProfile}: синхронизирую доску…");
                if (_isRunning)
                    _ = RunScanAndSuggestAsync(forceCalculate: true);
            }
            else if (HasValidBoardBounds())
            {
                _isRunning = false;
                _scanTimer.Stop();
                UpdateUI($"Профиль {_activeProfile}: углы заданы. Нажмите Alt+3 для анализа.");
            }
            else
            {
                _isRunning = false;
                _scanTimer.Stop();
                UpdateUI($"Профиль {_activeProfile}: задайте углы (Alt+1, Alt+2) или нажмите Alt+F.");
            }
        }

        private bool HasValidBoardBounds()
        {
            BoardRect? bounds = _boardDetector.Detect();
            return _topLeft.HasValue
                && _bottomRight.HasValue
                && bounds.HasValue
                && bounds.Value.IsValid;
        }

        private bool HasValidSignatures() =>
            CalibratableRecognizer?.IsReady ?? ActiveRecognizer.IsReady;

        private void TrackCalibrationTask(Task task)
        {
            if (task.IsCompleted)
                return;

            _activeCalibrationTask = task;
            task.ContinueWith(
                completed =>
                {
                    if (ReferenceEquals(_activeCalibrationTask, completed))
                        Interlocked.CompareExchange(ref _activeCalibrationTask, null, completed);
                },
                TaskScheduler.Default);
        }

        private Task<bool> TryAutoDetectBoardAsync(bool triggerScanAfter = true)
        {
            if (_isCalibrating)
                return Task.FromResult(false);
            return TryAutoDetectBoardCoreAsync(triggerScanAfter);
        }

        private async Task<bool> TryAutoDetectBoardCoreAsync(bool triggerScanAfter)
        {
            if (_isAutoDetecting || _shutdownStarted)
                return false;
            _isAutoDetecting = true;
            try
            {
                long versionSnap = Interlocked.Read(ref _stateVersion);
                int profileSnap = _activeProfile;
                BoardDetectionDiagnostics diag = await Task.Run(() => _autoBoardDetector.DetectWithDiagnostics());
                if (versionSnap != Interlocked.Read(ref _stateVersion)
                    || profileSnap != _activeProfile
                    || _shutdownStarted)
                {
                    _logger.Info("Auto board detection result discarded: application state changed during scan.");
                    return false;
                }
                if (diag.Rect is not { } rect)
                {
                    _logger.Warn("Auto board detection did not find a chessboard.");
                    UpdateUI("Доска не найдена. Задайте углы вручную: Alt+1 и Alt+2.");
                    return false;
                }

                IBoardRecognizer recognizerSnap = ActiveRecognizer;
                bool? detectedSide = null;
                if (recognizerSnap is OnnxBoardRecognizer onnxRec)
                {
                    bool playAsBlackSnap = _playAsBlack;
                    try
                    {
                        detectedSide = await Task.Run(() =>
                        {
                            onnxRec.InvalidateCache();
                            using Bitmap boardBmp = CaptureBoardSnapshot(rect);
                            BoardRecognitionResult recognition = onnxRec.Recognize(boardBmp, playAsBlackSnap);
                            if (recognition.MeanConfidence < ScanStabilityGuard.DefaultMinConfidenceThreshold)
                                return (bool?)null;
                            return OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(recognition.RawGrid, playAsBlackSnap);
                        });
                    }
                    catch (ObjectDisposedException) when (_shutdownStarted)
                    {
                        return false;
                    }
                    catch (Exception ex)
                    {
                        _logger.Error("ONNX side auto-detection after board autodetect failed.", ex);
                    }

                    if (versionSnap != Interlocked.Read(ref _stateVersion)
                        || profileSnap != _activeProfile
                        || _shutdownStarted)
                    {
                        _logger.Info("Auto board detection side check discarded: application state changed during scan.");
                        return false;
                    }
                }

                _topLeft = new Point(rect.Left, rect.Top);
                _bottomRight = new Point(rect.Right, rect.Bottom);
                if (detectedSide.HasValue)
                    _playAsBlack = detectedSide.Value;
                ApplyOverlayMonitorBounds(new System.Drawing.Rectangle(rect.Left, rect.Top, rect.Width, rect.Height));
                TryAttachTargetWindowToBoard(rect);
                SaveConfig();

                InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning);
                InvalidateOnnxCache();
                ResetBoardTracking();
                DrawCalibrationGrid();
                _logger.Info($"[AUTODETECT] Board found: {rect.Left},{rect.Top} -> {rect.Right},{rect.Bottom} ({rect.Width}x{rect.Height}) | corners={diag.MatchedCorners}/49 | parity={diag.ParitySquares}/64 | ms={diag.ElapsedMs:F1}");
                UpdateUI($"Доска найдена ({rect.Width}x{rect.Height}).");
                if (triggerScanAfter)
                    _ = RunScanAndSuggestAsync(forceCalculate: true);
                return true;
            }
            catch (ObjectDisposedException) when (_shutdownStarted)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.Error("Auto board detection failed.", ex);
                if (!_shutdownStarted)
                    UpdateUI($"Автопоиск не удался: {ex.Message}");
                return false;
            }
            finally
            {
                _isAutoDetecting = false;
            }
        }

        private async Task SmartAlt3ActionAsync()
        {
            if (_shutdownStarted || _isCalibrating || _isAutoDetecting)
                return;

            _isCalibrating = true;
            try
            {
                if (HasValidBoardBounds())
                    SyncTargetWindowBounds(out _);

                bool targetOccluded = _boardDetector.Detect() is { IsValid: true } boundBeforeAlt3
                    && !_settings.CaptureTargetWindowDirect
                    && _windowTracker.IsCurrentTargetOccluded(_overlayHwnd, boundBeforeAlt3);
                bool boardOccluded = targetOccluded || (ActiveRecognizer is OnnxBoardRecognizer onnx && !onnx.LastBoardVisible);
                if (!HasValidBoardBounds() || boardOccluded)
                {
                    long autoVersionSnap = Interlocked.Read(ref _stateVersion);
                    int autoProfileSnap = _activeProfile;
                    if (await TryAutoDetectBoardCoreAsync(triggerScanAfter: true))
                        return;

                    if (autoVersionSnap != Interlocked.Read(ref _stateVersion)
                        || autoProfileSnap != _activeProfile
                        || _shutdownStarted)
                        return;

                    if (!HasValidBoardBounds())
                    {
                        UpdateUI("Сначала задайте углы доски: Alt+1 и Alt+2.");
                        return;
                    }
                }

                if (CalibratableRecognizer == null)
                {
                    InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning);
                    long versionSnap = Interlocked.Read(ref _stateVersion);
                    int profileSnap = _activeProfile;
                    BoardRect? boundsSnap = _boardDetector.Detect();

                    if (ActiveRecognizer is OnnxBoardRecognizer onnxRecognizer && boundsSnap is { IsValid: true } rect)
                    {
                        UpdateUI("Пересчитываю позицию…");
                        bool playAsBlackSnap = _playAsBlack;
                        bool? detected = null;
                        try
                        {
                            detected = await Task.Run(() =>
                            {
                                onnxRecognizer.InvalidateCache();
                                using Bitmap boardBmp = CaptureBoardSnapshot(rect);
                                BoardRecognitionResult recognition = onnxRecognizer.Recognize(boardBmp, playAsBlackSnap);
                                if (recognition.MeanConfidence < ScanStabilityGuard.DefaultMinConfidenceThreshold)
                                    return (bool?)null;
                                return OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(recognition.RawGrid, playAsBlackSnap);
                            });
                        }
                        catch (ObjectDisposedException) when (_shutdownStarted)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            _logger.Error("ONNX side auto-detection failed.", ex);
                        }

                        if (versionSnap != Interlocked.Read(ref _stateVersion)
                            || profileSnap != _activeProfile
                            || _shutdownStarted)
                        {
                            _logger.Info("Alt+3 ONNX side detection discarded: application state changed.");
                            return;
                        }

                        if (detected.HasValue && detected.Value != _playAsBlack)
                        {
                            _playAsBlack = detected.Value;
                            _logger.Info($"[AI] Авто-цвет: {(_playAsBlack ? "ЧЁРНЫЕ" : "БЕЛЫЕ")}");
                        }
                    }

                    if (versionSnap != Interlocked.Read(ref _stateVersion)
                        || profileSnap != _activeProfile
                        || _shutdownStarted)
                        return;

                    InvalidateOnnxCache();
                    ResetBoardTracking();
                    ClearGraphics();
                    if (!_isRunning)
                    {
                        _isRunning = true;
                        _scanTimer.Start();
                    }
                    UpdateUI("Пересчитываю позицию…");
                    _ = RunScanAndSuggestAsync(forceCalculate: true);
                    return;
                }

                if (!HasValidSignatures())
                    LoadConfig();

                BoardRect? templateBounds = _boardDetector.Detect();
                if (templateBounds is not { IsValid: true } validBounds)
                {
                    UpdateUI("Сначала задайте углы доски: Alt+1 и Alt+2.");
                    return;
                }

                InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning);
                long templateVersionSnap = Interlocked.Read(ref _stateVersion);
                int templateProfileSnap = _activeProfile;
                bool templatePlayAsBlackSnap = _playAsBlack;
                ICalibratableRecognizer calibratable = CalibratableRecognizer
                    ?? throw new InvalidOperationException("Template calibratable recognizer is unavailable.");

                CalibrationOutcome calibration;
                try
                {
                    calibration = await Task.Run(() =>
                    {
                        using Bitmap boardBmp = CaptureBoardSnapshot(validBounds);
                        return calibratable.ComputeStartingPositionCalibration(boardBmp, templatePlayAsBlackSnap);
                    });
                }
                catch (ObjectDisposedException) when (_shutdownStarted)
                {
                    return;
                }

                if (templateVersionSnap != Interlocked.Read(ref _stateVersion)
                    || templateProfileSnap != _activeProfile
                    || _shutdownStarted)
                {
                    _logger.Info("Alt+3 template calibration discarded: application state changed.");
                    return;
                }

                if (calibration.IsStartingPosition)
                {
                    calibratable.ApplyCalibration(calibration);
                    _playAsBlack = calibration.PlayAsBlack;
                    SaveConfig();
                    InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning);
                    ResetBoardTracking();
                    ClearGraphics();

                    if (!_isRunning)
                    {
                        _isRunning = true;
                        _scanTimer.Start();
                    }

                    string sideDetected = _playAsBlack ? "ЧЁРНЫЕ" : "БЕЛЫЕ";
                    _logger.Info($"[П{_activeProfile}] Старт v13 снят ({sideDetected}, Б={calibration.WhiteLuma:F0}/Ч={calibration.BlackLuma:F0})");
                    UpdateUI("Начальная позиция распознана. Анализирую…");
                    _ = StartNewGameAndScanAsync();
                    return;
                }

                if (!HasValidSignatures())
                {
                    _logger.Info($"[П{_activeProfile}] Нет эталонов v13 (края={calibration.BackRanksOccupied}, центр={calibration.CenterOccupied}).");
                    UpdateUI("Нет эталонов. Откройте начальную позицию и нажмите Alt+3.");
                    return;
                }

                InvalidateScanState(requestRescan: _isScanning, forceCalculate: _isScanning);
                ResetBoardTracking();
                ClearGraphics();

                if (!_isRunning)
                {
                    _isRunning = true;
                    _scanTimer.Start();
                }

                UpdateUI("Пересчитываю позицию…");
                _ = RunScanAndSuggestAsync(forceCalculate: true);
            }
            catch (ObjectDisposedException) when (_shutdownStarted)
            {
            }
            catch (Exception ex)
            {
                _logger.Error("Alt+3 action failed.", ex);
                if (!_shutdownStarted)
                    UpdateUI($"Ошибка анализа: {ex.Message}");
            }
            finally
            {
                _isCalibrating = false;
            }
        }

        private void ManualFixPieceAtCursor(Point cursor)
        {
            if (_shutdownStarted || _isCalibrating || _isAutoDetecting)
            {
                UpdateUI("Дождитесь завершения калибровки.");
                return;
            }

            ICalibratableRecognizer? calibratable = CalibratableRecognizer;
            if (calibratable == null)
            {
                UpdateUI("Калибровка фигур не требуется в ONNX-режиме.");
                return;
            }

            if (!HasValidBoardBounds())
            {
                UpdateUI("Сначала задайте углы доски: Alt+1 и Alt+2.");
                return;
            }

            BoardRect bounds = _boardDetector.Detect()!.Value;
            double cellW = bounds.Width / 8.0;
            double cellH = bounds.Height / 8.0;

            int col = (int)((cursor.X - bounds.Left) / cellW);
            int row = (int)((cursor.Y - bounds.Top) / cellH);

            if (col < 0 || col > 7 || row < 0 || row > 7)
            {
                UpdateUI("Курсор вне доски. Наведите на фигуру и нажмите Alt+F.");
                return;
            }

            InvalidateScanState(requestRescan: _isRunning, forceCalculate: true);
            char targetFen = _manualFixOrder[_fixIndex].fen;
            string savedName = _manualFixOrder[_fixIndex].name;

            try
            {
                using Bitmap boardBmp = CaptureBoardSnapshot();
                calibratable.CalibratePiece(boardBmp, new Square(row, col), ToPieceClass(targetFen));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
            {
                _logger.Error("Manual piece calibration capture failed.", ex);
                UpdateUI("Не удалось захватить клетку для калибровки.");
                return;
            }
            SaveConfig();

            _fixIndex = (_fixIndex + 1) % _manualFixOrder.Length;

            if (!HasValidSignatures())
            {
                UpdateUI($"Сохранено: {savedName} ({calibratable.CalibrationClassCount}/12). Далее: {_manualFixOrder[_fixIndex].name} (Alt+F).");
            }
            else
            {
                ResetBoardTracking();
                UpdateUI($"Обновлено: {savedName}. Далее: {_manualFixOrder[_fixIndex].name}.");
                if (_isRunning)
                    _ = RunScanAndSuggestAsync(forceCalculate: true);
            }
        }

        private static PieceClass ToPieceClass(char piece) => piece switch
        {
            'P' => PieceClass.WhitePawn,
            'N' => PieceClass.WhiteKnight,
            'B' => PieceClass.WhiteBishop,
            'R' => PieceClass.WhiteRook,
            'Q' => PieceClass.WhiteQueen,
            'K' => PieceClass.WhiteKing,
            'p' => PieceClass.BlackPawn,
            'n' => PieceClass.BlackKnight,
            'b' => PieceClass.BlackBishop,
            'r' => PieceClass.BlackRook,
            'q' => PieceClass.BlackQueen,
            'k' => PieceClass.BlackKing,
            _ => PieceClass.Empty
        };

        private void ClearDisplayedHintState()
        {
            Interlocked.Increment(ref _searchGenerationId);
            _streamingPreviewMove = "";
            _streamingPreviewIsCastling = false;
            ClearHintFields(
                _advisorMoves,
                ref _lastBestMove,
                ref _lastMoveRussianText,
                ref _lastMoveIsCastling,
                ref _activeFen);
        }

        private void ClearDisplayedHintAndOverlay()
        {
            ClearDisplayedHintState();
            ClearGraphics();
        }

        private void DiscardPreviousPositionHint()
        {
            if (string.IsNullOrEmpty(_lastBestMove) && string.IsNullOrEmpty(_streamingPreviewMove))
                return;
            ClearDisplayedHintAndOverlay();
            UpdateUI("Позиция изменилась.");
        }

        internal static void ClearHintFields(
            List<string> advisorMoves,
            ref string lastBestMove,
            ref string lastMoveRussianText,
            ref bool lastMoveIsCastling,
            ref string? activeFen)
        {
            ArgumentNullException.ThrowIfNull(advisorMoves);
            advisorMoves.Clear();
            lastBestMove = "";
            lastMoveRussianText = "";
            lastMoveIsCastling = false;
            activeFen = null;
        }

        internal static void PrepareExplicitFullRescan(
            Action invalidateScanState,
            Action invalidateOnnxCache,
            Action resetBoardTracking,
            Action resetOverlay)
        {
            ArgumentNullException.ThrowIfNull(invalidateScanState);
            ArgumentNullException.ThrowIfNull(invalidateOnnxCache);
            ArgumentNullException.ThrowIfNull(resetBoardTracking);
            ArgumentNullException.ThrowIfNull(resetOverlay);

            invalidateScanState();
            invalidateOnnxCache();
            resetBoardTracking();
            resetOverlay();
        }

        internal static bool ShouldDeferScanForPendingOppositeFlip(
            bool confirmedAutoFlip,
            bool? pendingFlip,
            bool currentPlayAsBlack) =>
            !confirmedAutoFlip && pendingFlip.HasValue && pendingFlip.Value != currentPlayAsBlack;

        internal static bool ShouldLogInvalidKingCount(
            int whiteKings,
            int blackKings,
            ref (int White, int Black)? lastInvalidKingCount)
        {
            var current = (White: whiteKings, Black: blackKings);
            if (current == (White: 1, Black: 1))
            {
                lastInvalidKingCount = null;
                return false;
            }

            if (lastInvalidKingCount == current)
                return false;

            lastInvalidKingCount = current;
            return true;
        }

        internal static (bool IsLegal, string? Reason) ValidateTrackingBeforeCommit(
            TrackingUpdate tracking,
            bool playAsBlack)
        {
            ArgumentNullException.ThrowIfNull(tracking);
            if (!tracking.IsValid)
                return (false, "Не удалось распознать оба короля.");
            if (tracking.IsIllegalPosition)
                return (false, tracking.IllegalReason);

            bool whiteToMove = tracking.WhiteToMove ?? (tracking.IsWaitingForOpponent ? playAsBlack : !playAsBlack);
            return FenLegalityValidator.Validate(tracking.Grid, whiteToMove);
        }

        private void ClearExpectedPostMovePonder()
        {
            _expectedPostOurMovePosition = null;
            _lastPonderCandidateReplyMove = null;
            _streamingPonderFallback.Reset();
        }

        private void ResetBoardTracking()
        {
            Interlocked.Increment(ref _searchGenerationId);
            _engine.CancelPonder();
            _speculativePonderCache.Invalidate();
            _lastStartedPonderMeta = null;
            _needsMoveRecalculation = false;
            _frameChangeDetector.Reset();
            ClearExpectedPostMovePonder();
            CancelHumanDelay();
            _stabilityGuard.Reset();
            _gameStateTracker.Reset();
            _gameHistory.Reset();
            _evaluationHistoryGeneration = -1;
            _lastRawPv1WhiteCp = null;
            _lastEvaluationSwingCp = null;
            _lastAntiDrawLogKey = "";
            _lastBestMove = "";
            _streamingPreviewMove = "";
            _streamingPreviewIsCastling = false;
            _lastMoveRussianText = "";
            _lastMoveIsCastling = false;
            _debugInfo = "";
            _lastIllegalFen = "";
            _lastInvalidKingCount = null;
            _activeFen = null;
            _lastStableFullFen = null;
            _lastRenderedStateKey = null;
            _currentGrid = null;
            _advisorMoves.Clear();
            ResetMoveTelemetry();
        }

        private void InvalidateScanState(bool requestRescan = false, bool forceCalculate = false)
        {
            Interlocked.Increment(ref _stateVersion);
            Interlocked.Increment(ref _searchGenerationId);
            _engine.CancelPonder();
            _speculativePonderCache.Invalidate();
            _lastStartedPonderMeta = null;
            _needsMoveRecalculation = false;
            ClearExpectedPostMovePonder();
            _frameChangeDetector.Reset();
            _streamingPreviewMove = "";
            _streamingPreviewIsCastling = false;
            // Смена настроек/профиля/режима и явный ручной пересчёт (Alt+R) инвалидируют кэш Stockfish.
            _engineResultCache.Invalidate();
            try { _scanCts?.Cancel(); } catch { }

            if (requestRescan && !_shutdownStarted)
            {
                Interlocked.Exchange(ref _rescanRequested, 1);
                if (forceCalculate) Interlocked.Exchange(ref _rescanForce, 1);
            }
        }

        private void CancelHumanDelay()
        {
            try
            {
                _humanDelayCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task StartNewGameAndScanAsync()
        {
            try
            {
                await _engine.NewGameAsync(_appLifetimeCts.Token);
                await RunScanAndSuggestAsync(forceCalculate: true);
            }
            catch (OperationCanceledException) when (_appLifetimeCts.IsCancellationRequested)
            {
                _logger.Info("New-game request cancelled during application shutdown.");
            }
            catch (Exception ex)
            {
                _logger.Error("Unable to start a new Stockfish game.", ex);
                UpdateUI($"Ошибка Stockfish: {ex.Message}");
            }
        }

        private async Task RestartEngineAsync()
        {
            try
            {
                await _engine.RestartAsync(_appLifetimeCts.Token);
                if (_isRunning)
                    await RunScanAndSuggestAsync(forceCalculate: true);
            }
            catch (OperationCanceledException) when (_appLifetimeCts.IsCancellationRequested)
            {
                _logger.Info("Engine restart cancelled during application shutdown.");
            }
            catch (Exception ex)
            {
                _logger.Error("Unable to restart Stockfish.", ex);
                UpdateUI($"Ошибка перезапуска Stockfish: {ex.Message}");
            }
        }

        private static string GetRussianPieceShort(char fenPiece) => char.ToUpper(fenPiece) switch
        {
            'P' => "П",
            'N' => "К",
            'B' => "С",
            'R' => "Л",
            'Q' => "Ф",
            'K' => "Кр",
            _ => ""
        };

        private static string GetRussianPieceFull(char fenPiece) => char.ToUpper(fenPiece) switch
        {
            'P' => "Пешка",
            'N' => "Конь",
            'B' => "Слон",
            'R' => "Ладья",
            'Q' => "Ферзь",
            'K' => "Король",
            _ => "Фигура"
        };

        internal static string FormatOverlayHeader(
            bool playAsBlack,
            bool isRunning,
            bool isBlitzTurboMode,
            bool fullStrength,
            int targetElo,
            bool usingOnnx)
        {
            string sideText = playAsBlack ? "Чёрные" : "Белые";
            string stateText = isRunning ? "Анализ" : "Пауза";
            string speedText = isBlitzTurboMode ? "Блиц" : "Рапид";
            string strengthSuffix = fullStrength ? "" : $" · {targetElo}";
            string modeText = usingOnnx ? "ONNX" : "Шаблоны";
            return $"ChGhost · {sideText} · {stateText} · {speedText}{strengthSuffix} · {modeText}";
        }

        private enum UiSemanticTone
        {
            Paused,
            Running,
            Warning,
            Error
        }

        private UiSemanticTone ResolveStatusTone(string statusMessage)
        {
            if (statusMessage.StartsWith("Ошибка", StringComparison.Ordinal)
                || statusMessage.StartsWith("Не найден", StringComparison.Ordinal)
                || statusMessage.StartsWith("Нелегальная", StringComparison.Ordinal)
                || statusMessage.StartsWith("Не удалось", StringComparison.Ordinal))
            {
                return UiSemanticTone.Error;
            }

            if (!string.IsNullOrEmpty(_startupWarning)
                || statusMessage.Contains("перекрыта", StringComparison.OrdinalIgnoreCase)
                || statusMessage.Contains("не видна", StringComparison.OrdinalIgnoreCase)
                || statusMessage.Contains("Низкая уверенность", StringComparison.Ordinal)
                || statusMessage.Contains("Незнакомый стиль", StringComparison.Ordinal)
                || statusMessage.StartsWith("Дождитесь", StringComparison.Ordinal))
            {
                return UiSemanticTone.Warning;
            }

            return _isRunning ? UiSemanticTone.Running : UiSemanticTone.Paused;
        }

        private void UpdateStrengthDisplay()
        {
            string strengthKey = $"{_isBlitzTurboMode}|{_settings.FullStrength}|{_settings.TargetElo}";
            if (string.Equals(strengthKey, _lastStrengthUiKey, StringComparison.Ordinal))
                return;
            _lastStrengthUiKey = strengthKey;

            StrengthDisplayState strength = HudTelemetryFormatter.FormatStrengthState(
                _isBlitzTurboMode,
                _settings.FullStrength,
                _settings.TargetElo);

            StrengthBadge.Visibility = strength.ShowMaxBadge ? Visibility.Visible : Visibility.Collapsed;
            StrengthBadgeText.Text = strength.MaxBadgeText;
            EloTargetControl.IsEnabled = strength.IsEloControlEnabled;
            EloTargetControl.ToolTip = strength.EloControlTooltip;
            EloTargetText.Text = strength.EloControlText;
            EloTargetText.Foreground = strength.IsEloControlEnabled ? RunningHeaderBrush : MutedTextBrush;
        }

        private void ResetMoveTelemetry() =>
            UpdateMoveTelemetryDisplay(hasMeasurement: false, searchTimeMs: 0, depth: 0, ponderTelemetry: "off");

        private void RefreshTelemetryStrengthOnly()
        {
            UpdateStrengthDisplay();
            UpdateMoveTelemetryDisplay(_hasLastMoveTelemetry, _lastTelemetrySearchMs, _lastTelemetryDepth, _lastTelemetryPonder);
        }

        private void UpdateMoveTelemetryDisplay(bool hasMeasurement, double searchTimeMs, int depth, string ponderTelemetry)
        {
            _hasLastMoveTelemetry = hasMeasurement;
            _lastTelemetrySearchMs = searchTimeMs;
            _lastTelemetryDepth = depth;
            _lastTelemetryPonder = ponderTelemetry;

            TelemetryDisplayState state = HudTelemetryFormatter.FormatTelemetry(
                hasMeasurement,
                searchTimeMs,
                depth,
                ponderTelemetry,
                _settings.PonderEnabled,
                _isBlitzTurboMode,
                _settings.FullStrength,
                _settings.TargetElo);

            string telemetryKey = $"{state.SearchTimeText}|{state.DepthText}|{state.PonderKind}|{state.PonderBadgeText}|{state.PresetStrengthText}";
            if (string.Equals(telemetryKey, _lastTelemetryUiKey, StringComparison.Ordinal))
                return;
            _lastTelemetryUiKey = telemetryKey;

            TelemetryTimeText.Text = state.SearchTimeText;
            TelemetryDepthText.Text = state.DepthText;
            TelemetryPonderText.Text = state.PonderBadgeText;
            TelemetryPresetText.Text = state.PresetStrengthText;

            switch (state.PonderKind)
            {
                case PonderTelemetryKind.Hit:
                    TelemetryPonderText.Foreground = RunningAccentBrush;
                    TelemetryPonderChip.Background = PonderHitBgBrush;
                    TelemetryPonderChip.BorderBrush = PonderHitBorderBrush;
                    break;
                case PonderTelemetryKind.Adopt:
                    TelemetryPonderText.Foreground = PonderAdoptTextBrush;
                    TelemetryPonderChip.Background = PonderAdoptBgBrush;
                    TelemetryPonderChip.BorderBrush = PonderAdoptBorderBrush;
                    break;
                case PonderTelemetryKind.Miss:
                    TelemetryPonderText.Foreground = WarningStatusBrush;
                    TelemetryPonderChip.Background = PonderMissBgBrush;
                    TelemetryPonderChip.BorderBrush = PonderMissBorderBrush;
                    break;
                default:
                    TelemetryPonderText.Foreground = MutedTextBrush;
                    TelemetryPonderChip.Background = PonderOffBgBrush;
                    TelemetryPonderChip.BorderBrush = PonderOffBorderBrush;
                    break;
            }
        }

        private void UpdateUI(string? customStatus = null)
        {
            HeaderText.Text = FormatOverlayHeader(
                _playAsBlack,
                _isRunning,
                _isBlitzTurboMode,
                _settings.FullStrength,
                _settings.TargetElo,
                IsUsingOnnxRecognizer);
            // Use frozen brushes so UI updates avoid allocating new SolidColorBrush objects.
            HeaderText.Foreground = _isRunning ? RunningHeaderBrush : PausedHeaderBrush;
            UpdateStrengthDisplay();

            string resolvedStatus;
            if (customStatus != null)
                resolvedStatus = customStatus;
            else if (!string.IsNullOrEmpty(_startupWarning))
                resolvedStatus = _startupWarning;
            else if (!HasValidBoardBounds())
                resolvedStatus = "Alt+F автопоиск доски · или Alt+1 (верх-лево) и Alt+2 (низ-право)";
            else if (!HasValidSignatures())
                resolvedStatus = "Нет эталонов. Откройте начальную позицию и нажмите Alt+3.";
            else if (_isRunning)
            {
                if (!string.IsNullOrEmpty(_lastMoveRussianText))
                    resolvedStatus = $"Ваш ход: {_lastMoveRussianText}";
                else if (!string.IsNullOrEmpty(_debugInfo))
                    resolvedStatus = _debugInfo;
                else
                    resolvedStatus = "Ожидание хода соперника…";
            }
            else
            {
                resolvedStatus = "Пауза · Alt+3 для анализа";
            }

            StatusText.Text = resolvedStatus;
            switch (ResolveStatusTone(resolvedStatus))
            {
                case UiSemanticTone.Error:
                    StatusIndicatorDot.Background = ErrorStatusBrush;
                    StatusText.Foreground = ErrorStatusBrush;
                    break;
                case UiSemanticTone.Warning:
                    StatusIndicatorDot.Background = WarningStatusBrush;
                    StatusText.Foreground = WarningStatusBrush;
                    break;
                case UiSemanticTone.Running:
                    StatusIndicatorDot.Background = RunningAccentBrush;
                    StatusText.Foreground = RunningHeaderBrush;
                    break;
                default:
                    StatusIndicatorDot.Background = PausedDotBrush;
                    StatusText.Foreground = PausedHeaderBrush;
                    break;
            }
        }

        internal enum RecognizerToggleDecision
        {
            SwitchToOnnx,
            KeepOnnxProtected,
            FallbackToTemplate,
            KeepTemplateOnnxUnavailable
        }

        internal static RecognizerToggleDecision DecideRecognizerToggle(
            bool isUsingOnnx,
            bool isOnnxReady,
            bool modelFileAvailable,
            Func<bool> tryEnsureOnnx)
        {
            ArgumentNullException.ThrowIfNull(tryEnsureOnnx);

            if (!isUsingOnnx)
            {
                return tryEnsureOnnx()
                    ? RecognizerToggleDecision.SwitchToOnnx
                    : RecognizerToggleDecision.KeepTemplateOnnxUnavailable;
            }

            // Защита рабочего ONNX-режима от случайного сброса в Template по Alt+M.
            if (isOnnxReady && modelFileAvailable)
                return RecognizerToggleDecision.KeepOnnxProtected;

            return RecognizerToggleDecision.FallbackToTemplate;
        }

        private bool IsOnnxModelFileAvailable()
        {
            if (_onnxRecognizer is not { IsReady: true } onnx)
                return false;

            if (File.Exists(onnx.ModelPath))
                return true;

            var (resolvedPath, _, _) = ResolveOnnxModelPath(_settings.OnnxModelPath, AppDomain.CurrentDomain.BaseDirectory);
            return File.Exists(resolvedPath);
        }

        internal static bool TryApplyRecognizerToggleSettings(
            RecognizerToggleDecision decision,
            AppSettings settings,
            Action persistSettings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(persistSettings);

            if (decision == RecognizerToggleDecision.SwitchToOnnx)
            {
                settings.UseOnnxRecognizer = true;
                persistSettings();
                return true;
            }

            return false;
        }

        private void ToggleRecognizerMode()
        {
            if (_shutdownStarted || _isCalibrating || _isAutoDetecting)
            {
                UpdateUI("Дождитесь завершения калибровки.");
                return;
            }

            string? errorReason = null;
            RecognizerToggleDecision decision = DecideRecognizerToggle(
                IsUsingOnnxRecognizer,
                _onnxRecognizer?.IsReady ?? false,
                IsOnnxModelFileAvailable(),
                () => TryEnsureOnnxRecognizer(out errorReason));

            switch (decision)
            {
                case RecognizerToggleDecision.KeepTemplateOnnxUnavailable:
                    _logger.Warn($"Switch to ONNX via Alt+M kept Template mode: {errorReason}");
                    UpdateUI($"ONNX недоступен ({errorReason ?? "проверьте модель"}). Остаётся режим Шаблоны.");
                    return;

                case RecognizerToggleDecision.KeepOnnxProtected:
                    _logger.Info($"Alt+M ignored: ONNX mode stays active (model={_onnxRecognizer!.ModelPath}).");
                    UpdateUI("Режим: ONNX активен (защищён от случайного Alt+M)");
                    return;

                case RecognizerToggleDecision.SwitchToOnnx:
                    _useOnnxActive = true;
                    TryApplyRecognizerToggleSettings(decision, _settings, PersistRecognizerSetting);

                    InvalidateScanState(requestRescan: _isRunning, forceCalculate: _isRunning);
                    CancelHumanDelay();
                    ResetBoardTracking();
                    ClearGraphics();
                    InvalidateOnnxCache();
                    _logger.Info($"Recognizer switched via Alt+M: ONNX (model={_onnxRecognizer!.ModelPath}, tile={_onnxRecognizer.TileSize}x{_onnxRecognizer.TileSize}).");
                    RedrawOverlay();
                    UpdateUI("Режим: ONNX · готов");
                    if (_isRunning && HasValidBoardBounds())
                        _ = RunScanAndSuggestAsync(forceCalculate: true);
                    return;

                case RecognizerToggleDecision.FallbackToTemplate:
                    _useOnnxActive = false;

                    CancelHumanDelay();
                    ResetBoardTracking();
                    ClearGraphics();

                    if (!_templateRecognizer.IsReady)
                    {
                        _isRunning = false;
                        _scanTimer.Stop();
                        InvalidateScanState(requestRescan: false, forceCalculate: false);
                        _logger.Warn("ONNX recognizer unavailable; switched via Alt+M to Template (waiting for Alt+3 calibration).");
                        RedrawOverlay();
                        UpdateUI("Режим: Шаблоны · нажмите Alt+3 на стартовой позиции");
                        return;
                    }

                    InvalidateScanState(requestRescan: _isRunning, forceCalculate: _isRunning);
                    _logger.Warn("ONNX recognizer unavailable; switched via Alt+M to Template (ready).");
                    RedrawOverlay();
                    UpdateUI("Режим: Шаблоны · готов");
                    if (_isRunning && HasValidBoardBounds())
                        _ = RunScanAndSuggestAsync(forceCalculate: true);
                    return;
            }
        }

        private void PersistRecognizerSetting()
        {
            try
            {
                _settingsStore.Save(_settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.Error("Unable to save settings after changing recognizer mode.", ex);
                _startupWarning = "Не удалось сохранить настройки.";
            }
        }

        private void ResetAllCalibration()
        {
            // Отменяем отложенное сохранение: тик дебаунса через 500 мс не должен
            // пересоздавать удаляемый ниже board_auto_v13_p{N}.json.
            CancelPendingProfileSave();
            InvalidateScanState();
            _isRunning = false;
            _scanTimer.Stop();
            _templateRecognizer.ResetCalibration();
            InvalidateOnnxCache();
            _fixIndex = 0;
            _boardDetector.Reset();
            _windowTracker.Reset();
            ResetBoardTracking();

            string cfgPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, GetActiveDbFileName());
            try
            {
                if (File.Exists(cfgPath)) File.Delete(cfgPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
            {
                _logger.Error($"Unable to delete profile file '{cfgPath}'.", ex);
                UpdateUI("Калибровка сброшена, но файл профиля не удалён.");
            }
            ClearGraphics();
            _logger.Info($"[П{_activeProfile}] Калибровка сброшена.");
            UpdateUI("Калибровка сброшена. Задайте углы: Alt+1 и Alt+2.");
        }

        private void SaveConfig()
        {
            // Всегда экспортируем калибровку шаблонов: в ONNX-режиме частичная
            // (1–11 классов) калибровка не должна затираться пустым SavedConfig.
            SavedConfig cfg = _templateRecognizer.ExportCalibration();
            WriteProfileConfig(cfg);
        }

        private void ScheduleProfileSave()
        {
            _profileSaveDebounce.Schedule();
            _profileSaveDebounceTimer.Stop();
            _profileSaveDebounceTimer.Start();
        }

        /// <summary>
        /// Немедленно выполняет запланированное отложенное сохранение (если оно есть):
        /// перед сменой профиля и при закрытии приложения, чтобы данные старого
        /// профиля не были записаны в файл нового.
        /// </summary>
        private void FlushPendingProfileSave()
        {
            if (!_profileSaveDebounce.TryTakePending())
                return;
            _profileSaveDebounceTimer.Stop();
            SaveConfig();
        }

        /// <summary>Отменяет отложенное сохранение без записи (сброс калибровки удаляет файл профиля).</summary>
        private void CancelPendingProfileSave()
        {
            _profileSaveDebounce.Cancel();
            _profileSaveDebounceTimer.Stop();
        }

        private void WriteProfileConfig(SavedConfig cfg)
        {
            string cfgPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, GetActiveDbFileName());
            try
            {
                cfg.TopLeftX = _topLeft?.X ?? 0;
                cfg.TopLeftY = _topLeft?.Y ?? 0;
                cfg.BottomRightX = _bottomRight?.X ?? 0;
                cfg.BottomRightY = _bottomRight?.Y ?? 0;
                SettingsStore.WriteAllTextAtomic(cfgPath, JsonSerializer.Serialize(cfg));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.Error($"Unable to save profile '{cfgPath}'.", ex);
                _startupWarning = "Не удалось сохранить профиль. Проверьте доступ к папке приложения.";
                UpdateUI();
            }
        }

        /// <summary>
        /// Ненулевые координаты углов в SavedConfig означают реальную калибровку;
        /// полностью нулевые — пустой профиль, который не должен подменять
        /// отсутствие углов и блокировать legacy-миграцию board_auto_v12.json.
        /// internal для юнит-тестирования решения из LoadConfig.
        /// </summary>
        internal static bool HasCalibratedCorners(SavedConfig cfg) =>
            cfg.TopLeftX != 0 || cfg.TopLeftY != 0 || cfg.BottomRightX != 0 || cfg.BottomRightY != 0;

        private void LoadConfig()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string curDir = Directory.GetCurrentDirectory();
            string dbFile = GetActiveDbFileName();

            string[] candidates =
            {
                System.IO.Path.Combine(baseDir, dbFile),
                System.IO.Path.Combine(curDir, dbFile),
                System.IO.Path.Combine(curDir, "Release_Build", dbFile)
            };

            string? path = candidates.FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    var cfg = JsonSerializer.Deserialize<SavedConfig>(File.ReadAllText(path));
                    if (cfg != null)
                    {
                        _templateRecognizer.ImportCalibration(cfg);
                        // Полностью нулевые координаты — пустой профиль: углы остаются
                        // null, чтобы не блокировать legacy-миграцию board_auto_v12.json
                        // и не путать пустой профиль с реальным углом (0,0).
                        if (HasCalibratedCorners(cfg))
                        {
                            _topLeft = new Point(cfg.TopLeftX, cfg.TopLeftY);
                            _bottomRight = new Point(cfg.BottomRightX, cfg.BottomRightY);
                        }
                        if (_templateRecognizer.IsReady || (IsUsingOnnxRecognizer && HasValidBoardBounds()))
                            return;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    _logger.Error($"Unable to load profile '{path}'.", ex);
                    _startupWarning = "Файл профиля повреждён; используются настройки по умолчанию.";
                }
            }

            string[] legacyNames = _activeProfile switch
            {
                1 => new[] { "board_auto_v12.json", "board_auto_v11.json", "board_auto_v10.json", "board_auto_v9.json" },
                2 => new[] { "board_auto_v12_p2.json", "board_auto_v11_p2.json", "board_auto_v10_p2.json" },
                _ => Array.Empty<string>()
            };

            foreach (string legacyName in legacyNames)
            {
                string[] legacyPaths =
                {
                    System.IO.Path.Combine(baseDir, legacyName),
                    System.IO.Path.Combine(curDir, legacyName),
                    System.IO.Path.Combine(curDir, "Release_Build", legacyName)
                };

                string? legacyPath = legacyPaths.FirstOrDefault(File.Exists);
                if (string.IsNullOrEmpty(legacyPath)) continue;

                try
                {
                    var legacyCfg = JsonSerializer.Deserialize<SavedConfig>(File.ReadAllText(legacyPath));
                    if (legacyCfg != null && !_topLeft.HasValue && !_bottomRight.HasValue)
                    {
                        _topLeft = new Point(legacyCfg.TopLeftX, legacyCfg.TopLeftY);
                        _bottomRight = new Point(legacyCfg.BottomRightX, legacyCfg.BottomRightY);
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    _logger.Error($"Unable to load legacy profile '{legacyPath}'.", ex);
                    _startupWarning = "Файл конфигурации повреждён; используются настройки профиля по умолчанию.";
                }
            }
        }

        private void ToggleEngine()
        {
            if (!HasValidBoardBounds() || !HasValidSignatures())
            {
                UpdateUI("Сначала найдите доску (Alt+F) или задайте углы (Alt+1, Alt+2).");
                return;
            }

            _isRunning = !_isRunning;
            if (_isRunning)
            {
                PrepareExplicitFullRescan(
                    () => InvalidateScanState(),
                    InvalidateOnnxCache,
                    ResetBoardTracking,
                    ClearGraphics);
                // Возобновление после паузы всегда стартует с обычного интервала сканирования
                // (сброс возможного occlusion-backoff до первого тика).
                if (_occlusionBackoffActive)
                    ApplySpeedPreset();
                _scanTimer.Start();
                _ = RunScanAndSuggestAsync(forceCalculate: true);
            }
            else
            {
                InvalidateScanState();
                _scanTimer.Stop();
                if (_occlusionBackoffActive)
                    ApplySpeedPreset();
                CancelHumanDelay();
                ClearGraphics();
            }
            UpdateUI();
        }

        private void DrawCalibrationGrid()
        {
            ClearGraphics();
            if (!HasValidBoardBounds()) return;

            System.Windows.Rect board = GetBoardDipRect();
            double x = board.X;
            double y = board.Y;
            double w = board.Width;
            double h = board.Height;

            SolidColorBrush gridBrush = ObsidianOverlayRenderer.CalibrationGridBrush;

            var border = new System.Windows.Shapes.Rectangle
            {
                Width = w,
                Height = h,
                Stroke = gridBrush,
                StrokeThickness = 2
            };
            Canvas.SetLeft(border, x);
            Canvas.SetTop(border, y);
            OverlayCanvas.Children.Add(border);

            for (int i = 1; i < 8; i++)
            {
                OverlayCanvas.Children.Add(new Line
                {
                    X1 = x + (w / 8.0) * i, Y1 = y,
                    X2 = x + (w / 8.0) * i, Y2 = y + h,
                    Stroke = gridBrush, StrokeThickness = 1
                });
                OverlayCanvas.Children.Add(new Line
                {
                    X1 = x, Y1 = y + (h / 8.0) * i,
                    X2 = x + w, Y2 = y + (h / 8.0) * i,
                    Stroke = gridBrush, StrokeThickness = 1
                });
            }
        }

        private System.Windows.Rect GetBoardDipRect()
        {
            System.Windows.Point topLeft = ScreenToOverlayDip(_topLeft!.Value);
            System.Windows.Point bottomRight = ScreenToOverlayDip(_bottomRight!.Value);
            return new System.Windows.Rect(topLeft, bottomRight);
        }

        private void ApplyOverlayMonitorForBoard()
        {
            if (!HasValidBoardBounds())
                return;
            BoardRect? bounds = _boardDetector.Detect();
            if (bounds.HasValue)
                ApplyOverlayMonitorBounds(new System.Drawing.Rectangle(bounds.Value.Left, bounds.Value.Top, bounds.Value.Width, bounds.Value.Height));
        }

        private void ApplyOverlayMonitorBounds(System.Drawing.Rectangle boardRect)
        {
            if (!Win32Interop.TryGetMonitorBoundsForRect(boardRect, out var monBounds, out bool fullyContained))
                return;
            if (!fullyContained)
                _logger.Warn($"Board rect crosses monitor bounds: board={boardRect}, monitor={monBounds}");
            _overlayMonitorBounds = monBounds;
            try
            {
                WindowState = WindowState.Normal;
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                Win32Interop.SetOverlayBoundsNoActivate(hwnd, monBounds);
            }
            catch (Exception ex)
            {
                _logger.Warn($"SetOverlayBoundsNoActivate failed: {ex.Message}");
            }
        }

        private System.Windows.Point ScreenToOverlayDip(Point screenPoint)
        {
            PresentationSource? source = PresentationSource.FromVisual(OverlayCanvas);
            if (source?.CompositionTarget != null && !source.IsDisposed)
            {
                try
                {
                    return OverlayCanvas.PointFromScreen(new System.Windows.Point(screenPoint.X, screenPoint.Y));
                }
                catch (InvalidOperationException)
                {
                }
            }

            int offsetX = !_overlayMonitorBounds.IsEmpty ? _overlayMonitorBounds.Left : 0;
            int offsetY = !_overlayMonitorBounds.IsEmpty ? _overlayMonitorBounds.Top : 0;
            return new System.Windows.Point(screenPoint.X - offsetX, screenPoint.Y - offsetY);
        }

        private (Bitmap Screen, int OffsetX, int OffsetY) CaptureVirtualScreen()
        {
            System.Drawing.Rectangle bounds = Win32Interop.GetVirtualScreenBounds();
            if (bounds.IsEmpty)
                bounds = new System.Drawing.Rectangle(0, 0, 1, 1);

            var bmp = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using Graphics g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
            return (bmp, bounds.X, bounds.Y);
        }

        private bool TryAttachTargetWindowToBoard(BoardRect bounds)
        {
            if (!_windowTracker.TryAttachToBoard(bounds, _overlayHwnd))
                return false;

            if (_windowTracker.RelativeBounds is { } rel)
            {
                _logger.Info($"[WINDOW] Bound board to target HWND=0x{_windowTracker.TargetHwnd.ToInt64():X} offset=({rel.OffsetX},{rel.OffsetY}) size={rel.Width}x{rel.Height}");
            }
            return true;
        }

        private bool SyncTargetWindowBounds(out BoardRect validBounds)
        {
            BoardRect? detected = _boardDetector.Detect();
            if (detected is not { IsValid: true } current)
            {
                validBounds = default;
                return false;
            }

            WindowSyncResult sync = _windowTracker.SyncBoardBounds(current);
            if (sync.BindingLost)
            {
                _logger.Info("[WINDOW] Target HWND closed or destroyed; resetting window binding.");
                _stabilityGuard.Reset();
                ResetBoardTracking();
                ClearGraphics();
                UpdateUI("Целевое окно закрыто · нажмите Alt+F для привязки.");
                validBounds = default;
                return false;
            }

            if (sync.Moved)
            {
                _topLeft = new Point(sync.UpdatedRect.Left, sync.UpdatedRect.Top);
                _bottomRight = new Point(sync.UpdatedRect.Right, sync.UpdatedRect.Bottom);
                ApplyOverlayMonitorBounds(new System.Drawing.Rectangle(
                    sync.UpdatedRect.Left,
                    sync.UpdatedRect.Top,
                    sync.UpdatedRect.Width,
                    sync.UpdatedRect.Height));
                ScheduleProfileSave();
                InvalidateOnnxCache();
                RedrawOverlayIfNeeded(_lastStableFullFen);
                _logger.Info($"[WINDOW] Window moved; synced board bounds to {sync.UpdatedRect.Left},{sync.UpdatedRect.Top} -> {sync.UpdatedRect.Right},{sync.UpdatedRect.Bottom}");
            }

            validBounds = sync.UpdatedRect;
            return validBounds.IsValid;
        }

        private Bitmap CaptureBoard(BoardRect bounds, IntPtr directTargetHwnd = default, BoardRelativeBounds? directRelative = null)
        {
            int width = bounds.Width;
            int height = bounds.Height;
            if (_captureBitmap == null || _captureBitmap.Width != width || _captureBitmap.Height != height)
            {
                _captureBitmap?.Dispose();
                _captureBitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            }

            if (directTargetHwnd != IntPtr.Zero
                && directRelative is { } rel
                && TryCaptureBoardDirect(directTargetHwnd, rel, _captureBitmap))
            {
                return _captureBitmap;
            }

            using Graphics g = Graphics.FromImage(_captureBitmap);
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new System.Drawing.Size(width, height));
            return _captureBitmap;
        }

        private bool TryCaptureBoardDirect(IntPtr targetHwnd, BoardRelativeBounds rel, Bitmap destination)
        {
            if (!Win32Interop.TryGetWindowRectangle(targetHwnd, out System.Drawing.Rectangle winRect)
                || winRect.Width <= 0
                || winRect.Height <= 0)
                return false;

            if (_directCaptureWindowBitmap == null
                || _directCaptureWindowBitmap.Width != winRect.Width
                || _directCaptureWindowBitmap.Height != winRect.Height)
            {
                _directCaptureWindowBitmap?.Dispose();
                _directCaptureWindowBitmap = new Bitmap(winRect.Width, winRect.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            }

            bool printed;
            using (Graphics winGraphics = Graphics.FromImage(_directCaptureWindowBitmap))
            {
                winGraphics.Clear(Color.Black);
                IntPtr hdc = winGraphics.GetHdc();
                try
                {
                    printed = Win32Interop.TryPrintWindowFullContent(targetHwnd, hdc);
                }
                finally
                {
                    winGraphics.ReleaseHdc(hdc);
                }
            }

            if (!printed)
                return false;

            var srcRect = new System.Drawing.Rectangle(rel.OffsetX, rel.OffsetY, destination.Width, destination.Height);
            using (Graphics destGraphics = Graphics.FromImage(destination))
            {
                destGraphics.Clear(Color.Black);
                destGraphics.DrawImage(
                    _directCaptureWindowBitmap,
                    new System.Drawing.Rectangle(0, 0, destination.Width, destination.Height),
                    srcRect,
                    GraphicsUnit.Pixel);
            }

            return !IsBitmapLikelyBlankBlack(destination);
        }

        private static bool IsBitmapLikelyBlankBlack(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            if (w <= 0 || h <= 0)
                return true;

            int bytesPerPixel = bmp.PixelFormat switch
            {
                System.Drawing.Imaging.PixelFormat.Format24bppRgb => 3,
                System.Drawing.Imaging.PixelFormat.Format32bppRgb => 4,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb => 4,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb => 4,
                _ => 0
            };

            if (bytesPerPixel == 0)
            {
                for (int gy = 1; gy <= 8; gy++)
                {
                    int y = Math.Clamp(h * gy / 9, 0, h - 1);
                    for (int gx = 1; gx <= 8; gx++)
                    {
                        int x = Math.Clamp(w * gx / 9, 0, w - 1);
                        Color px = bmp.GetPixel(x, y);
                        if (px.R > 2 || px.G > 2 || px.B > 2)
                            return false;
                    }
                }
                return true;
            }

            System.Drawing.Imaging.BitmapData bmpData = bmp.LockBits(
                new System.Drawing.Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly,
                bmp.PixelFormat);
            try
            {
                IntPtr scan0 = bmpData.Scan0;
                int stride = bmpData.Stride;
                byte[] px = new byte[3];
                for (int gy = 1; gy <= 8; gy++)
                {
                    int y = Math.Clamp(h * gy / 9, 0, h - 1);
                    IntPtr rowPtr = IntPtr.Add(scan0, y * stride);
                    for (int gx = 1; gx <= 8; gx++)
                    {
                        int x = Math.Clamp(w * gx / 9, 0, w - 1);
                        System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(rowPtr, x * bytesPerPixel), px, 0, 3);
                        if (px[0] > 2 || px[1] > 2 || px[2] > 2)
                            return false;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bmpData);
            }

            return true;
        }

        internal static bool HasValidKingCount(char[,] grid)
        {
            int whiteKings = 0;
            int blackKings = 0;
            for (int r = 0; r < 8; r++)
            {
                for (int c = 0; c < 8; c++)
                {
                    if (grid[r, c] == 'K') whiteKings++;
                    else if (grid[r, c] == 'k') blackKings++;
                }
            }
            return whiteKings == 1 && blackKings == 1;
        }

        private Bitmap CaptureBoardSnapshot()
        {
            BoardRect bounds = _boardDetector.Detect() ?? throw new InvalidOperationException("Board bounds are not configured.");
            return CaptureBoardSnapshot(bounds);
        }

        private static Bitmap CaptureBoardSnapshot(BoardRect bounds)
        {
            Bitmap bmp = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using Graphics g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new System.Drawing.Size(bounds.Width, bounds.Height));
            return bmp;
        }

        private async Task MaybeUnloadIdleEngineAsync()
        {
            if (_settings.EngineIdleUnloadSeconds <= 0)
                return;
            try
            {
                await _engine.UnloadIfIdleAsync(TimeSpan.FromSeconds(_settings.EngineIdleUnloadSeconds));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _logger.Warn($"Idle engine unload failed: {ex.Message}");
            }
        }

        private async Task ScanAndSuggestAsync(bool forceCalculate = false)
        {
            if (_isScanning || !HasValidBoardBounds() || !HasValidSignatures()) return;

            if (!forceCalculate && Win32Interop.IsLeftMouseButtonDown())
            {
                _gameStateTracker.ResetPendingTransition();
                _frameChangeDetector.ResetPending();
                return;
            }

            if (!SyncTargetWindowBounds(out BoardRect validBounds))
                return;

            bool bypassZOrderOcclusion = _settings.CaptureTargetWindowDirect
                && _windowTracker.TargetHwnd != IntPtr.Zero
                && _windowTracker.IsTargetWindowVisibleAndNotMinimized();

            bool isOccludedNow = !bypassZOrderOcclusion
                && _windowTracker.IsCurrentTargetOccluded(_overlayHwnd, validBounds);

            ScanGateAction gate = _stabilityGuard.BeginScanCheck(isOccludedNow);
            if (isOccludedNow)
            {
                _gameStateTracker.ResetPendingTransition();
                _frameChangeDetector.ResetPending();
                if (gate.JustEnteredOcclusion)
                {
                    _logger.Info("[OCCLUSION] Board occluded by upper window or minimized; pausing scans.");
                    _lastBoardVisible = false;
                    _engine.CancelPonder();
                    _speculativePonderCache.Invalidate();
                    _lastStartedPonderMeta = null;
                    ClearExpectedPostMovePonder();
                    _frameChangeDetector.Reset();
                    ClearDisplayedHintAndOverlay();
                    UpdateUI("Доска перекрыта");
                }

                // Лёгкий backoff интервала сканирования во время occlusion (не меньше пресета):
                // меньше CPU/GC-нагруз; при появлении окна интервал мгновенно восстанавливается ниже.
                if (!_occlusionBackoffActive)
                {
                    _occlusionBackoffActive = true;
                    _scanTimer.Interval = GetOcclusionBackoffInterval();
                }
                await MaybeUnloadIdleEngineAsync();
                return;
            }

            if (_occlusionBackoffActive)
            {
                _occlusionBackoffActive = false;
                ApplySpeedPreset();
            }

            if (gate.ShouldSkipCapture)
                return;

            _isScanning = true;
            _scanCts = CancellationTokenSource.CreateLinkedTokenSource(_appLifetimeCts.Token);
            CancellationToken scanToken = _scanCts.Token;
            long versionSnap = Interlocked.Read(ref _stateVersion);
            bool IsStale() => _shutdownStarted || versionSnap != Interlocked.Read(ref _stateVersion);
            bool playAsBlackSnap = _playAsBlack;
            bool forceFullRefreshSnap = gate.ShouldInvalidateOnnxCache && _stabilityGuard.ConsumeForceFullRefresh();
            bool hasPendingTransitionSnap = _gameStateTracker.HasPendingTransition;
            bool forceRecognizeSnap = forceCalculate || forceFullRefreshSnap || _stabilityGuard.IsAwaitingRecoveryConfirmation;
            IntPtr directHwndSnap = bypassZOrderOcclusion ? _windowTracker.TargetHwnd : IntPtr.Zero;
            BoardRelativeBounds? directRelSnap = bypassZOrderOcclusion ? _windowTracker.RelativeBounds : null;
            _activeFen = null;
            double inferMs = 0;
            int dirtyCount = 0;
            try
            {
                IBoardRecognizer recognizerSnap = ActiveRecognizer;
                (BoardRecognitionResult recognition, BoardFrameCheckOutcome frameOutcome) = await Task.Run(() =>
                {
                    if (forceFullRefreshSnap)
                    {
                        _frameChangeDetector.Reset();
                        if (recognizerSnap is OnnxBoardRecognizer onnxPre)
                            onnxPre.InvalidateCache();
                    }

                    Bitmap bmp = CaptureBoard(validBounds, directHwndSnap, directRelSnap);
                    BoardFrameCheckResult check = _frameChangeDetector.Inspect(
                        bmp,
                        playAsBlackSnap,
                        hasPendingTransitionSnap,
                        forceRecognizeSnap);

                    if (check.Outcome != BoardFrameCheckOutcome.RunRecognizer && check.ReusedResult is not null)
                        return (check.ReusedResult, check.Outcome);

                    return (recognizerSnap.Recognize(bmp, playAsBlackSnap), BoardFrameCheckOutcome.RunRecognizer);
                });
                if (IsStale()) return;

                if (ShouldSkipStaticConfirmedFrame(frameOutcome, _lastStableFullFen, _needsMoveRecalculation))
                {
                    _stabilityGuard.ReportValidPosition();
                    _lastIllegalFen = "";
                    _lastInvalidKingCount = null;
                    _debugInfo = "";
                    await MaybeUnloadIdleEngineAsync();
                    RedrawOverlayIfNeeded(_lastStableFullFen);
                    return;
                }

                bool hasSufficientConfidence = true;
                if (recognizerSnap is OnnxBoardRecognizer onnxRecognizer)
                {
                    if (frameOutcome == BoardFrameCheckOutcome.RunRecognizer)
                    {
                        inferMs = onnxRecognizer.LastInferenceMs;
                        dirtyCount = onnxRecognizer.LastDirtySquareCount;
                    }
                    if (frameOutcome == BoardFrameCheckOutcome.RunRecognizer && !onnxRecognizer.LastBoardVisible)
                    {
                        _stabilityGuard.ReportVisualOcclusion();
                        _gameStateTracker.ResetPendingTransition();
                        _frameChangeDetector.Reset();
                        _engine.CancelPonder();
                        _speculativePonderCache.Invalidate();
                        _lastStartedPonderMeta = null;
                        ClearExpectedPostMovePonder();
                        ClearDisplayedHintState();
                        if (_lastBoardVisible)
                        {
                            _logger.Info("Board is occluded; pausing board scans.");
                            _lastBoardVisible = false;
                            ClearGraphics();
                            UpdateUI("Доска не видна — анализ приостановлен.");
                        }

                        // Backoff и при визуальной перекрытости доски (checkerboard не найден).
                        if (!_occlusionBackoffActive)
                        {
                            _occlusionBackoffActive = true;
                            _scanTimer.Interval = GetOcclusionBackoffInterval();
                        }
                        await MaybeUnloadIdleEngineAsync();
                        return;
                    }
                    if (_occlusionBackoffActive)
                    {
                        _occlusionBackoffActive = false;
                        ApplySpeedPreset();
                    }
                    _lastBoardVisible = true;

                    ConfidenceDecision confDecision = _stabilityGuard.EvaluateConfidence(
                        recognition.MeanConfidence,
                        isBoardVisible: true);
                    hasSufficientConfidence = !confDecision.IsLowConfidence;
                    if (confDecision.IsLowConfidence)
                    {
                        _gameStateTracker.ResetPendingTransition();
                        _frameChangeDetector.ResetPending();
                        InvalidPositionDecision grace = _stabilityGuard.EvaluateInvalidPositionGrace(bypassGrace: forceCalculate);
                        _logger.Warn($"[VISION] Low ONNX confidence: mean={recognition.MeanConfidence:F3}, min={recognition.MinConfidence:F3} (< {ScanStabilityGuard.DefaultMinConfidenceThreshold:F2}); skipping frame.");
                        if (confDecision.ShowStyleWarning && !grace.ShouldSuppressError)
                        {
                            InvalidateDisplayedPosition(_frameChangeDetector, ref _needsMoveRecalculation, ClearDisplayedHintAndOverlay);
                            UpdateUI(IsOnnxModelFileAvailable()
                                ? "Низкая уверенность ONNX · проверьте доску и перекрытия"
                                : "Незнакомый стиль фигур · Alt+M шаблоны");
                        }
                        await MaybeUnloadIdleEngineAsync();
                        return;
                    }
                }
                else
                {
                    _lastBoardVisible = true;
                }

                bool hasValidKings = HasValidKingCount(recognition.RawGrid);
                bool? pendingFlip = recognizerSnap is OnnxBoardRecognizer
                    ? OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(recognition.RawGrid, _playAsBlack)
                    : null;
                bool confirmedAutoFlip = _stabilityGuard.EvaluateAutoFlip(
                    pendingFlip,
                    _playAsBlack,
                    hasSufficientConfidence && hasValidKings);

                RecoveryFrameDecision recoveryDecision = _stabilityGuard.EvaluateRecoveryFrame(
                    recognition.RawFen,
                    hasValidKings,
                    hasSufficientConfidence);
                if (recoveryDecision.IsSettling)
                {
                    _gameStateTracker.ResetPendingTransition();
                    await MaybeUnloadIdleEngineAsync();
                    return;
                }

                if (confirmedAutoFlip && recognizerSnap is OnnxBoardRecognizer onnxFlip)
                {
                    _playAsBlack = pendingFlip!.Value;
                    recognition = onnxFlip.ReprojectCachedResult(_playAsBlack);
                    playAsBlackSnap = _playAsBlack;
                    ResetBoardTracking();
                    SaveConfig();
                    UpdateUI();
                    _logger.Info($"[ORIENT] Auto-flipped playAsBlack={_playAsBlack} from live board (confirmed by 2 frames).");
                }
                else if (ShouldDeferScanForPendingOppositeFlip(confirmedAutoFlip, pendingFlip, _playAsBlack))
                {
                    // Доска вероятно перевернулась — ждём подтверждения автоповорота на следующем кадре,
                    // не пропуская перевёрнутую матрицу в трекер и движок (даже при forceCalculate).
                    _gameStateTracker.ResetPendingTransition();
                    await MaybeUnloadIdleEngineAsync();
                    return;
                }

                if (recoveryDecision.RecoveryJustCompleted && !forceCalculate)
                    _gameStateTracker.PrimeDebouncedFen(recognition.RawFen);

                scanToken.ThrowIfCancellationRequested();
                if (IsStale()) return;
                TrackingUpdate tracking = _gameStateTracker.Update(recognition, forceCalculate, playAsBlackSnap);
                bool shouldLogInvalidKingCount = !tracking.IsDebounced && ShouldLogInvalidKingCount(
                    tracking.WhiteKings, tracking.BlackKings, ref _lastInvalidKingCount);
                if (IsInvalidKingFrame(tracking, hasValidKings))
                {
                    if (shouldLogInvalidKingCount)
                        _logger.Warn($"Invalid king count: white={tracking.WhiteKings}, black={tracking.BlackKings}");
                    await HandleInvalidPositionFrameAsync(
                        "Не удалось распознать оба короля. Нажмите Alt+3 для пересчёта.",
                        useCustomStatus: false, bypassGrace: forceCalculate);
                    return;
                }
                if (tracking.IsDebounced)
                {
                    if (frameOutcome == BoardFrameCheckOutcome.RunRecognizer)
                        _frameChangeDetector.CommitPendingFrame(recognition, _lastBoardVisible);
                    else
                        _frameChangeDetector.ResetPending();
                    await MaybeUnloadIdleEngineAsync();
                    return;
                }

                string fullFen = BuildFullFen(tracking, playAsBlackSnap);
                if (tracking.IsIllegalPosition)
                {
                    if (fullFen != _lastIllegalFen)
                    {
                        _logger.Info($"[SKIP] Illegal FEN: {tracking.IllegalReason} | fen={fullFen}");
                        _lastIllegalFen = fullFen;
                    }
                    await HandleInvalidPositionFrameAsync(
                        $"Нелегальная позиция: {tracking.IllegalReason}",
                        useCustomStatus: true,
                        bypassGrace: forceCalculate);
                    return;
                }

                bool recalculateUnchanged = false;
                if (tracking.IsUnchanged)
                {
                    UnchangedFrameAction unchangedAction = ResolveUnchangedFrame(
                        recoveryDecision.RecoveryJustCompleted,
                        _needsMoveRecalculation,
                        tracking.IsWaitingForOpponent,
                        _lastBestMove);
                    recalculateUnchanged = unchangedAction == UnchangedFrameAction.Recalculate;
                    if (!recalculateUnchanged)
                    {
                        if (!HasValidKingCount(tracking.Grid))
                        {
                            await HandleInvalidPositionFrameAsync(
                                "Не удалось распознать оба короля. Нажмите Alt+3 для пересчёта.",
                                useCustomStatus: false,
                                bypassGrace: forceCalculate);
                            return;
                        }
                        _stabilityGuard.ReportValidPosition();
                        _lastIllegalFen = "";
                        _currentGrid = tracking.Grid;
                        _debugInfo = "";
                        _lastStableFullFen = fullFen;
                        if (frameOutcome == BoardFrameCheckOutcome.RunRecognizer)
                            _frameChangeDetector.CommitConfirmedFrame(recognition, _lastBoardVisible);
                        if (unchangedAction == UnchangedFrameAction.RestoreWaitingStatus)
                        {
                            _needsMoveRecalculation = false;
                            UpdateUI("Ожидание хода соперника…");
                        }
                        await MaybeUnloadIdleEngineAsync();
                        RedrawOverlayIfNeeded(fullFen);
                        return;
                    }
                }

                char[,] stableGrid = tracking.Grid;
                var (isLegal, illegalReason) = ValidateTrackingBeforeCommit(tracking, playAsBlackSnap);
                if (!isLegal)
                {
                    if (fullFen != _lastIllegalFen)
                    {
                        _logger.Info($"[SKIP] Illegal FEN: {illegalReason} | fen={fullFen}");
                        _lastIllegalFen = fullFen;
                    }
                    await HandleInvalidPositionFrameAsync(
                        $"Нелегальная позиция: {illegalReason}",
                        useCustomStatus: true,
                        bypassGrace: forceCalculate,
                        resetTrackerOnBypass: true);
                    return;
                }

                _stabilityGuard.ReportValidPosition();
                _lastIllegalFen = "";
                _lastInvalidKingCount = null;
                _gameHistory.Update(fullFen);
                if (_evaluationHistoryGeneration != _gameHistory.Generation)
                {
                    _evaluationHistoryGeneration = _gameHistory.Generation;
                    _lastRawPv1WhiteCp = null;
                    _lastEvaluationSwingCp = null;
                }

                _currentGrid = stableGrid;
                _debugInfo = "";
                AcceptDisplayedPosition(fullFen, ref _lastStableFullFen, DiscardPreviousPositionHint);

                if (tracking.IsWaitingForOpponent)
                {
                    _needsMoveRecalculation = false;
                    _frameChangeDetector.CommitConfirmedFrame(recognition, _lastBoardVisible);
                    ClearDisplayedHintState();
                    StartSpeculativePonderIfEligible();
                    await MaybeUnloadIdleEngineAsync();
                    RedrawOverlayIfNeeded(fullFen);
                    UpdateUI("Ожидание хода соперника…");
                    return;
                }

                if (!tracking.ShouldCalculateMove && !recalculateUnchanged)
                {
                    _needsMoveRecalculation = false;
                    _frameChangeDetector.CommitConfirmedFrame(recognition, _lastBoardVisible);
                    await MaybeUnloadIdleEngineAsync();
                    RedrawOverlayIfNeeded(fullFen);
                    return;
                }

                _needsMoveRecalculation = true;
                ClearExpectedPostMovePonder();
                _activeFen = fullFen;
                ChessPosition? currentPosition = _gameHistory.Current;
                int moveTimeMs = BlitzMoveTimeCalculator.GetBaseMoveTime(_settings, _isBlitzTurboMode);
                if (currentPosition is not null)
                {
                    int legalMoveCount = ChessRules.GetLegalMoves(currentPosition).Count;
                    int? reliableFullmoveNumber = _gameHistory.IsRootedAtStandardStart
                        ? 1 + _gameHistory.Moves.Count / 2
                        : null;
                    int? previousSideToMoveCp = _lastRawPv1WhiteCp.HasValue
                        ? BlitzMoveTimeCalculator.FromWhitePerspective(_lastRawPv1WhiteCp.Value, currentPosition.WhiteToMove)
                        : null;
                    moveTimeMs = BlitzMoveTimeCalculator.Calculate(
                        _settings,
                        _isBlitzTurboMode,
                        currentPosition,
                        legalMoveCount,
                        reliableFullmoveNumber,
                        _lastEvaluationSwingCp,
                        previousSideToMoveCp);
                }
                string positionCommand = currentPosition is null
                    ? $"position fen {fullFen}"
                    : _gameHistory.BuildPositionCommand(fullFen);
                string historySignature = _gameHistory.CacheSignature;

                _advisorMoves.Clear();
                bool isAdvisorMode = _settings.StealthHumanize && _settings.ShowAdvisorArrows;
                bool antiDrawActive = currentPosition is not null
                    && AntiDrawMoveSelector.IsActive(_settings, _isBlitzTurboMode);
                bool humanizerActive = (isAdvisorMode && _settings.MultiPvCount > 1)
                    || (!_settings.FullStrength && _settings.StealthHumanize && _settings.HumanPacingEnabled && _settings.MultiPvCount > 1);
                bool useMultiPv = antiDrawActive || humanizerActive;
                int requestedMultiPv = AntiDrawMoveSelector.GetEffectiveMultiPv(_settings, _isBlitzTurboMode, useMultiPv);
                int initialMultiPv = AntiDrawMoveSelector.GetInitialMultiPv(_settings, _isBlitzTurboMode, useMultiPv, humanizerActive);
                int targetAntiDrawMultiPv = Math.Clamp(_settings.AntiDrawMultiPv, 1, 6);
                IReadOnlyList<CandidateMove> candidates = Array.Empty<CandidateMove>();
                string bestMove = "(none)";
                int appliedDelayMs = 0;
                int pvCount = 1;
                int pickIndex = 1;
                double telemetrySearchMs = 0;
                int telemetryDepth = 0;
                string telemetryPonder = "off";

                var engineCacheKey = EngineResultCacheKey.BuildKey(
                    fullFen,
                    moveTimeMs,
                    useMultiPv,
                    requestedMultiPv,
                    playAsBlackSnap,
                    _settings,
                    _activeProfile,
                    _isBlitzTurboMode,
                    positionCommand,
                    historySignature);
                EngineResultSnapshot? cachedSnapshot = null;
                bool engineCacheHit = !forceCalculate
                    && _engineResultCache.TryGet(engineCacheKey, out cachedSnapshot);
                if (engineCacheHit)
                {
                    _engine.CancelPonder();
                    _speculativePonderCache.Invalidate();
                    _lastStartedPonderMeta = null;
                    bestMove = cachedSnapshot!.BestMove;
                    candidates = cachedSnapshot.Candidates;
                    pvCount = cachedSnapshot.PvCount;
                    pickIndex = cachedSnapshot.PickIndex;
                    telemetrySearchMs = 0;
                    telemetryDepth = candidates.FirstOrDefault()?.Depth ?? 0;
                    telemetryPonder = "cache";
                    foreach (string alt in cachedSnapshot.AdvisorMoves)
                        _advisorMoves.Add(alt);
                    _logger.Info($"[CACHE] Reusing Stockfish result (pv={pvCount}, pick=#{pickIndex}) for unchanged position fen={fullFen}.");

                    if (ShouldReplayCachedPacingDelay(
                            recoveryDecision.RecoveryJustCompleted,
                            forceCalculate,
                            _settings.HumanPacingEnabled,
                            cachedSnapshot.AppliedDelayMs))
                    {
                        var delayCts = CancellationTokenSource.CreateLinkedTokenSource(scanToken);
                        _humanDelayCts = delayCts;
                        try
                        {
                            await Task.Delay(cachedSnapshot.AppliedDelayMs, delayCts.Token);
                        }
                        catch (OperationCanceledException) when (!_appLifetimeCts.IsCancellationRequested)
                        {
                            if (_needsMoveRecalculation)
                                _frameChangeDetector.ResetConfirmed();
                            return;
                        }
                        finally
                        {
                            if (ReferenceEquals(_humanDelayCts, delayCts))
                                _humanDelayCts = null;
                            delayCts.Dispose();
                        }
                        if (IsStale() || _activeFen != fullFen || (!_isRunning && !forceCalculate) || scanToken.IsCancellationRequested)
                        {
                            if (_needsMoveRecalculation)
                                _frameChangeDetector.ResetConfirmed();
                            return;
                        }
                        appliedDelayMs = cachedSnapshot.AppliedDelayMs;
                    }
                }
                else
                {
                    long generationId = Interlocked.Increment(ref _searchGenerationId);
                    _streamingPreviewMove = "";
                    _streamingPreviewIsCastling = false;

                    bool suppressStreamingForPacing = useMultiPv
                        && AntiDrawMoveSelector.ShouldEnablePacing(_settings, humanizerActive)
                        && !forceCalculate;
                    var streamingGate = new StreamingArrowGate(
                        generationId,
                        () => Volatile.Read(ref _searchGenerationId),
                        _settings.StreamingPvEnabled,
                        _settings.StreamingMinDepth,
                        _settings.StreamingUiThrottleMs,
                        suppressStreamingForPacing,
                        antiDrawActive,
                        currentPosition,
                        antiDrawActive ? _gameHistory.CreateTwiceSeenRepetitionKeys() : null,
                        timeProvider: null,
                        switchHysteresisCp: _settings.StreamingSwitchHysteresisCp);

                    if (currentPosition is not null)
                        _streamingPonderFallback.BeginSearch(currentPosition);

                    void HandleStreamPv(CandidateMove candidate)
                    {
                        if (currentPosition is not null && generationId == Volatile.Read(ref _searchGenerationId))
                            _streamingPonderFallback.RecordCandidate(currentPosition, candidate);

                        StreamingArrowDecision decision = streamingGate.TryAccept(candidate);
                        if (!decision.ShouldDisplay || string.IsNullOrEmpty(decision.MoveUci))
                            return;

                        string uci = decision.MoveUci;
                        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                        {
                            if (streamingGate.IsFinalized
                                || !string.IsNullOrEmpty(_lastBestMove)
                                || generationId != Volatile.Read(ref _searchGenerationId)
                                || IsStale()
                                || (!_isRunning && !forceCalculate)
                                || scanToken.IsCancellationRequested
                                || !string.Equals(_activeFen, fullFen, StringComparison.Ordinal))
                            {
                                return;
                            }

                            ApplyStreamingPreviewArrow(uci, stableGrid, fullFen);
                        }));
                    }

                    var sfStopwatch = System.Diagnostics.Stopwatch.StartNew();
                    EngineSearchResult searchResult;
                    bool fromPonderCache = false;
                    EngineSearchOrigin searchOrigin = EngineSearchOrigin.FreshSearch;
                    StartedPonderMeta? startedPonder = _lastStartedPonderMeta;
                    _lastStartedPonderMeta = null;
                    string currentRepKey = currentPosition is not null
                        ? ChessRules.GetRepetitionKey(currentPosition)
                        : fullFen;
                    var ponderCacheKey = SpeculativePonderKey.Build(positionCommand, currentRepKey, initialMultiPv, _settings);
                    string engineBestMove;
                    string? enginePonderMove;
                    CandidateMove? rawPv1;

                    try
                    {
                        if (!forceCalculate
                            && _settings.PonderEnabled
                            && _speculativePonderCache.TryTakeMatch(ponderCacheKey, moveTimeMs, out EngineSearchResult? cachedPonder))
                        {
                            fromPonderCache = true;
                            searchOrigin = EngineSearchOrigin.CompletedPonderHit;
                            searchResult = cachedPonder!;
                            _engine.CancelPonder();
                        }
                        else
                        {
                            _speculativePonderCache.Invalidate();
                            searchResult = await _engine.SearchOrAdoptPonderAsync(
                                fullFen,
                                moveTimeMs,
                                initialMultiPv,
                                positionCommand,
                                HandleStreamPv,
                                scanToken);
                            searchOrigin = searchResult.Origin;
                            if (searchOrigin == EngineSearchOrigin.CompletedPonderHit)
                                fromPonderCache = true;
                        }

                        if (IsStale() || (!_isRunning && !forceCalculate) || scanToken.IsCancellationRequested)
                        {
                            if (_needsMoveRecalculation)
                                _frameChangeDetector.ResetConfirmed();
                            return;
                        }

                        candidates = searchResult.Candidates;
                        engineBestMove = searchResult.BestMove;
                        enginePonderMove = searchResult.PonderMove;
                        rawPv1 = candidates.FirstOrDefault(c => c.MultiPvIndex == 1) ?? candidates.FirstOrDefault();

                        if (rawPv1 is not null && currentPosition is not null)
                            RecordRawPv1Evaluation(rawPv1, currentPosition.WhiteToMove);

                        if (_settings.LazyAntiDrawMultiPv
                            && antiDrawActive
                            && currentPosition is not null
                            && AntiDrawMoveSelector.ShouldExpandToAntiDrawMultiPv(
                                rawPv1,
                                currentPosition,
                                _gameHistory,
                                initialMultiPv,
                                targetAntiDrawMultiPv))
                        {
                            int expandMoveTimeMs = Math.Clamp(moveTimeMs / 2, 50, 250);
                            EngineSearchResult expanded = await _engine.SearchAsync(
                                fullFen,
                                expandMoveTimeMs,
                                targetAntiDrawMultiPv,
                                scanToken,
                                positionCommand,
                                HandleStreamPv);

                            if (IsStale() || (!_isRunning && !forceCalculate) || scanToken.IsCancellationRequested)
                            {
                                if (_needsMoveRecalculation)
                                    _frameChangeDetector.ResetConfirmed();
                                return;
                            }

                            if (expanded.Candidates.Count > 0)
                            {
                                searchResult = expanded;
                                candidates = expanded.Candidates;
                                engineBestMove = expanded.BestMove;
                                enginePonderMove = expanded.PonderMove;
                                rawPv1 = candidates.FirstOrDefault(c => c.MultiPvIndex == 1) ?? candidates.FirstOrDefault();
                            }
                        }

                        sfStopwatch.Stop();
                    }
                    finally
                    {
                        streamingGate.MarkFinalized();
                    }

                    pvCount = candidates.Count;

                    if (rawPv1 is not null && !useMultiPv)
                        bestMove = rawPv1.Uci;
                    else if (!useMultiPv)
                        bestMove = engineBestMove;

                    bool antiDrawSwitched = false;
                    if (antiDrawActive && currentPosition is not null && candidates.Count > 0)
                    {
                        AntiDrawDecision antiDraw = AntiDrawMoveSelector.Select(candidates, currentPosition, _gameHistory);
                        candidates = antiDraw.Candidates;
                        antiDrawSwitched = antiDraw.Switched;
                        if (antiDraw.Switched)
                        {
                            string logKey = $"{historySignature}|{antiDraw.OriginalUci}|{antiDraw.SelectedUci}";
                            if (!string.Equals(logKey, _lastAntiDrawLogKey, StringComparison.Ordinal))
                            {
                                _logger.Info($"[ANTI-DRAW] original={antiDraw.OriginalUci} selected={antiDraw.SelectedUci} fen={fullFen}");
                                _lastAntiDrawLogKey = logKey;
                            }
                        }
                    }

                    CandidateMove? finalSelectedCandidate = rawPv1;
                    if (useMultiPv)
                    {
                        if (candidates.Count == 0)
                        {
                            bestMove = engineBestMove == "(none)" ? "(none)" : engineBestMove;
                        }
                        else
                        {
                            var humanizerOptions = new HumanizerOptions(
                                MaxCpLoss: _settings.HumanMaxCpLoss,
                                Temperature: _settings.HumanTemperature,
                                AdvisorMaxGapCp: _settings.AdvisorMaxGapCp,
                                PacingEnabled: AntiDrawMoveSelector.ShouldEnablePacing(_settings, humanizerActive),
                                MinDelayMs: _isBlitzTurboMode ? _settings.HumanDelayBlitzMinMs : _settings.HumanDelayRapidMinMs,
                                MaxDelayMs: _isBlitzTurboMode ? _settings.HumanDelayBlitzMaxMs : _settings.HumanDelayRapidMaxMs,
                                AdvisorMode: isAdvisorMode,
                                StrictBestMove: AntiDrawMoveSelector.ShouldUseStrictBestMove(_settings, humanizerActive, antiDrawSwitched));
                            MoveRecommendation rec = HumanMoveSelector.Select(candidates, stableGrid, humanizerOptions, _rng);
                            finalSelectedCandidate = rec.Primary;
                            bestMove = rec.Primary.Uci;
                            pickIndex = rec.PickIndex;
                            if (_settings.ShowAdvisorArrows)
                            {
                                foreach (CandidateMove alt in rec.Alternatives.Take(2))
                                    _advisorMoves.Add(alt.Uci);
                            }

                            if (_settings.HumanPacingEnabled && rec.RecommendedDelayMs > 0 && !forceCalculate)
                            {
                                var delayCts = CancellationTokenSource.CreateLinkedTokenSource(scanToken);
                                _humanDelayCts = delayCts;
                                try
                                {
                                    await Task.Delay(rec.RecommendedDelayMs, delayCts.Token);
                                }
                                catch (OperationCanceledException) when (!_appLifetimeCts.IsCancellationRequested)
                                {
                                    if (_needsMoveRecalculation)
                                        _frameChangeDetector.ResetConfirmed();
                                    return;
                                }
                                finally
                                {
                                    if (ReferenceEquals(_humanDelayCts, delayCts))
                                        _humanDelayCts = null;
                                    delayCts.Dispose();
                                }
                                if (IsStale() || _activeFen != fullFen || (!_isRunning && !forceCalculate) || scanToken.IsCancellationRequested)
                                {
                                    if (_needsMoveRecalculation)
                                        _frameChangeDetector.ResetConfirmed();
                                    return;
                                }
                                appliedDelayMs = rec.RecommendedDelayMs;
                            }
                        }
                    }

                    if (_settings.PonderEnabled && currentPosition is not null && bestMove != "(none)")
                    {
                        string? resolvedPonder = PonderMoveResolver.Resolve(
                            currentPosition,
                            bestMove,
                            engineBestMove,
                            enginePonderMove,
                            candidates);
                        if (!string.IsNullOrEmpty(resolvedPonder)
                            && ChessRules.TryApplyMove(currentPosition, bestMove, out ChessPosition? afterOurMove))
                        {
                            _expectedPostOurMovePosition = afterOurMove;
                            _lastPonderCandidateReplyMove = resolvedPonder;
                        }
                        else
                        {
                            _expectedPostOurMovePosition = null;
                            _lastPonderCandidateReplyMove = null;
                        }
                    }
                    else
                    {
                        ClearExpectedPostMovePonder();
                    }

                    string ponderTelemetry = ClassifyPonderTelemetry(
                        _settings.PonderEnabled,
                        fromPonderCache,
                        searchOrigin,
                        startedPonder,
                        positionCommand,
                        currentRepKey);
                    bool ponderHit = ponderTelemetry is "hit" or "adopt";
                    int finalDepth = finalSelectedCandidate?.Depth ?? rawPv1?.Depth ?? 0;
                    telemetrySearchMs = sfStopwatch.Elapsed.TotalMilliseconds;
                    telemetryDepth = finalDepth;
                    telemetryPonder = ponderTelemetry;
                    string histTelemetry = ClassifyHistoryTelemetry(positionCommand);
                    _logger.Info($"[MOVE] black={playAsBlackSnap} | inferMs={inferMs:F1} | dirty={dirtyCount} | sfMs={sfStopwatch.Elapsed.TotalMilliseconds:F1} | ponderHit={ponderHit} | ponder={ponderTelemetry} | depth={finalDepth} | flips={streamingGate.ArrowChangesCount} | antiDraw={(antiDrawSwitched ? 1 : 0)} | hist={histTelemetry} | delayMs={appliedDelayMs} | pv={pvCount} | pick=#{pickIndex} | fen={fullFen} | best={bestMove}");
                    _engineResultCache.Store(
                        engineCacheKey,
                        new EngineResultSnapshot(bestMove, candidates, pvCount, pickIndex, _advisorMoves.ToArray(), appliedDelayMs));
                }

                if (IsStale() || (!_isRunning && !forceCalculate) || scanToken.IsCancellationRequested)
                {
                    if (_needsMoveRecalculation)
                        _frameChangeDetector.ResetConfirmed();
                    return;
                }

                _needsMoveRecalculation = false;
                _frameChangeDetector.CommitConfirmedFrame(recognition, _lastBoardVisible);
                _streamingPreviewMove = "";
                _streamingPreviewIsCastling = false;

                if (bestMove.Length >= 4 && bestMove != "(none)")
                {
                    _lastBestMove = bestMove;
                    (_lastMoveIsCastling, _lastMoveRussianText) = FormatMoveForDisplay(bestMove, stableGrid);

                    UpdateMoveTelemetryDisplay(true, telemetrySearchMs, telemetryDepth, telemetryPonder);
                    RedrawOverlayIfNeeded(fullFen);
                    UpdateUI();
                }
                else
                {
                    ClearDisplayedHintAndOverlay();
                }
            }
            catch (OperationCanceledException) when (_appLifetimeCts.IsCancellationRequested || (_scanCts?.IsCancellationRequested ?? false))
            {
                if (_needsMoveRecalculation)
                    _frameChangeDetector.ResetConfirmed();
                _logger.Info("Board scan cancelled.");
            }
            catch (Exception ex)
            {
                bool enginePresent = File.Exists(_enginePath);
                HandleSearchFailure(_frameChangeDetector, enginePresent, ref _needsMoveRecalculation);

                _logger.Error($"Board scan or Stockfish operation failed. fen={_activeFen ?? "-"}", ex);
                _debugInfo = enginePresent
                    ? $"Ошибка движка: {ex.Message}"
                    : $"Не найден {_settings.EngineExecutablePath} рядом с ChGhost.exe.";
                UpdateUI(_debugInfo);
            }
            finally
            {
                _isScanning = false;
                CancellationTokenSource? scanCtsLocal = _scanCts;
                _scanCts = null;
                try { scanCtsLocal?.Dispose(); } catch { }
                if (!_shutdownStarted && Interlocked.Exchange(ref _rescanRequested, 0) == 1)
                {
                    bool force = Interlocked.Exchange(ref _rescanForce, 0) == 1;
                    _ = Dispatcher.BeginInvoke(async delegate
                    {
                        await RunScanAndSuggestAsync(forceCalculate: force).ConfigureAwait(false);
                    });
                }
            }
        }
        private async Task HandleInvalidPositionFrameAsync(
            string debugMessage,
            bool useCustomStatus,
            bool bypassGrace,
            bool resetTrackerOnBypass = false)
        {
            _frameChangeDetector.ResetPending();
            InvalidPositionDecision grace = _stabilityGuard.EvaluateInvalidPositionGrace(bypassGrace);
            if (grace.ShouldSuppressError)
            {
                await MaybeUnloadIdleEngineAsync();
                return;
            }

            if (resetTrackerOnBypass && bypassGrace)
                _gameStateTracker.Reset();
            _debugInfo = debugMessage;
            InvalidateDisplayedPosition(_frameChangeDetector, ref _needsMoveRecalculation, ClearDisplayedHintAndOverlay);
            await MaybeUnloadIdleEngineAsync();
            UpdateUI(useCustomStatus ? _debugInfo : null);
        }

        private void ScheduleRescanSync(bool forceCalculate)
        {
            if (_shutdownStarted)
                return;
            _ = RunScanAndSuggestAsync(forceCalculate);
        }

        private Task RunScanAndSuggestAsync(bool forceCalculate = false)
        {
            if (_shutdownStarted)
                return Task.CompletedTask;
            if (_isScanning)
            {
                Interlocked.Exchange(ref _rescanRequested, 1);
                if (forceCalculate)
                    Interlocked.Exchange(ref _rescanForce, 1);
                return _activeScanTask ?? Task.CompletedTask;
            }

            Task task = ScanAndSuggestAsync(forceCalculate);
            if (!task.IsCompleted)
            {
                _activeScanTask = task;
                task.ContinueWith(
                    completed =>
                    {
                        if (ReferenceEquals(_activeScanTask, completed))
                            Interlocked.CompareExchange(ref _activeScanTask, null, completed);
                    },
                    TaskScheduler.Default);
            }
            return task;
        }

        private void StartSpeculativePonderIfEligible()
        {
            ChessPosition? expectedPos = _expectedPostOurMovePosition;
            string? ponderReply = _lastPonderCandidateReplyMove;
            string? resolvedPonderReply = null;
            if (_gameHistory.Current is not null)
            {
                if (expectedPos is not null
                    && !string.IsNullOrWhiteSpace(ponderReply)
                    && ChessRules.HasSamePosition(_gameHistory.Current, expectedPos))
                {
                    resolvedPonderReply = ponderReply;
                }
                else if (_streamingPonderFallback.TryResolveForPosition(_gameHistory.Current, out string? fallbackPonder))
                {
                    resolvedPonderReply = fallbackPonder;
                }
            }

            ClearExpectedPostMovePonder();

            if (!_settings.PonderEnabled || string.IsNullOrWhiteSpace(resolvedPonderReply))
                return;

            if (!_gameHistory.TryBuildHypotheticalPonderContext(
                    resolvedPonderReply,
                    out ChessPosition? predictedPos,
                    out string? predictedCmd,
                    out string? predictedRepKey))
            {
                return;
            }

            int predictedMoveTimeMs = BlitzMoveTimeCalculator.GetBaseMoveTime(_settings, _isBlitzTurboMode);
            int legalMoveCount = ChessRules.GetLegalMoves(predictedPos!).Count;
            int? predictedFullmove = _gameHistory.IsRootedAtStandardStart
                ? 1 + (_gameHistory.Moves.Count + 1) / 2
                : null;
            int? previousSideToMoveCp = _lastRawPv1WhiteCp.HasValue
                ? BlitzMoveTimeCalculator.FromWhitePerspective(_lastRawPv1WhiteCp.Value, predictedPos!.WhiteToMove)
                : null;
            predictedMoveTimeMs = BlitzMoveTimeCalculator.Calculate(
                _settings,
                _isBlitzTurboMode,
                predictedPos!,
                legalMoveCount,
                predictedFullmove,
                _lastEvaluationSwingCp,
                previousSideToMoveCp);

            bool isAdvisorMode = _settings.StealthHumanize && _settings.ShowAdvisorArrows;
            bool antiDrawActive = AntiDrawMoveSelector.IsActive(_settings, _isBlitzTurboMode);
            bool humanizerActive = (isAdvisorMode && _settings.MultiPvCount > 1)
                || (!_settings.FullStrength && _settings.StealthHumanize && _settings.HumanPacingEnabled && _settings.MultiPvCount > 1);
            bool useMultiPv = antiDrawActive || humanizerActive;
            int baseMultiPv = AntiDrawMoveSelector.GetInitialMultiPv(_settings, _isBlitzTurboMode, useMultiPv, humanizerActive);

            int maxPonderCap = Math.Clamp(Math.Max(5000, predictedMoveTimeMs), 200, 60_000);
            int ponderBudgetMs = Math.Clamp(Math.Max(predictedMoveTimeMs, 600), 200, maxPonderCap);
            var cacheKey = SpeculativePonderKey.Build(predictedCmd!, predictedRepKey!, baseMultiPv, _settings);

            if (_engine.TryStartPonder(
                predictedPos!.ToFen(),
                ponderBudgetMs,
                baseMultiPv,
                predictedCmd!,
                result => _speculativePonderCache.Store(cacheKey, ponderBudgetMs, result),
                _appLifetimeCts.Token))
            {
                _lastStartedPonderMeta = new StartedPonderMeta(predictedCmd!, predictedRepKey!, baseMultiPv, ponderBudgetMs);
            }
        }

        internal static string ClassifyPonderTelemetry(
            bool ponderEnabled,
            bool fromSpeculativeCache,
            EngineSearchOrigin searchOrigin,
            StartedPonderMeta? startedPonder,
            string positionCommand,
            string repetitionKey)
        {
            if (!ponderEnabled)
                return "off";
            if (fromSpeculativeCache || searchOrigin == EngineSearchOrigin.CompletedPonderHit)
                return "hit";
            if (searchOrigin == EngineSearchOrigin.PonderAdopted)
                return "adopt";
            if (startedPonder is null)
                return "miss_unstarted";

            bool samePredictedPosition = string.Equals(startedPonder.PositionCommand, positionCommand, StringComparison.Ordinal)
                && string.Equals(startedPonder.RepetitionKey, repetitionKey, StringComparison.Ordinal);
            return samePredictedPosition ? "miss_key" : "miss_wrong_move";
        }

        internal static string ClassifyHistoryTelemetry(string positionCommand) =>
            positionCommand.Contains(" moves ", StringComparison.Ordinal)
            || string.Equals(positionCommand, "position startpos", StringComparison.Ordinal)
                ? "moves"
                : "fen";

        private void ApplyStreamingPreviewArrow(string uciMove, char[,] grid, string fullFen)
        {
            if (uciMove.Length < 4 || uciMove == "(none)")
                return;

            _streamingPreviewMove = uciMove;
            (_streamingPreviewIsCastling, _lastMoveRussianText) = FormatMoveForDisplay(uciMove, grid);
            RedrawOverlayIfNeeded(fullFen);
            UpdateUI();
        }

        private static (bool IsCastling, string RussianText) FormatMoveForDisplay(string uciMove, char[,] grid)
        {
            int fromCol = uciMove[0] - 'a';
            int fromRow = 8 - (uciMove[1] - '0');
            char movingPiece = (fromRow >= 0 && fromRow < 8 && fromCol >= 0 && fromCol < 8)
                ? grid[fromRow, fromCol]
                : 'P';

            bool isKing = char.ToUpper(movingPiece) == 'K';
            bool isKingSideCastle = isKing && (uciMove == "e1g1" || uciMove == "e8g8");
            bool isQueenSideCastle = isKing && (uciMove == "e1c1" || uciMove == "e8c8");
            if (isKingSideCastle)
                return (true, "Рокировка 0-0 (короткая)");
            if (isQueenSideCastle)
                return (true, "Рокировка 0-0-0 (длинная)");

            string pieceRus = GetRussianPieceFull(movingPiece);
            string fromSq = uciMove.Substring(0, 2);
            string toSq = uciMove.Substring(2, 2);
            string promoSuffix = uciMove.Length >= 5 ? $"={GetRussianPieceShort(uciMove[4])}" : "";
            return (false, $"{pieceRus} {fromSq} → {toSq}{promoSuffix}");
        }

        private void RecordRawPv1Evaluation(CandidateMove rawPv1, bool whiteToMove)
        {
            int currentWhiteCp = BlitzMoveTimeCalculator.ToWhitePerspective(rawPv1, whiteToMove);
            _lastEvaluationSwingCp = _lastRawPv1WhiteCp.HasValue
                ? Math.Abs(currentWhiteCp - _lastRawPv1WhiteCp.Value)
                : null;
            _lastRawPv1WhiteCp = currentWhiteCp;
        }

        internal static string BuildFullFen(TrackingUpdate tracking, bool playAsBlack)
        {
            ArgumentNullException.ThrowIfNull(tracking);
            bool whiteToMove = tracking.WhiteToMove ?? (tracking.IsWaitingForOpponent ? playAsBlack : !playAsBlack);
            char turn = whiteToMove ? 'w' : 'b';
            string epTarget = tracking.EnPassantTarget;
            bool epMatchesTurn = epTarget != "-" && epTarget.Length == 2
                && ((turn == 'w' && epTarget[1] == '6') || (turn == 'b' && epTarget[1] == '3'));
            return $"{tracking.StableFen} {turn} {tracking.CastlingRights} {(epMatchesTurn ? epTarget : "-")} {tracking.HalfmoveClock} {tracking.FullmoveNumber}";
        }

        private string BuildRenderStateKey(string? fullFen)
        {
            BoardRect? bounds = _boardDetector.Detect();
            string boundsKey = bounds is { IsValid: true } b
                ? $"{b.Left},{b.Top},{b.Right},{b.Bottom}|{_overlayMonitorBounds.Left},{_overlayMonitorBounds.Top},{_overlayMonitorBounds.Width},{_overlayMonitorBounds.Height}"
                : "none";
            string advisorKey = _settings.ShowAdvisorArrows && _advisorMoves.Count > 0
                ? string.Join(",", _advisorMoves)
                : "-";
            return ObsidianOverlayRenderer.BuildOverlayRenderStateKey(
                _isRunning,
                _settings.StealthHumanize,
                _settings.HumanPacingEnabled,
                _settings.ShowAdvisorArrows,
                _playAsBlack,
                fullFen,
                _lastBestMove,
                _lastMoveIsCastling,
                _streamingPreviewMove,
                _streamingPreviewIsCastling,
                advisorKey,
                _showDebugOverlay,
                boundsKey);
        }

        private void ClearGraphics()
        {
            _lastRenderedStateKey = null;
            for (int i = OverlayCanvas.Children.Count - 1; i >= 0; i--)
            {
                if (OverlayCanvas.Children[i] != StatusBox)
                    OverlayCanvas.Children.RemoveAt(i);
            }
        }

        private void RedrawOverlayIfNeeded(string? fullFen)
        {
            string renderKey = BuildRenderStateKey(fullFen);
            if (string.Equals(renderKey, _lastRenderedStateKey, StringComparison.Ordinal))
                return;
            RedrawOverlay(fullFen);
        }

        private void RedrawOverlay(string? fullFen = null)
        {
            ClearGraphics();
            if (_showDebugOverlay && _currentGrid != null && HasValidKingCount(_currentGrid))
            {
                DrawXRayLabels(_currentGrid);
            }

            bool hasFinal = !string.IsNullOrEmpty(_lastBestMove);
            bool isPreview = !hasFinal && !string.IsNullOrEmpty(_streamingPreviewMove);
            string? primaryMove = hasFinal ? _lastBestMove : (isPreview ? _streamingPreviewMove : null);
            bool primaryIsCastling = hasFinal ? _lastMoveIsCastling : _streamingPreviewIsCastling;

            if (!string.IsNullOrEmpty(primaryMove) && primaryMove.Length >= 4)
            {
                if (_settings.ShowAdvisorArrows && hasFinal)
                {
                    int advisorIndex = 0;
                    foreach (string altMove in _advisorMoves)
                    {
                        if (advisorIndex >= 2)
                            break;
                        DrawSingleArrow(
                            altMove,
                            advisorIndex == 0 ? ObsidianArrowRole.AdvisorPrimary : ObsidianArrowRole.AdvisorSecondary);
                        advisorIndex++;
                    }
                }

                if (primaryIsCastling)
                    DrawCastlingArrows(primaryMove, isPreview);
                else
                    DrawSingleArrow(primaryMove, isPreview ? ObsidianArrowRole.StreamingPreview : ObsidianArrowRole.FinalPrimary);
            }
            _lastRenderedStateKey = BuildRenderStateKey(fullFen ?? _activeFen ?? _lastStableFullFen);
        }

        private void DrawXRayLabels(char[,] grid)
        {
            if (!HasValidBoardBounds() || !HasValidKingCount(grid)) return;

            System.Windows.Rect board = GetBoardDipRect();
            double cellW = board.Width / 8.0;
            double cellH = board.Height / 8.0;
            double startX = board.X;
            double startY = board.Y;

            for (int r = 0; r < 8; r++)
            {
                for (int c = 0; c < 8; c++)
                {
                    int boardR = _playAsBlack ? 7 - r : r;
                    int boardC = _playAsBlack ? 7 - c : c;
                    char p = grid[boardR, boardC];
                    if (p == '1') continue;

                    bool isWhite = char.IsUpper(p);
                    var badge = new Border
                    {
                        Background = XRayBadgeBackground,
                        BorderBrush = XRayBadgeBorderBrush,
                        BorderThickness = XRayBadgeBorderThickness,
                        CornerRadius = XRayBadgeCornerRadius,
                        Padding = XRayBadgePadding,
                        Child = new TextBlock
                        {
                            Text = GetRussianPieceShort(p),
                            FontFamily = XRayFontFamily,
                            FontWeight = FontWeights.Bold,
                            FontSize = 11,
                            Foreground = isWhite ? XRayWhiteForeground : XRayBlackForeground
                        }
                    };
                    Canvas.SetLeft(badge, startX + c * cellW + 3);
                    Canvas.SetTop(badge, startY + r * cellH + 3);
                    OverlayCanvas.Children.Add(badge);
                }
            }
        }

        private void DrawCastlingArrows(string kingUciMove, bool isPreview)
        {
            DrawSingleArrow(kingUciMove, isPreview ? ObsidianArrowRole.StreamingPreview : ObsidianArrowRole.FinalPrimary);

            string rookMove = kingUciMove switch
            {
                "e1g1" => "h1f1",
                "e1c1" => "a1d1",
                "e8g8" => "h8f8",
                "e8c8" => "a8d8",
                _ => ""
            };

            if (!string.IsNullOrEmpty(rookMove))
            {
                DrawSingleArrow(rookMove, isPreview ? ObsidianArrowRole.StreamingPreview : ObsidianArrowRole.FinalCastlingRook);
            }
        }

        private static readonly SolidColorBrush RunningHeaderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(244, 244, 245));
        private static readonly SolidColorBrush PausedHeaderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(161, 161, 170));
        private static readonly SolidColorBrush MutedTextBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(99, 99, 110));
        private static readonly SolidColorBrush RunningAccentBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(88, 184, 134));
        private static readonly SolidColorBrush PausedDotBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(212, 155, 75));
        private static readonly SolidColorBrush WarningStatusBrush = PausedDotBrush;
        private static readonly SolidColorBrush ErrorStatusBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(200, 90, 90));
        private static readonly SolidColorBrush PonderHitBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(19, 34, 27));
        private static readonly SolidColorBrush PonderHitBorderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(36, 66, 51));
        private static readonly SolidColorBrush PonderAdoptTextBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(212, 212, 216));
        private static readonly SolidColorBrush PonderAdoptBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(24, 24, 30));
        private static readonly SolidColorBrush PonderAdoptBorderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(45, 45, 53));
        private static readonly SolidColorBrush PonderMissBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(33, 26, 17));
        private static readonly SolidColorBrush PonderMissBorderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(66, 52, 31));
        private static readonly SolidColorBrush PonderOffBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(17, 17, 20));
        private static readonly SolidColorBrush PonderOffBorderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(34, 34, 40));

        internal static readonly SolidColorBrush XRayBadgeBackground =
            CreateFrozenBrush(System.Windows.Media.Color.FromArgb(220, 9, 9, 11));

        private static readonly SolidColorBrush XRayBadgeBorderBrush = PonderAdoptBorderBrush;
        private static readonly Thickness XRayBadgeBorderThickness = new(1);

        internal static readonly SolidColorBrush XRayWhiteForeground =
            CreateFrozenBrush(System.Windows.Media.Color.FromRgb(244, 244, 245));

        internal static readonly SolidColorBrush XRayBlackForeground =
            CreateFrozenBrush(System.Windows.Media.Color.FromRgb(200, 90, 90));

        internal static readonly System.Windows.Media.FontFamily XRayFontFamily = new("Consolas");

        private static readonly CornerRadius XRayBadgeCornerRadius = new(3);
        private static readonly Thickness XRayBadgePadding = new(4, 0, 4, 0);

        private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        internal static System.Windows.Point[] BuildArrowVertices(double x1, double y1, double x2, double y2, double thickness)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3)
                return Array.Empty<System.Windows.Point>();

            double ux = dx / len;
            double uy = dy / len;
            double nx = -uy;
            double ny = ux;

            double halfShaft = thickness * 0.5;
            double headLen = Math.Min(thickness * 2.6, len * 0.55);
            double halfWing = Math.Max(halfShaft + 2.0, headLen * Math.Tan(Math.PI / 6.0));
            double neckX = x2 - ux * headLen;
            double neckY = y2 - uy * headLen;

            return new[]
            {
                new System.Windows.Point(x1 + nx * halfShaft, y1 + ny * halfShaft),
                new System.Windows.Point(neckX + nx * halfShaft, neckY + ny * halfShaft),
                new System.Windows.Point(neckX + nx * halfWing, neckY + ny * halfWing),
                new System.Windows.Point(x2, y2),
                new System.Windows.Point(neckX - nx * halfWing, neckY - ny * halfWing),
                new System.Windows.Point(neckX - nx * halfShaft, neckY - ny * halfShaft),
                new System.Windows.Point(x1 - nx * halfShaft, y1 - ny * halfShaft)
            };
        }

        private void DrawSingleArrow(string uciMove, ObsidianArrowRole role)
        {
            System.Windows.Rect board = GetBoardDipRect();
            if (board.Width <= 0 || board.Height <= 0)
                return;

            int c1 = uciMove[0] - 'a';
            int r1 = 8 - (uciMove[1] - '0');
            int c2 = uciMove[2] - 'a';
            int r2 = 8 - (uciMove[3] - '0');

            if (_playAsBlack)
            {
                c1 = 7 - c1; r1 = 7 - r1;
                c2 = 7 - c2; r2 = 7 - r2;
            }

            double cellW = board.Width / 8.0;
            double cellH = board.Height / 8.0;
            double x1 = board.X + (c1 + 0.5) * cellW;
            double y1 = board.Y + (r1 + 0.5) * cellH;
            double x2 = board.X + (c2 + 0.5) * cellW;
            double y2 = board.Y + (r2 + 0.5) * cellH;

            ObsidianOverlayRenderer.RenderArrow(OverlayCanvas, x1, y1, x2, y2, cellW, cellH, role);
        }

        private void CloseFromHotkey()
        {
            if (_readyToClose || _shutdownStarted)
                return;

            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_readyToClose)
            {
                base.OnClosing(e);
                return;
            }

            e.Cancel = true;
            if (_shutdownStarted) return;
            _shutdownStarted = true;
            _exitRequested = true;

            _logger.Info("Shutdown started.");
            Interlocked.Increment(ref _searchGenerationId);
            try { _engine.CancelPonder(); } catch { }
            try { _scanTimer.Stop(); } catch { }
            try { UnregisterAllHotkeys(); } catch { }
            try { _scanCts?.Cancel(); } catch { }
            try { _appLifetimeCts.Cancel(); } catch { }

            _ = ShutdownAndCloseAsync();
        }

        private async Task ShutdownAndCloseAsync()
        {
            try
            {
                Task scanTask = _activeScanTask ?? Task.CompletedTask;
                Task calibrationTask = _activeCalibrationTask ?? Task.CompletedTask;
                Task pendingBackground = Task.WhenAll(scanTask, calibrationTask);

                bool backgroundCompleted;
                if (pendingBackground.IsCompleted)
                {
                    backgroundCompleted = true;
                }
                else
                {
                    try
                    {
                        backgroundCompleted = await Task.WhenAny(pendingBackground, Task.Delay(1500)) == pendingBackground;
                    }
                    catch
                    {
                        backgroundCompleted = false;
                    }
                }

                if (!backgroundCompleted)
                    _logger.Warn("Active board scan or calibration did not finish within the shutdown timeout; shared capture resources are left for the OS to reclaim on exit.");

                try
                {
                    if (backgroundCompleted)
                    {
                        _captureBitmap?.Dispose();
                        _captureBitmap = null;
                        _directCaptureWindowBitmap?.Dispose();
                        _directCaptureWindowBitmap = null;
                        _onnxRecognizer?.Dispose();
                        _onnxRecognizer = null;
                        // Отставшие recognizer'ы (смена модели при живых in-flight задачах) освобождаем при Shutdown.
                        _retiredRecognizers.DisposeAll();
                    }
                }
                catch { }

                try
                {
                    if (_engine is IAsyncDisposable asyncEng)
                        await Task.WhenAny(asyncEng.DisposeAsync().AsTask(), Task.Delay(1500));
                    else
                        (_engine as IDisposable)?.Dispose();
                }
                catch { }

                try
                {
                    FlushPendingProfileSave();
                }
                catch { }

                try { _scanCts?.Dispose(); } catch { }
                try { _appLifetimeCts.Dispose(); } catch { }
                _logger.Info("Shutdown completed.");
            }
            finally
            {
                _readyToClose = true;
                try
                {
                    Close();
                }
                finally
                {
                    System.Windows.Application.Current?.Shutdown();
                }
            }
        }

        private void UnregisterAllHotkeys() => UnregisterHotKeys();

        private void UnregisterHotKeys()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            foreach (int id in _registeredHotkeys)
            {
                if (Win32Interop.TryUnregisterHotKey(hwnd, id, out int errorCode))
                    continue;
                if (errorCode != 0)
                    _logger.Warn($"UnregisterHotKey failed for id {id}; Win32 error {errorCode}.");
            }
            _registeredHotkeys.Clear();
        }
    }
}
