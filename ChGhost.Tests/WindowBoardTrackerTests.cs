using System.Drawing;
using ChGhost.Core.Models;
using ChGhost.Core.Native;

namespace ChGhost.Tests;

public class WindowBoardTrackerTests
{
    private static readonly BoardRect SampleBoard = new(120, 140, 520, 540); // 400x400

    [Fact]
    public void TryAttachToBoard_StoresTargetHwndAndRelativeOffsetExcludingOverlay()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(100);
        IntPtr browserHwnd = new(200);
        query.AddWindow(browserHwnd, new Rectangle(100, 100, 1000, 900));
        query.PointLookup = (pt, exclude) =>
        {
            Assert.Equal(overlayHwnd, exclude);
            Assert.Equal(new Point(320, 340), pt);
            return browserHwnd;
        };

        var tracker = new WindowBoardTracker(query);
        bool attached = tracker.TryAttachToBoard(SampleBoard, overlayHwnd);

        Assert.True(attached);
        Assert.Equal(browserHwnd, tracker.TargetHwnd);
        Assert.Equal(new BoardRelativeBounds(20, 40, 400, 400), tracker.RelativeBounds);
    }

    [Fact]
    public void TryAttachToBoard_RejectsOverlayWindowAndInvalidWindows()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(100);
        query.AddWindow(overlayHwnd, new Rectangle(0, 0, 1920, 1080));
        query.PointLookup = (_, _) => overlayHwnd;

        var tracker = new WindowBoardTracker(query);
        bool attached = tracker.TryAttachToBoard(SampleBoard, overlayHwnd);

        Assert.False(attached);
        Assert.Equal(IntPtr.Zero, tracker.TargetHwnd);
        Assert.Null(tracker.RelativeBounds);
    }

    [Fact]
    public void SyncBoardBounds_TracksMovedWindowAndIgnoresMinimizedCoordinates()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(100);
        IntPtr browserHwnd = new(200);
        query.AddWindow(browserHwnd, new Rectangle(100, 100, 1000, 900));
        query.PointLookup = (_, _) => browserHwnd;

        var tracker = new WindowBoardTracker(query);
        Assert.True(tracker.TryAttachToBoard(SampleBoard, overlayHwnd));

        query.SetBounds(browserHwnd, new Rectangle(500, 220, 1000, 900));
        WindowSyncResult moved = tracker.SyncBoardBounds(SampleBoard);

        Assert.True(moved.HasBinding);
        Assert.False(moved.BindingLost);
        Assert.True(moved.Moved);
        Assert.Equal(new BoardRect(520, 260, 920, 660), moved.UpdatedRect);

        // Minimized window must preserve last valid board coordinates instead of using (-32000, -32000).
        query.SetMinimized(browserHwnd, true, new Rectangle(-32000, -32000, 160, 28));
        WindowSyncResult minimized = tracker.SyncBoardBounds(moved.UpdatedRect);

        Assert.True(minimized.HasBinding);
        Assert.False(minimized.BindingLost);
        Assert.False(minimized.Moved);
        Assert.Equal(moved.UpdatedRect, minimized.UpdatedRect);
    }

    [Fact]
    public void SyncBoardBounds_ResetsWhenTargetWindowIsDestroyed()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(100);
        IntPtr browserHwnd = new(200);
        query.AddWindow(browserHwnd, new Rectangle(100, 100, 1000, 900));
        query.PointLookup = (_, _) => browserHwnd;

        var tracker = new WindowBoardTracker(query);
        Assert.True(tracker.TryAttachToBoard(SampleBoard, overlayHwnd));

        query.RemoveWindow(browserHwnd);
        WindowSyncResult result = tracker.SyncBoardBounds(SampleBoard);

        Assert.False(result.HasBinding);
        Assert.True(result.BindingLost);
        Assert.Equal(IntPtr.Zero, tracker.TargetHwnd);
    }

    [Fact]
    public void IsRectOccludedByUpperWindows_RespectsZOrderFiltersAnd15PercentUnionThreshold()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(10);
        IntPtr targetHwnd = new(20);
        IntPtr popup15 = new(30);
        IntPtr popup16 = new(31);
        IntPtr popupSecondHalf = new(32);
        IntPtr invisibleWin = new(40);
        IntPtr cloakedWin = new(41);
        IntPtr emptyToolWin = new(42);
        IntPtr visibleToolWin = new(43);

        var board = new BoardRect(0, 0, 100, 200); // Wait: below 120 fails IsValid, so use 400x400 (area = 160_000)
        board = new BoardRect(0, 0, 400, 400);

        query.AddWindow(targetHwnd, new Rectangle(0, 0, 800, 800));
        // Invisible, cloaked, overlay, and content-less toolwindow should all be skipped.
        query.AddWindow(invisibleWin, new Rectangle(0, 0, 400, 400), isVisible: false);
        query.AddWindow(cloakedWin, new Rectangle(0, 0, 400, 400), isCloaked: true);
        query.AddWindow(emptyToolWin, new Rectangle(0, 0, 400, 400), exStyle: Win32Interop.WsExToolWindow, hasToolContent: false);
        query.AddWindow(overlayHwnd, new Rectangle(0, 0, 400, 400));

        // Exactly 15% of 400x400 = 24_000 px (e.g. 60x400 = 24_000): must NOT count as >15%.
        query.AddWindow(popup15, new Rectangle(0, 0, 60, 400));
        query.ZOrderAbove[targetHwnd] = new[] { overlayHwnd, invisibleWin, cloakedWin, emptyToolWin, popup15 };

        var tracker = new WindowBoardTracker(query);
        Assert.False(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // Same region covered twice (duplicate/overlapping 10% + 10% over exact same rect): union is still 10% -> false.
        query.AddWindow(popupSecondHalf, new Rectangle(0, 0, 40, 400)); // 10%
        query.AddWindow(popup16, new Rectangle(0, 0, 40, 400)); // identical 10%
        query.ZOrderAbove[targetHwnd] = new[] { popupSecondHalf, popup16 };
        Assert.False(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // Disjoint 10% + 10% = 20% > 15% -> true.
        query.SetBounds(popup16, new Rectangle(100, 0, 40, 400)); // disjoint 10%
        Assert.True(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // Single visible WS_EX_TOOLWINDOW covering 20% (80x400) -> true.
        query.AddWindow(visibleToolWin, new Rectangle(0, 0, 80, 400), exStyle: Win32Interop.WsExToolWindow, hasToolContent: true);
        query.ZOrderAbove[targetHwnd] = new[] { visibleToolWin };
        Assert.True(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // Adjacent non-overlapping window on another monitor -> false.
        query.SetBounds(visibleToolWin, new Rectangle(1000, 0, 500, 500));
        Assert.False(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // Minimized target -> true even with no upper windows.
        query.ZOrderAbove[targetHwnd] = Array.Empty<IntPtr>();
        query.SetMinimized(targetHwnd, true, new Rectangle(-32000, -32000, 100, 20));
        Assert.True(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));
    }

    [Fact]
    public void IsRectOccludedByUpperWindows_SingleWindowJustAbove15PercentCounts()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(10);
        IntPtr targetHwnd = new(20);
        IntPtr popup = new(30);

        // Board 400x400 = 160_000 px; threshold is strictly > 15% (24_000 px).
        var board = new BoardRect(0, 0, 400, 400);

        query.AddWindow(targetHwnd, new Rectangle(0, 0, 800, 800));
        // 60x400 = 24_000 px -> exactly 15% -> NOT occluded.
        query.AddWindow(popup, new Rectangle(0, 0, 60, 400));
        query.ZOrderAbove[targetHwnd] = new[] { popup };

        var tracker = new WindowBoardTracker(query);
        Assert.False(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));

        // 61x400 = 24_400 px -> 15.25% -> occluded.
        query.SetBounds(popup, new Rectangle(0, 0, 61, 400));
        Assert.True(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));
    }

    [Fact]
    public void IsRectOccludedByUpperWindows_IgnoresMinimizedUpperWindowAtMinus32000()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(10);
        IntPtr targetHwnd = new(20);
        IntPtr minimizedPopup = new(30);

        var board = new BoardRect(0, 0, 400, 400);

        query.AddWindow(targetHwnd, new Rectangle(0, 0, 800, 800));
        // Minimized window reports (-32000,-32000) bounds and IsIconic -> must be skipped.
        query.AddWindow(minimizedPopup, new Rectangle(-32000, -32000, 400, 400), isIconic: true);
        query.ZOrderAbove[targetHwnd] = new[] { minimizedPopup };

        var tracker = new WindowBoardTracker(query);
        Assert.False(tracker.IsRectOccludedByUpperWindows(targetHwnd, overlayHwnd, board));
    }

    [Fact]
    public void IsRectOccludedByUpperWindows_ReturnsFalse_WhenTargetHwndIsLost()
    {
        var query = new FakeWindowQuery();
        IntPtr overlayHwnd = new(10);
        IntPtr destroyedTarget = new(999);
        IntPtr popup = new(30);

        var board = new BoardRect(0, 0, 400, 400);

        // Target HWND no longer exists -> no occlusion verdict, no crash.
        query.AddWindow(popup, new Rectangle(0, 0, 400, 400));
        query.ZOrderAbove[destroyedTarget] = new[] { popup };

        var tracker = new WindowBoardTracker(query);
        Assert.False(tracker.IsRectOccludedByUpperWindows(destroyedTarget, overlayHwnd, board));
        Assert.False(tracker.IsCurrentTargetOccluded(overlayHwnd, board));
    }

    private sealed class FakeWindowQuery : IWindowQuery
    {
        private readonly Dictionary<IntPtr, WindowEntry> _windows = new();
        public Func<Point, IntPtr, IntPtr>? PointLookup { get; set; }
        public Dictionary<IntPtr, IntPtr[]> ZOrderAbove { get; } = new();

        public void AddWindow(
            IntPtr hwnd,
            Rectangle bounds,
            bool isVisible = true,
            bool isIconic = false,
            bool isCloaked = false,
            int exStyle = 0,
            bool hasToolContent = true)
        {
            _windows[hwnd] = new WindowEntry(bounds, isVisible, isIconic, isCloaked, exStyle, hasToolContent);
        }

        public void SetBounds(IntPtr hwnd, Rectangle bounds)
        {
            _windows[hwnd] = _windows[hwnd] with { Bounds = bounds };
        }

        public void SetMinimized(IntPtr hwnd, bool isIconic, Rectangle bounds)
        {
            _windows[hwnd] = _windows[hwnd] with { IsIconic = isIconic, Bounds = bounds };
        }

        public void RemoveWindow(IntPtr hwnd) => _windows.Remove(hwnd);

        public IntPtr FindRootWindowAtPoint(Point screenPoint, IntPtr excludeHwnd) =>
            PointLookup?.Invoke(screenPoint, excludeHwnd) ?? IntPtr.Zero;

        public bool IsWindow(IntPtr hwnd) => _windows.ContainsKey(hwnd);
        public bool IsWindowVisible(IntPtr hwnd) => _windows.TryGetValue(hwnd, out var e) && e.IsVisible;
        public bool IsIconic(IntPtr hwnd) => _windows.TryGetValue(hwnd, out var e) && e.IsIconic;
        public bool IsWindowCloaked(IntPtr hwnd) => _windows.TryGetValue(hwnd, out var e) && e.IsCloaked;
        public int GetWindowExStyle(IntPtr hwnd) => _windows.TryGetValue(hwnd, out var e) ? e.ExStyle : 0;

        public bool TryGetWindowRect(IntPtr hwnd, out Rectangle bounds)
        {
            if (_windows.TryGetValue(hwnd, out var e))
            {
                bounds = e.Bounds;
                return true;
            }
            bounds = Rectangle.Empty;
            return false;
        }

        public IntPtr GetWindowAbove(IntPtr hwnd)
        {
            foreach (var pair in ZOrderAbove)
            {
                IntPtr[] aboveList = pair.Value;
                if (hwnd == pair.Key)
                    return aboveList.Length > 0 ? aboveList[0] : IntPtr.Zero;

                for (int i = 0; i < aboveList.Length - 1; i++)
                {
                    if (aboveList[i] == hwnd)
                        return aboveList[i + 1];
                }
            }
            return IntPtr.Zero;
        }

        public bool HasVisibleToolWindowContent(IntPtr hwnd, int exStyle, Rectangle bounds) =>
            _windows.TryGetValue(hwnd, out var e) && e.HasToolContent;

        private sealed record WindowEntry(
            Rectangle Bounds,
            bool IsVisible,
            bool IsIconic,
            bool IsCloaked,
            int ExStyle,
            bool HasToolContent);
    }
}
