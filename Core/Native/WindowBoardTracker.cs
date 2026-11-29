using System.Drawing;
using ChGhost.Core.Models;

namespace ChGhost.Core.Native;

public interface IWindowQuery
{
    IntPtr FindRootWindowAtPoint(Point screenPoint, IntPtr excludeHwnd);
    bool IsWindow(IntPtr hwnd);
    bool IsWindowVisible(IntPtr hwnd);
    bool IsIconic(IntPtr hwnd);
    bool IsWindowCloaked(IntPtr hwnd);
    int GetWindowExStyle(IntPtr hwnd);
    bool TryGetWindowRect(IntPtr hwnd, out Rectangle bounds);
    IntPtr GetWindowAbove(IntPtr hwnd);
    bool HasVisibleToolWindowContent(IntPtr hwnd, int exStyle, Rectangle bounds);
}

public sealed class Win32WindowQuery : IWindowQuery
{
    public static Win32WindowQuery Instance { get; } = new();

    private Win32WindowQuery() { }

    public IntPtr FindRootWindowAtPoint(Point screenPoint, IntPtr excludeHwnd) =>
        Win32Interop.GetRootWindowAtPoint(screenPoint, excludeHwnd);

    public bool IsWindow(IntPtr hwnd) => Win32Interop.IsWindow(hwnd);
    public bool IsWindowVisible(IntPtr hwnd) => Win32Interop.IsWindowVisible(hwnd);
    public bool IsIconic(IntPtr hwnd) => Win32Interop.IsIconic(hwnd);
    public bool IsWindowCloaked(IntPtr hwnd) => Win32Interop.IsWindowCloaked(hwnd);
    public int GetWindowExStyle(IntPtr hwnd) => Win32Interop.GetWindowLong(hwnd, Win32Interop.GwlExStyle);
    public bool TryGetWindowRect(IntPtr hwnd, out Rectangle bounds) => Win32Interop.TryGetWindowRectangle(hwnd, out bounds);
    public IntPtr GetWindowAbove(IntPtr hwnd) => Win32Interop.GetWindowAbove(hwnd);

    public bool HasVisibleToolWindowContent(IntPtr hwnd, int exStyle, Rectangle bounds)
    {
        if ((exStyle & Win32Interop.WsExToolWindow) == 0)
            return true;
        if ((exStyle & Win32Interop.WsExTransparent) != 0)
            return false;
        if (Win32Interop.IsWindowZeroOpacityLayered(hwnd, exStyle))
            return false;
        if (!Win32Interop.TryGetClientRectangle(hwnd, out Rectangle clientRect) || clientRect.Width <= 0 || clientRect.Height <= 0)
            return false;
        if ((exStyle & Win32Interop.WsExNoActivate) != 0 && !Win32Interop.HasWindowTitle(hwnd))
            return false;
        return true;
    }
}

public readonly record struct BoardRelativeBounds(int OffsetX, int OffsetY, int Width, int Height);

public readonly record struct WindowSyncResult(bool HasBinding, bool BindingLost, bool Moved, BoardRect UpdatedRect);

public sealed class WindowBoardTracker
{
    public const int OcclusionThresholdPercent = 15;
    private const int MaxZOrderSteps = 4096;

    private readonly object _sync = new();
    private readonly IWindowQuery _windowQuery;
    private IntPtr _targetHwnd;
    private BoardRelativeBounds? _relativeBounds;

    // Переиспользуемые буферы проверки перекрытия: скан вызывается каждые 120–450 мс,
    // аллокации List/HashSet на каждый тик — лишний GC-нагруз во время [OCCLUSION].
    // Методы трекера вызываются только из scan-потока UI-диспетчера (без перекрытия вызовов).
    private readonly List<Rectangle> _occludingScratch = new();
    private readonly HashSet<IntPtr> _visitedScratch = new();

    public WindowBoardTracker(IWindowQuery? windowQuery = null)
    {
        _windowQuery = windowQuery ?? Win32WindowQuery.Instance;
    }

    public IntPtr TargetHwnd
    {
        get { lock (_sync) return _targetHwnd; }
    }

