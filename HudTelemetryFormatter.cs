using System;

namespace ChGhost
{
    internal enum PonderTelemetryKind
    {
        Off,
        Hit,
        Adopt,
        Miss
    }

    internal readonly record struct StrengthDisplayState(
        bool ShowMaxBadge,
        string MaxBadgeText,
        bool IsEloControlEnabled,
        string EloControlText,
        string EloControlTooltip,
        string PresetStrengthText);

    internal readonly record struct TelemetryDisplayState(
        string SearchTimeText,
        string DepthText,
        PonderTelemetryKind PonderKind,
        string PonderBadgeText,
        string PresetStrengthText);

    internal static class HudTelemetryFormatter
    {
        public static StrengthDisplayState FormatStrengthState(
            bool isBlitzTurboMode,
            bool fullStrength,
            int targetElo)
        {
            string preset = isBlitzTurboMode ? "BLITZ" : "RAPID";
            if (fullStrength)
            {
                return new StrengthDisplayState(
                    ShowMaxBadge: true,
                    MaxBadgeText: "MAX",
                    IsEloControlEnabled: false,
                    EloControlText: "ELO выкл.",
                    EloControlTooltip: "Ограничение ELO отключено при максимальной силе MAX (Alt+E — переключить).",
                    PresetStrengthText: $"{preset} · MAX");
            }

            return new StrengthDisplayState(
                ShowMaxBadge: false,
                MaxBadgeText: string.Empty,
                IsEloControlEnabled: true,
                EloControlText: $"ELO {targetElo}",
                EloControlTooltip: $"Целевой рейтинг движка: {targetElo} (Alt+E — переключить на MAX).",
                PresetStrengthText: $"{preset} · {targetElo}");
        }

        public static (PonderTelemetryKind Kind, string BadgeText) FormatPonderStatus(
            string? ponderTelemetry,
            bool ponderEnabled)
        {
            if (!ponderEnabled)
                return (PonderTelemetryKind.Off, "OFF");

            return ponderTelemetry?.Trim().ToLowerInvariant() switch
            {
                "hit" => (PonderTelemetryKind.Hit, "HIT"),
                "adopt" => (PonderTelemetryKind.Adopt, "ADOPT"),
                "cache" => (PonderTelemetryKind.Off, "—"),
                "miss" or "miss_unstarted" or "miss_key" or "miss_wrong_move" => (PonderTelemetryKind.Miss, "MISS"),
                _ => (PonderTelemetryKind.Off, "OFF")
            };
        }

        public static TelemetryDisplayState FormatTelemetry(
            bool hasMeasurement,
            double searchTimeMs,
            int depth,
            string? ponderTelemetry,
            bool ponderEnabled,
            bool isBlitzTurboMode,
            bool fullStrength,
            int targetElo)
        {
            StrengthDisplayState strength = FormatStrengthState(isBlitzTurboMode, fullStrength, targetElo);

            if (!hasMeasurement)
            {
                return new TelemetryDisplayState(
                    SearchTimeText: "— ms",
                    DepthText: "d—",
                    PonderKind: PonderTelemetryKind.Off,
                    PonderBadgeText: ponderEnabled ? "—" : "OFF",
                    PresetStrengthText: strength.PresetStrengthText);
            }

            int roundedMs = Math.Max(0, (int)Math.Round(searchTimeMs));
            string timeText = $"{roundedMs} ms";
            string depthText = depth > 0 ? $"d{depth}" : "d—";
            var (ponderKind, ponderBadgeText) = FormatPonderStatus(ponderTelemetry, ponderEnabled);

            return new TelemetryDisplayState(
                SearchTimeText: timeText,
                DepthText: depthText,
                PonderKind: ponderKind,
                PonderBadgeText: ponderBadgeText,
                PresetStrengthText: strength.PresetStrengthText);
        }
    }
}
