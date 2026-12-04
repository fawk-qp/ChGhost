using ChGhost.Core.Chess;
using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

public sealed record StreamingArrowDecision(
    bool ShouldDisplay,
    string? MoveUci,
    int Depth);

/// <summary>
/// Thread-safe, generation-scoped gate for preliminary PV1 streaming updates.
/// Enforces minimum depth, pacing protection, threefold-repetition suppression,
/// evaluation hysteresis with mate priority, unchanged-move deduplication, and UI redraw throttling.
/// </summary>
public sealed class StreamingArrowGate
{
    public const int DefaultSwitchHysteresisCp = 25;

    private readonly object _sync = new();
    private readonly long _generationId;
    private readonly Func<long> _readCurrentGeneration;
    private readonly bool _enabled;
    private readonly int _minDepth;
    private readonly int _throttleMs;
    private readonly int _switchHysteresisCp;
    private readonly bool _suppressForPacing;
    private readonly bool _antiDrawActive;
    private readonly ChessPosition? _position;
    private readonly IReadOnlySet<string>? _twiceSeenRepetitionKeys;
    private readonly TimeProvider _timeProvider;

    private CandidateMove? _lastDisplayedCandidate;
    private DateTimeOffset _lastDispatchUtc;
    private bool _hasDispatched;
    private bool _finalized;
    private int _arrowChangesCount;
    private string? _pendingSwitchUci;
    private int _pendingSwitchLastDepth = -1;
    private int _pendingSwitchCount;

