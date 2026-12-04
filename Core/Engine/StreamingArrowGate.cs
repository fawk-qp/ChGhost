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
/// unchanged-move deduplication, and UI redraw throttling.
/// </summary>
public sealed class StreamingArrowGate
{
    private readonly object _sync = new();
    private readonly long _generationId;
    private readonly Func<long> _readCurrentGeneration;
    private readonly bool _enabled;
    private readonly int _minDepth;
    private readonly int _throttleMs;
    private readonly bool _suppressForPacing;
    private readonly bool _antiDrawActive;
    private readonly ChessPosition? _position;
    private readonly IReadOnlySet<string>? _twiceSeenRepetitionKeys;
    private readonly TimeProvider _timeProvider;

    private string? _lastDisplayedUci;
    private DateTimeOffset _lastDispatchUtc;
    private bool _hasDispatched;
    private bool _finalized;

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
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(readCurrentGeneration);
        _generationId = generationId;
        _readCurrentGeneration = readCurrentGeneration;
        _enabled = enabled;
        _minDepth = Math.Clamp(minDepth, 1, 40);
        _throttleMs = Math.Clamp(throttleMs, 0, 1000);
        _suppressForPacing = suppressForPacing;
        _antiDrawActive = antiDrawActive;
        _position = position;
        _twiceSeenRepetitionKeys = twiceSeenRepetitionKeys;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long GenerationId => _generationId;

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

            if (string.Equals(_lastDisplayedUci, candidate.Uci, StringComparison.OrdinalIgnoreCase))
                return new StreamingArrowDecision(false, null, candidate.Depth);

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_hasDispatched && _throttleMs > 0
                && (now - _lastDispatchUtc).TotalMilliseconds < _throttleMs)
            {
                return new StreamingArrowDecision(false, null, candidate.Depth);
            }

            _lastDisplayedUci = candidate.Uci;
            _lastDispatchUtc = now;
            _hasDispatched = true;
            return new StreamingArrowDecision(true, candidate.Uci, candidate.Depth);
        }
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
