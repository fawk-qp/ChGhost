using ChGhost.Core.Models;

namespace ChGhost.Core.Engine;

/// <summary>
/// Составной ключ кэша результата Stockfish: позиция плюс все влияющие параметры поиска и режима.
/// Совпадение ключа означает, что повторный расчёт даст тот же результат.
/// </summary>
internal sealed record EngineResultCacheKey(
    string FullFen,
    int MoveTimeMs,
    bool UseMultiPv,
    int RequestedMultiPv,
    bool FullStrength,
    int TargetElo,
    bool StealthHumanize,
    bool HumanPacingEnabled,
    bool ShowAdvisorArrows,
    int HumanMaxCpLoss,
    double HumanTemperature,
    int AdvisorMaxGapCp,
    bool PlayAsBlack,
    int ActiveProfile,
    bool IsBlitzTurboMode,
    string PositionCommand = "",
    string HistorySignature = "",
    bool LazyAntiDrawMultiPv = true)
{
    public static EngineResultCacheKey BuildKey(
        string fullFen,
        int moveTimeMs,
        bool useMultiPv,
        int requestedMultiPv,
        bool playAsBlack,
        AppSettings settings,
        int activeProfile,
        bool isBlitzTurboMode,
        string positionCommand = "",
        string historySignature = "")
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullFen);
        return new EngineResultCacheKey(
            fullFen,
            moveTimeMs,
            useMultiPv,
            requestedMultiPv,
            settings.FullStrength,
            settings.TargetElo,
            settings.StealthHumanize,
            settings.HumanPacingEnabled,
            settings.ShowAdvisorArrows,
            settings.HumanMaxCpLoss,
            settings.HumanTemperature,
            settings.AdvisorMaxGapCp,
            playAsBlack,
            activeProfile,
            isBlitzTurboMode,
            positionCommand,
            historySignature,
            settings.LazyAntiDrawMultiPv);
    }
}

/// <summary>Снимок вычисленного результата: авторитетный bestmove, кандидаты и выбранные стрелки советника.</summary>
internal sealed record EngineResultSnapshot(
    string BestMove,
    IReadOnlyList<CandidateMove> Candidates,
    int PvCount,
    int PickIndex,
    IReadOnlyList<string> AdvisorMoves,
    int AppliedDelayMs);

/// <summary>
/// Лёгкий кэш последнего результата Stockfish по составному ключу
/// (см. <see cref="EngineResultCacheKey"/>). После [OCCLUSION] или RecoveryJustCompleted
/// позиция не менялась — повторный запуск движка на 12 потоках не нужен.
/// Явный ручной пересчёт (Alt+R) и любые изменения конфигурации/режима/профиля
/// обходят или инвалидируют кэш. В FullStrength и Precision-режиме авторитетный
/// bestmove берётся из того же расчёта и переиспользуется без изменений.
/// </summary>
internal sealed class EngineResultCache
{
    public static EngineResultCacheKey BuildKey(
        string fullFen,
        int moveTimeMs,
        bool useMultiPv,
        int requestedMultiPv,
        bool playAsBlack,
        AppSettings settings,
        int activeProfile,
        bool isBlitzTurboMode,
        string positionCommand = "",
        string historySignature = "") =>
        EngineResultCacheKey.BuildKey(
            fullFen,
            moveTimeMs,
            useMultiPv,
            requestedMultiPv,
            playAsBlack,
            settings,
            activeProfile,
            isBlitzTurboMode,
            positionCommand,
            historySignature);

    private EngineResultCacheKey? _key;
    private EngineResultSnapshot? _snapshot;

    public bool TryGet(EngineResultCacheKey key, out EngineResultSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_key is not null && _key.Equals(key) && _snapshot is not null)
        {
            snapshot = _snapshot;
            return true;
        }

        snapshot = null;
        return false;
    }

    public void Store(EngineResultCacheKey key, EngineResultSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        _key = key;
        _snapshot = snapshot;
    }

    public void Invalidate()
    {
        _key = null;
        _snapshot = null;
    }
}
