using ChGhost.Core.Engine;
using ChGhost.Core.Models;

namespace ChGhost.Tests;

public sealed class AntiDrawPolicyTests
{
    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    public void ActivationRequiresOptInAndFullStrengthOrBlitz(
        bool enabled,
        bool fullStrength,
        bool isBlitz,
        bool expected)
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.AntiDrawEnabled = enabled;
        settings.FullStrength = fullStrength;

        Assert.Equal(expected, AntiDrawMoveSelector.IsActive(settings, isBlitz));
    }

    [Theory]
    [InlineData(true, 1, 3)]
    [InlineData(true, 4, 4)]
    [InlineData(false, 1, 1)]
    public void RequestedMultiPvPreservesLargerAdvisorRequest(bool fullStrength, int configured, int expected)
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.FullStrength = fullStrength;
        settings.AntiDrawEnabled = true;
        settings.AntiDrawMultiPv = 3;
        settings.MultiPvCount = configured;

        int requested = AntiDrawMoveSelector.GetRequestedMultiPv(settings, isBlitz: false);

        Assert.Equal(expected, requested);
    }

    [Fact]
    public void PrecisionBlitzRequestsExactlyOnePv()
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.FullStrength = false;
        settings.AntiDrawEnabled = false;
        settings.MultiPvCount = 4;

        int requested = AntiDrawMoveSelector.GetEffectiveMultiPv(settings, isBlitz: true, useMultiPv: false);

        Assert.Equal(1, requested);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, true, true)]
    public void HumanizerIsPinnedByPrecisionFullStrengthOrActualAntiDrawSwitch(
        bool fullStrength,
        bool humanizerActive,
        bool antiDrawSwitched,
        bool expected)
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.FullStrength = fullStrength;

        Assert.Equal(expected, AntiDrawMoveSelector.ShouldUseStrictBestMove(settings, humanizerActive, antiDrawSwitched));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void PacingRequiresPreviouslyActiveHumanizerPath(
        bool humanizerActive,
        bool pacingEnabled,
        bool expected)
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.HumanPacingEnabled = pacingEnabled;

        Assert.Equal(expected, AntiDrawMoveSelector.ShouldEnablePacing(settings, humanizerActive));
    }
}
