namespace ChGhost.Tests;

public class HudTelemetryFormatterTests
{
    [Fact]
    public void FormatStrengthState_ShowsMaxBadgeAndDisablesEloWhenFullStrength()
    {
        StrengthDisplayState blitzMax = HudTelemetryFormatter.FormatStrengthState(
            isBlitzTurboMode: true,
            fullStrength: true,
            targetElo: 2600);

        Assert.True(blitzMax.ShowMaxBadge);
        Assert.Equal("MAX", blitzMax.MaxBadgeText);
        Assert.False(blitzMax.IsEloControlEnabled);
        Assert.DoesNotContain("2600", blitzMax.EloControlText);
        Assert.Contains("MAX", blitzMax.EloControlTooltip);
        Assert.Equal("BLITZ · MAX", blitzMax.PresetStrengthText);

        StrengthDisplayState rapidMax = HudTelemetryFormatter.FormatStrengthState(
            isBlitzTurboMode: false,
            fullStrength: true,
            targetElo: 2100);

        Assert.True(rapidMax.ShowMaxBadge);
        Assert.False(rapidMax.IsEloControlEnabled);
        Assert.Equal("RAPID · MAX", rapidMax.PresetStrengthText);
    }

    [Fact]
    public void FormatStrengthState_RestoresTargetEloAndEnablesControlWhenFullStrengthOff()
    {
        StrengthDisplayState state = HudTelemetryFormatter.FormatStrengthState(
            isBlitzTurboMode: false,
            fullStrength: false,
            targetElo: 2150);

        Assert.False(state.ShowMaxBadge);
        Assert.Equal(string.Empty, state.MaxBadgeText);
        Assert.True(state.IsEloControlEnabled);
        Assert.Equal("ELO 2150", state.EloControlText);
        Assert.Contains("2150", state.EloControlTooltip);
        Assert.Equal("RAPID · 2150", state.PresetStrengthText);
    }

    [Theory]
    [InlineData("hit", true, "Hit", "HIT")]
    [InlineData("adopt", true, "Adopt", "ADOPT")]
    [InlineData("miss_unstarted", true, "Miss", "MISS")]
    [InlineData("miss_key", true, "Miss", "MISS")]
    [InlineData("miss_wrong_move", true, "Miss", "MISS")]
    [InlineData("off", true, "Off", "OFF")]
    [InlineData("cache", true, "Off", "—")]
    [InlineData("hit", false, "Off", "OFF")]
    [InlineData(null, false, "Off", "OFF")]
    public void FormatPonderStatus_MapsEngineTelemetryToBadge(
        string? rawTelemetry,
        bool ponderEnabled,
        string expectedKindName,
        string expectedBadge)
    {
        PonderTelemetryKind expectedKind = Enum.Parse<PonderTelemetryKind>(expectedKindName);
        var (kind, badge) = HudTelemetryFormatter.FormatPonderStatus(rawTelemetry, ponderEnabled);

        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedBadge, badge);
    }

    [Fact]
    public void FormatTelemetry_FormatsMeasuredAndResetStates()
    {
        TelemetryDisplayState resetState = HudTelemetryFormatter.FormatTelemetry(
            hasMeasurement: false,
            searchTimeMs: 123.4,
            depth: 18,
            ponderTelemetry: "hit",
            ponderEnabled: true,
            isBlitzTurboMode: true,
            fullStrength: true,
            targetElo: 2600);

        Assert.Equal("— ms", resetState.SearchTimeText);
        Assert.Equal("d—", resetState.DepthText);
        Assert.Equal("—", resetState.PonderBadgeText);
        Assert.Equal("BLITZ · MAX", resetState.PresetStrengthText);

        TelemetryDisplayState measured = HudTelemetryFormatter.FormatTelemetry(
            hasMeasurement: true,
            searchTimeMs: 207.6,
            depth: 18,
            ponderTelemetry: "hit",
            ponderEnabled: true,
            isBlitzTurboMode: true,
            fullStrength: true,
            targetElo: 2600);

        Assert.Equal("208 ms", measured.SearchTimeText);
        Assert.Equal("d18", measured.DepthText);
        Assert.Equal(PonderTelemetryKind.Hit, measured.PonderKind);
        Assert.Equal("HIT", measured.PonderBadgeText);
        Assert.Equal("BLITZ · MAX", measured.PresetStrengthText);

        TelemetryDisplayState cacheHit = HudTelemetryFormatter.FormatTelemetry(
            hasMeasurement: true,
            searchTimeMs: 0.0,
            depth: 20,
            ponderTelemetry: "adopt",
            ponderEnabled: true,
            isBlitzTurboMode: false,
            fullStrength: false,
            targetElo: 2200);

        Assert.Equal("0 ms", cacheHit.SearchTimeText);
        Assert.Equal("d20", cacheHit.DepthText);
        Assert.Equal(PonderTelemetryKind.Adopt, cacheHit.PonderKind);
        Assert.Equal("ADOPT", cacheHit.PonderBadgeText);
        Assert.Equal("RAPID · 2200", cacheHit.PresetStrengthText);
    }
}
