using ChGhost.Core.Vision;

namespace ChGhost.Tests;

public class ManualBoardDetectorTests
{
    [Fact]
    public void CornerAtOriginIsStoredAsSetCoordinate()
    {
        var detector = new ManualBoardDetector();

        detector.SetTopLeft(0, 0);
        detector.SetBottomRight(400, 400);

        // (0,0) — валидно установленный угол, а не «пустое» значение.
        Assert.Equal(new System.Drawing.Point(0, 0), detector.TopLeft);
        Assert.Equal(new System.Drawing.Point(400, 400), detector.BottomRight);
        Assert.NotNull(detector.Detect());
    }

    [Fact]
    public void UnsetCornersReturnNullAndDetectNothing()
    {
        var detector = new ManualBoardDetector();

        Assert.Null(detector.TopLeft);
        Assert.Null(detector.BottomRight);
        Assert.Null(detector.Detect());
    }
}