    public BoardRelativeBounds? RelativeBounds
    {
        get { lock (_sync) return _relativeBounds; }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _targetHwnd = IntPtr.Zero;
            _relativeBounds = null;
        }
    }

    public bool TryAttachToBoard(BoardRect boardRect, IntPtr overlayHwnd)
    {
        if (!boardRect.IsValid)
        {
            Reset();
            return false;
        }

        Point center = new((boardRect.Left + boardRect.Right) / 2, (boardRect.Top + boardRect.Bottom) / 2);
        IntPtr rootHwnd = _windowQuery.FindRootWindowAtPoint(center, overlayHwnd);
        if (rootHwnd == IntPtr.Zero || rootHwnd == overlayHwnd || !_windowQuery.IsWindow(rootHwnd))
        {
            Reset();
            return false;
        }

        if (!_windowQuery.TryGetWindowRect(rootHwnd, out Rectangle winRect) || winRect.Width <= 0 || winRect.Height <= 0)
        {
            Reset();
            return false;
        }

        var relative = new BoardRelativeBounds(
            boardRect.Left - winRect.Left,
            boardRect.Top - winRect.Top,
            boardRect.Width,
            boardRect.Height);

        lock (_sync)
        {
            _targetHwnd = rootHwnd;
            _relativeBounds = relative;
        }

        return true;
    }

    public WindowSyncResult SyncBoardBounds(BoardRect currentBounds)
    {
        IntPtr hwnd;
        BoardRelativeBounds? relNullable;
        lock (_sync)
        {
            hwnd = _targetHwnd;
            relNullable = _relativeBounds;
        }

        if (hwnd == IntPtr.Zero || relNullable is not { } rel)
            return new WindowSyncResult(HasBinding: false, BindingLost: false, Moved: false, UpdatedRect: currentBounds);

        if (!_windowQuery.IsWindow(hwnd))
        {
            Reset();
            return new WindowSyncResult(HasBinding: false, BindingLost: true, Moved: false, UpdatedRect: currentBounds);
        }

        if (_windowQuery.IsIconic(hwnd) || !_windowQuery.IsWindowVisible(hwnd))
            return new WindowSyncResult(HasBinding: true, BindingLost: false, Moved: false, UpdatedRect: currentBounds);

        if (!_windowQuery.TryGetWindowRect(hwnd, out Rectangle winRect) || winRect.Width <= 0 || winRect.Height <= 0)
            return new WindowSyncResult(HasBinding: true, BindingLost: false, Moved: false, UpdatedRect: currentBounds);

        // Guard against minimized-style offscreen coordinates if DWM transitions before IsIconic flips.
        if (winRect.Left <= -30_000 && winRect.Top <= -30_000)
            return new WindowSyncResult(HasBinding: true, BindingLost: false, Moved: false, UpdatedRect: currentBounds);

        int newLeft = winRect.Left + rel.OffsetX;
        int newTop = winRect.Top + rel.OffsetY;
        var updated = new BoardRect(newLeft, newTop, newLeft + rel.Width, newTop + rel.Height);
        bool moved = updated != currentBounds;

        return new WindowSyncResult(HasBinding: true, BindingLost: false, Moved: moved, UpdatedRect: updated);
    }

    public bool IsTargetWindowVisibleAndNotMinimized()
    {
        IntPtr hwnd;
        lock (_sync)
            hwnd = _targetHwnd;

        return hwnd != IntPtr.Zero
            && _windowQuery.IsWindow(hwnd)
            && _windowQuery.IsWindowVisible(hwnd)
            && !_windowQuery.IsIconic(hwnd);
    }

    public bool IsCurrentTargetOccluded(IntPtr overlayHwnd, BoardRect boardRect)
    {
        IntPtr hwnd;
        lock (_sync)
            hwnd = _targetHwnd;

        return IsRectOccludedByUpperWindows(hwnd, overlayHwnd, boardRect);
    }

    public bool IsRectOccludedByUpperWindows(IntPtr targetHwnd, IntPtr overlayHwnd, BoardRect boardRect)
    {
        if (!boardRect.IsValid || boardRect.Width <= 0 || boardRect.Height <= 0)
            return false;

        if (targetHwnd == IntPtr.Zero || !_windowQuery.IsWindow(targetHwnd))
            return false;

        if (_windowQuery.IsIconic(targetHwnd) || !_windowQuery.IsWindowVisible(targetHwnd))
            return true;

        long boardArea = (long)boardRect.Width * boardRect.Height;
        var boardRectangle = new Rectangle(boardRect.Left, boardRect.Top, boardRect.Width, boardRect.Height);
        _occludingScratch.Clear();
        _visitedScratch.Clear();

        IntPtr cur = _windowQuery.GetWindowAbove(targetHwnd);
        int steps = 0;
        while (cur != IntPtr.Zero && steps++ < MaxZOrderSteps && _visitedScratch.Add(cur))
        {
            if (ShouldCountWindowInOcclusion(cur, overlayHwnd, boardRectangle, out Rectangle overlap))
            {
                long singleArea = (long)overlap.Width * overlap.Height;
                if (singleArea * 100L > boardArea * OcclusionThresholdPercent)
                    return true;
                _occludingScratch.Add(overlap);
            }

            cur = _windowQuery.GetWindowAbove(cur);
        }

        if (_occludingScratch.Count <= 1)
            return false;

        long unionArea = ComputeUnionArea(_occludingScratch);
        return unionArea * 100L > boardArea * OcclusionThresholdPercent;
    }

    private bool ShouldCountWindowInOcclusion(
        IntPtr hwnd,
        IntPtr overlayHwnd,
        Rectangle boardRectangle,
        out Rectangle overlap)
    {
        overlap = Rectangle.Empty;

        if (hwnd == IntPtr.Zero || hwnd == overlayHwnd)
            return false;

        if (!_windowQuery.IsWindowVisible(hwnd) || _windowQuery.IsIconic(hwnd) || _windowQuery.IsWindowCloaked(hwnd))
            return false;

        if (!_windowQuery.TryGetWindowRect(hwnd, out Rectangle bounds) || bounds.Width <= 0 || bounds.Height <= 0)
            return false;

        int exStyle = _windowQuery.GetWindowExStyle(hwnd);
        if ((exStyle & Win32Interop.WsExToolWindow) != 0
            && !_windowQuery.HasVisibleToolWindowContent(hwnd, exStyle, bounds))
            return false;

        overlap = Rectangle.Intersect(boardRectangle, bounds);
        return overlap.Width > 0 && overlap.Height > 0;
    }

    internal static long ComputeUnionArea(IReadOnlyList<Rectangle> rects)
    {
        if (rects.Count == 0)
            return 0;

        var xs = new List<int>(rects.Count * 2);
        for (int i = 0; i < rects.Count; i++)
        {
            xs.Add(rects[i].Left);
            xs.Add(rects[i].Right);
        }
        xs.Sort();

        long area = 0;
        var activeY = new List<(int Top, int Bottom)>(rects.Count);

        for (int i = 0; i < xs.Count - 1; i++)
        {
            int x0 = xs[i];
            int x1 = xs[i + 1];
            int dx = x1 - x0;
            if (dx <= 0)
                continue;

            activeY.Clear();
            for (int r = 0; r < rects.Count; r++)
            {
                Rectangle rect = rects[r];
                if (rect.Left <= x0 && rect.Right >= x1 && rect.Top < rect.Bottom)
                    activeY.Add((rect.Top, rect.Bottom));
            }

            if (activeY.Count == 0)
                continue;

            activeY.Sort((a, b) => a.Top != b.Top ? a.Top.CompareTo(b.Top) : a.Bottom.CompareTo(b.Bottom));

            long coveredY = 0;
            int curStart = activeY[0].Top;
            int curEnd = activeY[0].Bottom;
            for (int j = 1; j < activeY.Count; j++)
            {
                var seg = activeY[j];
                if (seg.Top <= curEnd)
                {
                    if (seg.Bottom > curEnd)
                        curEnd = seg.Bottom;
                }
                else
                {
                    coveredY += curEnd - curStart;
                    curStart = seg.Top;
                    curEnd = seg.Bottom;
                }
            }
            coveredY += curEnd - curStart;
            area += (long)dx * coveredY;
        }

        return area;
    }
}
