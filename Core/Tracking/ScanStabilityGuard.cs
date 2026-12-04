namespace ChGhost.Core.Tracking;

public readonly record struct ScanGateAction(
    bool ShouldSkipCapture,
    bool JustEnteredOcclusion,
    bool ExitedOcclusion,
    bool InRecoveryCooldown,
    bool ShouldInvalidateOnnxCache);

public readonly record struct RecoveryFrameDecision(
    bool IsSettling,
    bool RecoveryJustCompleted);

public readonly record struct ConfidenceDecision(
    bool IsLowConfidence,
    bool ShowStyleWarning,
    int ConsecutiveLowCount);

public readonly record struct InvalidPositionDecision(
    bool ShouldSuppressError,
    TimeSpan GraceElapsed);

public sealed class ScanStabilityGuard
{
    public const int RecoveryCooldownMs = 250;
    public const int RequiredRecoveryFrames = 2;
    public const int RequiredAutoFlipFrames = 2;
    public const double DefaultMinConfidenceThreshold = 0.72;
    public const int LowConfidenceStatusThreshold = 3;
    public static readonly TimeSpan DefaultInvalidPositionGracePeriod = TimeSpan.FromMilliseconds(700);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _invalidPositionGracePeriod;
    private bool _isOccluded;
    private DateTimeOffset? _recoveryCooldownUntil;
    private bool _needsOnnxCacheInvalidation;
    private bool _awaitingRecoveryConfirmation;
    private string? _lastRecoveryRawFen;
    private int _recoveryMatchCount;

    private bool? _pendingFlipTarget;
    private int _pendingFlipStreak;

    private int _consecutiveLowConfidenceCount;
    private bool _hasValidPosition;
    private DateTimeOffset? _invalidPositionFirstSeenUtc;

    public ScanStabilityGuard(
        TimeProvider? timeProvider = null,
        TimeSpan? invalidPositionGracePeriod = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _invalidPositionGracePeriod = invalidPositionGracePeriod.HasValue && invalidPositionGracePeriod.Value >= TimeSpan.Zero
            ? invalidPositionGracePeriod.Value
            : DefaultInvalidPositionGracePeriod;
    }

    public bool IsOccluded => _isOccluded;
    public bool IsAwaitingRecoveryConfirmation => _awaitingRecoveryConfirmation;
    public bool HasValidPosition => _hasValidPosition;
    public TimeSpan InvalidPositionGracePeriod => _invalidPositionGracePeriod;

    public void Reset()
    {
        _isOccluded = false;
        _recoveryCooldownUntil = null;
        _needsOnnxCacheInvalidation = false;
        _awaitingRecoveryConfirmation = false;
        _lastRecoveryRawFen = null;
        _recoveryMatchCount = 0;
        _pendingFlipTarget = null;
        _pendingFlipStreak = 0;
        _consecutiveLowConfidenceCount = 0;
        _hasValidPosition = false;
        _invalidPositionFirstSeenUtc = null;
    }

    /// <summary>
    /// Marks that a legal, validated board position has been observed and resets
    /// any active transient invalid-position grace timer.
    /// </summary>
    public void ReportValidPosition()
    {
        _hasValidPosition = true;
        _invalidPositionFirstSeenUtc = null;
    }

    /// <summary>
    /// Evaluates whether a transient invalid/illegal frame (such as missing/extra kings
    /// or illegal material during a promotion picker modal) should be suppressed within
    /// the grace window instead of flashing an error in the HUD and clearing the overlay.
    /// </summary>
    public InvalidPositionDecision EvaluateInvalidPositionGrace(bool bypassGrace = false)
    {
        if (bypassGrace || !_hasValidPosition || _invalidPositionGracePeriod <= TimeSpan.Zero)
        {
            _invalidPositionFirstSeenUtc = null;
            return new InvalidPositionDecision(ShouldSuppressError: false, GraceElapsed: TimeSpan.Zero);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (!_invalidPositionFirstSeenUtc.HasValue)
        {
            _invalidPositionFirstSeenUtc = now;
            return new InvalidPositionDecision(ShouldSuppressError: true, GraceElapsed: TimeSpan.Zero);
        }

        TimeSpan elapsed = now - _invalidPositionFirstSeenUtc.Value;
        bool shouldSuppress = elapsed < _invalidPositionGracePeriod;
        return new InvalidPositionDecision(ShouldSuppressError: shouldSuppress, GraceElapsed: elapsed);
    }

    public void ResetAutoFlip()
    {
        _pendingFlipTarget = null;
        _pendingFlipStreak = 0;
    }

    public void ReportVisualOcclusion()
    {
        if (_isOccluded)
            return;

        EnterOcclusionState();
    }

    public ScanGateAction BeginScanCheck(bool isOccludedNow)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (isOccludedNow)
        {
            bool justEntered = !_isOccluded;
            EnterOcclusionState();
            return new ScanGateAction(
                ShouldSkipCapture: true,
                JustEnteredOcclusion: justEntered,
                ExitedOcclusion: false,
                InRecoveryCooldown: false,
                ShouldInvalidateOnnxCache: false);
        }

        bool exited = false;
        if (_isOccluded)
        {
            _isOccluded = false;
            _recoveryCooldownUntil = now.AddMilliseconds(RecoveryCooldownMs);
            _needsOnnxCacheInvalidation = true;
            _awaitingRecoveryConfirmation = true;
            _lastRecoveryRawFen = null;
            _recoveryMatchCount = 0;
            ResetAutoFlip();
            exited = true;
        }

        if (_recoveryCooldownUntil.HasValue && now < _recoveryCooldownUntil.Value)
        {
            return new ScanGateAction(
                ShouldSkipCapture: true,
                JustEnteredOcclusion: false,
                ExitedOcclusion: exited,
                InRecoveryCooldown: true,
                ShouldInvalidateOnnxCache: false);
        }

        _recoveryCooldownUntil = null;
        return new ScanGateAction(
            ShouldSkipCapture: false,
            JustEnteredOcclusion: false,
            ExitedOcclusion: exited,
            InRecoveryCooldown: false,
            ShouldInvalidateOnnxCache: _needsOnnxCacheInvalidation);
    }

