using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ChGhost
{
    internal enum ObsidianArrowRole
    {
        FinalPrimary,
        FinalCastlingRook,
        StreamingPreview,
        AdvisorPrimary,
        AdvisorSecondary,
        Threat
    }

    internal readonly record struct ObsidianArrowStyle(
        SolidColorBrush Fill,
        SolidColorBrush Outline,
        SolidColorBrush StartMarkerInner,
        double ShaftThickness,
        double OutlineThickness,
        double StartRingRadius,
        bool IsDashed,
        bool ShowTargetReticle);

    internal static class ObsidianOverlayRenderer
    {
        internal static readonly SolidColorBrush ObsidianOutlineBrush = CreateFrozenBrush(Color.FromRgb(9, 9, 11));
        internal static readonly SolidColorBrush ObsidianOutlineSoftBrush = CreateFrozenBrush(Color.FromArgb(217, 9, 9, 11));
        internal static readonly SolidColorBrush ObsidianOutlineSubtleBrush = CreateFrozenBrush(Color.FromArgb(200, 9, 9, 11));
        internal static readonly SolidColorBrush ObsidianStartCoreBrush = CreateFrozenBrush(Color.FromArgb(230, 9, 9, 11));

        internal static readonly SolidColorBrush FinalPrimaryFillBrush = CreateFrozenBrush(Color.FromArgb(232, 244, 244, 245));
        internal static readonly SolidColorBrush FinalRookFillBrush = CreateFrozenBrush(Color.FromArgb(204, 212, 212, 216));
        internal static readonly SolidColorBrush StreamingPreviewFillBrush = CreateFrozenBrush(Color.FromArgb(150, 228, 228, 231));
        internal static readonly SolidColorBrush AdvisorPrimaryFillBrush = CreateFrozenBrush(Color.FromArgb(173, 161, 161, 170));
        internal static readonly SolidColorBrush AdvisorSecondaryFillBrush = CreateFrozenBrush(Color.FromArgb(133, 113, 113, 122));
        internal static readonly SolidColorBrush ThreatFillBrush = CreateFrozenBrush(Color.FromArgb(217, 200, 90, 90));

        internal static readonly SolidColorBrush PlatinumMarkerBrush = CreateFrozenBrush(Color.FromRgb(244, 244, 245));
        internal static readonly SolidColorBrush SilverMarkerBrush = CreateFrozenBrush(Color.FromRgb(212, 212, 216));
        internal static readonly SolidColorBrush GraphiteMarkerBrush = CreateFrozenBrush(Color.FromRgb(161, 161, 170));
        internal static readonly SolidColorBrush MutedGraphiteMarkerBrush = CreateFrozenBrush(Color.FromRgb(113, 113, 122));
        internal static readonly SolidColorBrush CarmineMarkerBrush = CreateFrozenBrush(Color.FromRgb(200, 90, 90));

        internal static readonly SolidColorBrush CalibrationGridBrush = CreateFrozenBrush(Color.FromArgb(150, 244, 244, 245));

        internal static readonly DoubleCollection PreviewDashArray = CreateFrozenDashArray(3.0, 2.5);

        internal static ObsidianArrowStyle GetArrowStyle(ObsidianArrowRole role) => role switch
        {
            ObsidianArrowRole.FinalPrimary => new ObsidianArrowStyle(
                Fill: FinalPrimaryFillBrush,
                Outline: ObsidianOutlineBrush,
                StartMarkerInner: PlatinumMarkerBrush,
                ShaftThickness: 8.2,
                OutlineThickness: 2.0,
                StartRingRadius: 5.0,
                IsDashed: false,
                ShowTargetReticle: true),

            ObsidianArrowRole.FinalCastlingRook => new ObsidianArrowStyle(
                Fill: FinalRookFillBrush,
                Outline: ObsidianOutlineBrush,
                StartMarkerInner: SilverMarkerBrush,
                ShaftThickness: 5.4,
                OutlineThickness: 1.6,
                StartRingRadius: 3.6,
                IsDashed: false,
                ShowTargetReticle: false),

            ObsidianArrowRole.StreamingPreview => new ObsidianArrowStyle(
                Fill: StreamingPreviewFillBrush,
                Outline: ObsidianOutlineSoftBrush,
                StartMarkerInner: SilverMarkerBrush,
                ShaftThickness: 6.6,
                OutlineThickness: 1.5,
                StartRingRadius: 4.0,
                IsDashed: true,
                ShowTargetReticle: false),

            ObsidianArrowRole.AdvisorPrimary => new ObsidianArrowStyle(
                Fill: AdvisorPrimaryFillBrush,
                Outline: ObsidianOutlineSoftBrush,
                StartMarkerInner: GraphiteMarkerBrush,
                ShaftThickness: 5.6,
                OutlineThickness: 1.5,
                StartRingRadius: 3.5,
                IsDashed: false,
                ShowTargetReticle: false),

            ObsidianArrowRole.AdvisorSecondary => new ObsidianArrowStyle(
                Fill: AdvisorSecondaryFillBrush,
                Outline: ObsidianOutlineSubtleBrush,
                StartMarkerInner: MutedGraphiteMarkerBrush,
                ShaftThickness: 4.8,
                OutlineThickness: 1.4,
                StartRingRadius: 3.0,
                IsDashed: false,
                ShowTargetReticle: false),

            ObsidianArrowRole.Threat => new ObsidianArrowStyle(
                Fill: ThreatFillBrush,
                Outline: ObsidianOutlineBrush,
                StartMarkerInner: CarmineMarkerBrush,
                ShaftThickness: 6.4,
                OutlineThickness: 1.7,
                StartRingRadius: 4.0,
                IsDashed: false,
                ShowTargetReticle: false),

            _ => throw new ArgumentOutOfRangeException(nameof(role), role, null)
        };

        /// <summary>
        /// Builds a 7-vertex tapered shaft and chevron v-notch arrowhead polygon from (x1, y1) to (x2, y2).
        /// </summary>
        internal static Point[] BuildTaperedChevronVertices(
            double x1,
            double y1,
            double x2,
            double y2,
            double thickness,
            double startOffset = 0.0)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3)
                return Array.Empty<Point>();

            double ux = dx / len;
            double uy = dy / len;
            double nx = -uy;
            double ny = ux;

            double clampedOffset = Math.Clamp(startOffset, 0.0, len * 0.16);
            double sx = x1 + ux * clampedOffset;
            double sy = y1 + uy * clampedOffset;
            double remainingLen = len - clampedOffset;

            const double normalMinHeadLen = 10.5;
            double maxHeadLen = remainingLen * 0.52;
            double headLen = Math.Min(Math.Max(thickness * 2.35, normalMinHeadLen), maxHeadLen);
            // Below the normal minimum, shrink the shaft and wing margin along with the head.
            double widthScale = Math.Min(1.0, headLen / normalMinHeadLen);
            double halfShaftStart = thickness * 0.34 * widthScale;
            double halfShaftEnd = thickness * 0.52 * widthScale;
            double notchDepth = headLen * 0.24;
            double halfWing = Math.Max(halfShaftEnd + 3.0 * widthScale, headLen * 0.60);

            double wingX = x2 - ux * headLen;
            double wingY = y2 - uy * headLen;
            double neckX = wingX + ux * notchDepth;
            double neckY = wingY + uy * notchDepth;

            return new[]
            {
                new Point(sx + nx * halfShaftStart, sy + ny * halfShaftStart),
                new Point(neckX + nx * halfShaftEnd, neckY + ny * halfShaftEnd),
                new Point(wingX + nx * halfWing, wingY + ny * halfWing),
                new Point(x2, y2),
                new Point(wingX - nx * halfWing, wingY - ny * halfWing),
                new Point(neckX - nx * halfShaftEnd, neckY - ny * halfShaftEnd),
                new Point(sx - nx * halfShaftStart, sy - ny * halfShaftStart)
            };
        }

        internal static string BuildOverlayRenderStateKey(
            bool isRunning,
            bool stealthHumanize,
            bool humanPacingEnabled,
            bool showAdvisorArrows,
            bool playAsBlack,
            string? fullFen,
            string? lastBestMove,
            bool lastMoveIsCastling,
            string? streamingPreviewMove,
            bool streamingPreviewIsCastling,
            string advisorKey,
            bool showDebugOverlay,
            string boundsKey)
        {
            bool hasFinal = !string.IsNullOrEmpty(lastBestMove);
            bool hasPreview = !hasFinal && !string.IsNullOrEmpty(streamingPreviewMove);
            string primaryStage = hasFinal ? "final" : (hasPreview ? "preview" : "none");
            string primaryMove = hasFinal ? lastBestMove! : (streamingPreviewMove ?? string.Empty);
            bool primaryIsCastling = hasFinal ? lastMoveIsCastling : streamingPreviewIsCastling;

            return $"{isRunning}|{stealthHumanize}|{humanPacingEnabled}|{showAdvisorArrows}|{playAsBlack}|{fullFen ?? "-"}|{primaryStage}|{primaryMove}|{primaryIsCastling}|{advisorKey}|{showDebugOverlay}|{boundsKey}";
        }

        internal static void RenderArrow(
            Canvas canvas,
            double x1,
            double y1,
            double x2,
            double y2,
            double cellW,
            double cellH,
            ObsidianArrowRole role)
        {
            ArgumentNullException.ThrowIfNull(canvas);

            ObsidianArrowStyle style = GetArrowStyle(role);
            double startOffset = style.StartRingRadius > 0 ? style.StartRingRadius - 0.4 : 0.0;
            Point[] vertices = BuildTaperedChevronVertices(x1, y1, x2, y2, style.ShaftThickness, startOffset);
            if (vertices.Length != 7)
                return;

            if (style.ShowTargetReticle)
                AddTargetReticle(canvas, x2, y2, cellW, cellH);

            AddStartRingMarker(canvas, x1, y1, style);

            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(vertices[0], isFilled: true, isClosed: true);
                for (int i = 1; i < vertices.Length; i++)
                    ctx.LineTo(vertices[i], isStroked: true, isSmoothJoin: false);
            }
            geometry.Freeze();

            var path = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Fill = style.Fill,
                Stroke = style.Outline,
                StrokeThickness = style.OutlineThickness,
                StrokeLineJoin = PenLineJoin.Miter,
                StrokeMiterLimit = 2.5
            };

            if (style.IsDashed)
            {
                path.StrokeDashArray = PreviewDashArray;
                path.StrokeDashCap = PenLineCap.Round;
            }

            canvas.Children.Add(path);
        }

        private static void AddStartRingMarker(Canvas canvas, double cx, double cy, ObsidianArrowStyle style)
        {
            double r = style.StartRingRadius;
            if (r <= 0.5)
                return;

            double diameter = r * 2.0;
            var ring = new Ellipse
            {
                Width = diameter,
                Height = diameter,
                Fill = ObsidianStartCoreBrush,
                Stroke = style.StartMarkerInner,
                StrokeThickness = style.IsDashed ? 1.4 : 1.7,
                Opacity = style.IsDashed ? 0.72 : 0.94
            };
            Canvas.SetLeft(ring, cx - r);
            Canvas.SetTop(ring, cy - r);
            canvas.Children.Add(ring);
        }

        private static void AddTargetReticle(Canvas canvas, double cx, double cy, double cellW, double cellH)
        {
            double halfW = Math.Max(10.0, cellW * 0.40);
            double halfH = Math.Max(10.0, cellH * 0.40);
            double arm = Math.Clamp(Math.Min(cellW, cellH) * 0.16, 4.0, 9.0);

            double left = cx - halfW;
            double right = cx + halfW;
            double top = cy - halfH;
            double bottom = cy + halfH;

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                // Top-left corner
                ctx.BeginFigure(new Point(left, top + arm), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(left, top), isStroked: true, isSmoothJoin: false);
                ctx.LineTo(new Point(left + arm, top), isStroked: true, isSmoothJoin: false);

                // Top-right corner
                ctx.BeginFigure(new Point(right - arm, top), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(right, top), isStroked: true, isSmoothJoin: false);
                ctx.LineTo(new Point(right, top + arm), isStroked: true, isSmoothJoin: false);

                // Bottom-right corner
                ctx.BeginFigure(new Point(right, bottom - arm), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(right, bottom), isStroked: true, isSmoothJoin: false);
                ctx.LineTo(new Point(right - arm, bottom), isStroked: true, isSmoothJoin: false);

                // Bottom-left corner
                ctx.BeginFigure(new Point(left + arm, bottom), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(left, bottom), isStroked: true, isSmoothJoin: false);
                ctx.LineTo(new Point(left, bottom - arm), isStroked: true, isSmoothJoin: false);
            }
            geometry.Freeze();

            // Outer obsidian outline for crisp visibility on light squares
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geometry,
                Stroke = ObsidianOutlineSoftBrush,
                StrokeThickness = 3.0,
                StrokeStartLineCap = PenLineCap.Square,
                StrokeEndLineCap = PenLineCap.Square,
                Opacity = 0.72
            });

            // Inner platinum reticle brackets
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geometry,
                Stroke = PlatinumMarkerBrush,
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Square,
                StrokeEndLineCap = PenLineCap.Square,
                Opacity = 0.85
            });
        }

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static DoubleCollection CreateFrozenDashArray(params double[] values)
        {
            var collection = new DoubleCollection(values);
            collection.Freeze();
            return collection;
        }
    }
}