    public StreamingArrowGate(
        long generationId,
        Func<long> readCurrentGeneration,
        bool enabled,
        int minDepth,
        int throttleMs,
        bool suppressForPacing,
        bool antiDrawActive,
        ChessPosition? position,
        IReadOnlySet<string>? twiceSeenRepetitionKeys,
        TimeProvider? timeProvider = null,
        int switchHysteresisCp = DefaultSwitchHysteresisCp)
    {
        ArgumentNullException.ThrowIfNull(readCurrentGeneration);
        _generationId = generationId;
        _readCurrentGeneration = readCurrentGeneration;
        _enabled = enabled;
        _minDepth = Math.Clamp(minDepth, 1, 40);
        _throttleMs = Math.Clamp(throttleMs, 0, 1000);
        _switchHysteresisCp = Math.Clamp(switchHysteresisCp, 0, 300);
        _suppressForPacing = suppressForPacing;
        _antiDrawActive = antiDrawActive;
        _position = position;
        _twiceSeenRepetitionKeys = twiceSeenRepetitionKeys;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long GenerationId => _generationId;

    /// <summary>Whether this generation has been finalized and can no longer emit streaming updates.</summary>
    public bool IsFinalized
    {
        get { lock (_sync) return _finalized; }
    }

    /// <summary>Number of times the displayed streaming arrow switched to a different move.</summary>
    public int ArrowChangesCount
    {
        get { lock (_sync) return _arrowChangesCount; }
    }

    /// <summary>Marks this generation as finalized so no trailing PV updates can emit.</summary>
    public void MarkFinalized()
    {
        lock (_sync)
        {
            _finalized = true;
        }
    }

    /// <summary>Evaluates a candidate PV update and decides whether the UI arrow should update.</summary>
    public StreamingArrowDecision TryAccept(CandidateMove candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (!_enabled || _suppressForPacing)
            return new StreamingArrowDecision(false, null, candidate.Depth);

        if (candidate.MultiPvIndex != 1 || candidate.Depth < _minDepth)
            return new StreamingArrowDecision(false, null, candidate.Depth);

        if (string.IsNullOrWhiteSpace(candidate.Uci) || candidate.Uci == "(none)")
            return new StreamingArrowDecision(false, null, candidate.Depth);

        if (_generationId != _readCurrentGeneration())
            return new StreamingArrowDecision(false, null, candidate.Depth);

        if (_antiDrawActive && WouldCauseProtectedThreefold(candidate))
            return new StreamingArrowDecision(false, null, candidate.Depth);

        lock (_sync)
        {
            if (_finalized || _generationId != _readCurrentGeneration())
                return new StreamingArrowDecision(false, null, candidate.Depth);

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (!_hasDispatched || _lastDisplayedCandidate is null)
            {
                _lastDisplayedCandidate = candidate;
                _lastDispatchUtc = now;
                _hasDispatched = true;
                return new StreamingArrowDecision(true, candidate.Uci, candidate.Depth);
            }

            if (candidate.Depth < _lastDisplayedCandidate.Depth)
                return new StreamingArrowDecision(false, null, candidate.Depth);

            if (string.Equals(_lastDisplayedCandidate.Uci, candidate.Uci, StringComparison.OrdinalIgnoreCase))
            {
                if (candidate.Depth >= _lastDisplayedCandidate.Depth)
                    _lastDisplayedCandidate = candidate;
                ResetPendingSwitch();
                return new StreamingArrowDecision(false, null, candidate.Depth);
            }

            if (string.Equals(_pendingSwitchUci, candidate.Uci, StringComparison.OrdinalIgnoreCase))
            {
                if (candidate.Depth > _pendingSwitchLastDepth)
                {
                    _pendingSwitchLastDepth = candidate.Depth;
                    _pendingSwitchCount++;
                }
            }
            else
            {
                _pendingSwitchUci = candidate.Uci;
                _pendingSwitchLastDepth = candidate.Depth;
                _pendingSwitchCount = 1;
            }

            (bool shouldSwitch, bool bypassThrottle) = EvaluateSwitch(
                _lastDisplayedCandidate,
                candidate,
                _switchHysteresisCp);
            bool depthSafeguard = candidate.Depth - _lastDisplayedCandidate.Depth >= 3
                || _pendingSwitchCount >= 2;
            if (!shouldSwitch && !depthSafeguard)
                return new StreamingArrowDecision(false, null, candidate.Depth);

            if (!bypassThrottle && _throttleMs > 0
                && (now - _lastDispatchUtc).TotalMilliseconds < _throttleMs)
            {
                return new StreamingArrowDecision(false, null, candidate.Depth);
            }

            _lastDisplayedCandidate = candidate;
            _lastDispatchUtc = now;
            _arrowChangesCount++;
            ResetPendingSwitch();
            return new StreamingArrowDecision(true, candidate.Uci, candidate.Depth);
        }
    }

    private void ResetPendingSwitch()
    {
        _pendingSwitchUci = null;
        _pendingSwitchLastDepth = -1;
        _pendingSwitchCount = 0;
    }

    private static (bool ShouldSwitch, bool BypassThrottle) EvaluateSwitch(
        CandidateMove current,
        CandidateMove next,
        int hysteresisCp)
    {
        bool currentWinningMate = current.IsMate && current.MateIn > 0;
        bool currentLosingMate = current.IsMate && current.MateIn < 0;
        bool nextWinningMate = next.IsMate && next.MateIn > 0;
        bool nextLosingMate = next.IsMate && next.MateIn < 0;

        if (nextWinningMate && (!currentWinningMate || next.MateIn < current.MateIn))
            return (true, true);

        if (currentWinningMate && (!nextWinningMate || next.MateIn >= current.MateIn))
            return (false, false);

        if (currentLosingMate && next.EffectiveCp > current.EffectiveCp)
            return (true, true);

        if (!nextLosingMate && current.EffectiveCp <= -150 && next.EffectiveCp >= -50)
            return (true, true);

        bool exceedsHysteresis = next.EffectiveCp - current.EffectiveCp >= hysteresisCp;
        return (exceedsHysteresis, false);
    }

    private bool WouldCauseProtectedThreefold(CandidateMove candidate)
    {
        if (candidate.EffectiveCp < 0
            || _position is null
            || _twiceSeenRepetitionKeys is null
            || _twiceSeenRepetitionKeys.Count == 0)
        {
            return false;
        }

        if (!ChessRules.TryApplyMove(_position, candidate.Uci, out ChessPosition? next))
            return false;

        return _twiceSeenRepetitionKeys.Contains(ChessRules.GetRepetitionKey(next!));
    }
}
