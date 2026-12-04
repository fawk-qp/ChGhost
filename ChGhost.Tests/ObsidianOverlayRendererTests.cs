using System;
using System.Windows;

namespace ChGhost.Tests;

public class ObsidianOverlayRendererTests
{
    [Fact]
    public void BuildTaperedChevronVertices_ProducesTaperedShaftWithChevronVNotch()
    {
        Point[] vertices = ObsidianOverlayRenderer.BuildTaperedChevronVertices(
            x1: 100,
            y1: 200,
            x2: 100,
            y2: 100,
            thickness: 8.2,
            startOffset: 4.6);

        Assert.Equal(7, vertices.Length);
        Assert.Equal(100, vertices[3].X, precision: 6); // tip X
        Assert.Equal(100, vertices[3].Y, precision: 6); // tip Y

        double baseWidth = Math.Abs(vertices[0].X - vertices[6].X);
        double neckWidth = Math.Abs(vertices[1].X - vertices[5].X);
        double wingWidth = Math.Abs(vertices[2].X - vertices[4].X);

        Assert.True(neckWidth > baseWidth);
        Assert.True(wingWidth > neckWidth);
        // Moving upward (toward smaller Y): neck is closer to tip than swept-back wings (v-notch).
        Assert.True(vertices[1].Y < vertices[2].Y);
        Assert.Equal(vertices[1].Y, vertices[5].Y, precision: 6);
        Assert.Equal(vertices[2].Y, vertices[4].Y, precision: 6);
        Assert.Equal(195.4, vertices[0].Y, precision: 6);
        Assert.Empty(ObsidianOverlayRenderer.BuildTaperedChevronVertices(50, 50, 50, 50, 8.0));
    }

    [Fact]
    public void GetArrowStyle_ReturnsFrozenObsidianMonochromeHierarchy()
    {
        ObsidianArrowStyle finalPrimary = ObsidianOverlayRenderer.GetArrowStyle(ObsidianArrowRole.FinalPrimary);
        ObsidianArrowStyle preview = ObsidianOverlayRenderer.GetArrowStyle(ObsidianArrowRole.StreamingPreview);
        ObsidianArrowStyle advisor1 = ObsidianOverlayRenderer.GetArrowStyle(ObsidianArrowRole.AdvisorPrimary);
        ObsidianArrowStyle advisor2 = ObsidianOverlayRenderer.GetArrowStyle(ObsidianArrowRole.AdvisorSecondary);
        ObsidianArrowStyle threat = ObsidianOverlayRenderer.GetArrowStyle(ObsidianArrowRole.Threat);

        Assert.True(finalPrimary.Fill.IsFrozen);
        Assert.True(finalPrimary.Outline.IsFrozen);
        Assert.True(finalPrimary.StartMarkerInner.IsFrozen);
        Assert.True(ObsidianOverlayRenderer.PreviewDashArray.IsFrozen);
        Assert.True(ObsidianOverlayRenderer.CalibrationGridBrush.IsFrozen);

        Assert.False(finalPrimary.IsDashed);
        Assert.True(finalPrimary.ShowTargetReticle);
        Assert.True(preview.IsDashed);
        Assert.False(preview.ShowTargetReticle);
        Assert.True(finalPrimary.ShaftThickness > preview.ShaftThickness);
        Assert.True(finalPrimary.ShaftThickness > advisor1.ShaftThickness);
        Assert.True(advisor1.ShaftThickness > advisor2.ShaftThickness);
        Assert.True(finalPrimary.Fill.Color.A > preview.Fill.Color.A);
        Assert.Equal(200, threat.Fill.Color.R);
        Assert.Equal(90, threat.Fill.Color.G);
        Assert.Equal(90, threat.Fill.Color.B);
    }

    [Fact]
    public void BuildOverlayRenderStateKey_DistinguishesPreviewFromFinalForSameMove()
    {
        const string fen = "rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1";
        const string bounds = "0,0,800,800|0,0,1920,1080";

        string previewKey = ObsidianOverlayRenderer.BuildOverlayRenderStateKey(
            isRunning: true,
            stealthHumanize: true,
            humanPacingEnabled: false,
            showAdvisorArrows: true,
            playAsBlack: false,
            fullFen: fen,
            lastBestMove: "",
            lastMoveIsCastling: false,
            streamingPreviewMove: "e7e5",
            streamingPreviewIsCastling: false,
            advisorKey: "-",
            showDebugOverlay: false,
            boundsKey: bounds);

        string finalKey = ObsidianOverlayRenderer.BuildOverlayRenderStateKey(
            isRunning: true,
            stealthHumanize: true,
            humanPacingEnabled: false,
            showAdvisorArrows: true,
            playAsBlack: false,
            fullFen: fen,
            lastBestMove: "e7e5",
            lastMoveIsCastling: false,
            streamingPreviewMove: "",
            streamingPreviewIsCastling: false,
            advisorKey: "-",
            showDebugOverlay: false,
            boundsKey: bounds);

        string noneKey = ObsidianOverlayRenderer.BuildOverlayRenderStateKey(
            isRunning: true,
            stealthHumanize: true,
            humanPacingEnabled: false,
            showAdvisorArrows: true,
            playAsBlack: false,
            fullFen: fen,
            lastBestMove: "",
            lastMoveIsCastling: false,
            streamingPreviewMove: "",
            streamingPreviewIsCastling: false,
            advisorKey: "-",
            showDebugOverlay: false,
            boundsKey: bounds);

        Assert.NotEqual(previewKey, finalKey);
        Assert.NotEqual(previewKey, noneKey);
        Assert.NotEqual(finalKey, noneKey);
        Assert.Contains("|preview|e7e5|", previewKey);
        Assert.Contains("|final|e7e5|", finalKey);
    }
}