    public bool ConsumeForceFullRefresh()
    {
        if (!_needsOnnxCacheInvalidation)
            return false;

        _needsOnnxCacheInvalidation = false;
        return true;
    }

    public ConfidenceDecision EvaluateConfidence(
        double meanConfidence,
        bool isBoardVisible,
        double threshold = DefaultMinConfidenceThreshold)
    {
        if (!isBoardVisible)
        {
            _consecutiveLowConfidenceCount = 0;
            return new ConfidenceDecision(IsLowConfidence: false, ShowStyleWarning: false, ConsecutiveLowCount: 0);
        }

        if (meanConfidence < threshold)
        {
            _consecutiveLowConfidenceCount++;
            ResetAutoFlip();
            if (_awaitingRecoveryConfirmation)
            {
                _lastRecoveryRawFen = null;
                _recoveryMatchCount = 0;
            }

            return new ConfidenceDecision(
                IsLowConfidence: true,
                ShowStyleWarning: _consecutiveLowConfidenceCount >= LowConfidenceStatusThreshold,
                ConsecutiveLowCount: _consecutiveLowConfidenceCount);
        }

        _consecutiveLowConfidenceCount = 0;
        return new ConfidenceDecision(IsLowConfidence: false, ShowStyleWarning: false, ConsecutiveLowCount: 0);
    }

    public RecoveryFrameDecision EvaluateRecoveryFrame(
        string rawFen,
        bool hasValidKings,
        bool hasSufficientConfidence)
    {
        if (!_awaitingRecoveryConfirmation)
            return new RecoveryFrameDecision(IsSettling: false, RecoveryJustCompleted: false);

        if (!hasValidKings || !hasSufficientConfidence || string.IsNullOrEmpty(rawFen))
        {
            _lastRecoveryRawFen = null;
            _recoveryMatchCount = 0;
            return new RecoveryFrameDecision(IsSettling: true, RecoveryJustCompleted: false);
        }

        if (string.Equals(_lastRecoveryRawFen, rawFen, StringComparison.Ordinal))
        {
            _recoveryMatchCount++;
            if (_recoveryMatchCount >= RequiredRecoveryFrames)
            {
                _awaitingRecoveryConfirmation = false;
                _lastRecoveryRawFen = null;
                _recoveryMatchCount = 0;
                return new RecoveryFrameDecision(IsSettling: false, RecoveryJustCompleted: true);
            }

            return new RecoveryFrameDecision(IsSettling: true, RecoveryJustCompleted: false);
        }

        _lastRecoveryRawFen = rawFen;
        _recoveryMatchCount = 1;
        return new RecoveryFrameDecision(IsSettling: true, RecoveryJustCompleted: false);
    }

    public bool EvaluateAutoFlip(bool? detectedSide, bool currentPlayAsBlack, bool hasSufficientConfidence)
    {
        if (!hasSufficientConfidence || !detectedSide.HasValue || detectedSide.Value == currentPlayAsBlack)
        {
            ResetAutoFlip();
            return false;
        }

        if (_pendingFlipTarget == detectedSide.Value)
        {
            _pendingFlipStreak++;
        }
        else
        {
            _pendingFlipTarget = detectedSide.Value;
            _pendingFlipStreak = 1;
        }

        if (_pendingFlipStreak >= RequiredAutoFlipFrames)
        {
            ResetAutoFlip();
            return true;
        }

        return false;
    }

    private void EnterOcclusionState()
    {
        _isOccluded = true;
        _recoveryCooldownUntil = null;
        _needsOnnxCacheInvalidation = false;
        _awaitingRecoveryConfirmation = true;
        _lastRecoveryRawFen = null;
        _recoveryMatchCount = 0;
        _consecutiveLowConfidenceCount = 0;
        _hasValidPosition = false;
        _invalidPositionFirstSeenUtc = null;
        ResetAutoFlip();
    }
}
