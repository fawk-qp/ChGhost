using ChGhost.Core.Contracts;
using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

internal sealed record SpeculativePonderKey(
    string PositionCommand,
    string RepetitionKey,
    int MultiPv,
    bool FullStrength,
    int TargetElo,
    int MoveOverheadMs,
    string SyzygyPath)
{
    public static SpeculativePonderKey Build(
        string positionCommand,
        string repetitionKey,
        int multiPv,
        AppSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(positionCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(repetitionKey);
        ArgumentNullException.ThrowIfNull(settings);

        return new SpeculativePonderKey(
            positionCommand,
            repetitionKey,
            Math.Clamp(multiPv, 1, 6),
            settings.FullStrength,
            settings.TargetElo,
            settings.MoveOverheadMs,
            settings.SyzygyPath);
    }
}

internal sealed record SpeculativePonderEntry(
    SpeculativePonderKey Key,
    int SearchedMoveTimeMs,
    EngineSearchResult Result);

/// <summary>
/// Thread-safe cache holding the latest completed speculative ponder result without
/// disturbing the primary <see cref="EngineResultCache"/> used for occlusion recovery.
/// </summary>
internal sealed class SpeculativePonderCache
{
    private readonly object _sync = new();
    private SpeculativePonderEntry? _entry;

    public void Store(SpeculativePonderKey key, int searchedMoveTimeMs, EngineSearchResult result)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(result);

        lock (_sync)
        {
            _entry = new SpeculativePonderEntry(key, searchedMoveTimeMs, result);
        }
    }

    public bool TryTakeMatch(
        SpeculativePonderKey key,
        int requiredMoveTimeMs,
        out EngineSearchResult? result)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_sync)
        {
            if (_entry is not null
                && _entry.Key.Equals(key)
                && _entry.SearchedMoveTimeMs >= requiredMoveTimeMs)
            {
                result = _entry.Result;
                _entry = null;
                return true;
            }

            result = null;
            return false;
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _entry = null;
        }
    }
}
