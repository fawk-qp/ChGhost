using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ChGhost.Core.Models;
using ChGhost.Core.Tracking;

namespace ChGhost.Core.Vision;

public enum BoardFrameCheckOutcome
{
    RunRecognizer,
    SkipStaticConfirmed,
    ReusePending
}

public readonly record struct BoardFrameCheckResult(
    BoardFrameCheckOutcome Outcome,
    BoardRecognitionResult? ReusedResult);

/// <summary>
/// Fast pre-ONNX pixel change detector over a compact interior 4x4 grid per board square
/// (1,024 RGB samples). Skips resize and neural inference on static confirmed boards and
/// optionally reuses high-confidence pending frames across identical debounce ticks.
/// </summary>
public sealed class BoardFrameChangeDetector
{
    private const int SamplesPerAxisPerSquare = 4;
    private const int TotalSamplePoints = 64 * SamplesPerAxisPerSquare * SamplesPerAxisPerSquare;
    private const int ChannelsPerSample = 3;
    private const int SampleByteLength = TotalSamplePoints * ChannelsPerSample;
    private const int ChannelsPerSquare = SamplesPerAxisPerSquare * SamplesPerAxisPerSquare * ChannelsPerSample;

    // Conservative tolerance for minor video/stream compression jitter on static boards.
    private const int MaxNoiseChannelDelta = 4;
    private const int MaxNoiseSquareDiffSum = 28; // ~0.58 MAD across 48 channels per square.

    private readonly byte[] _currentSample = new byte[SampleByteLength];
    private readonly byte[] _confirmedSample = new byte[SampleByteLength];
    private readonly byte[] _pendingSample = new byte[SampleByteLength];
    private byte[] _rowScratch = Array.Empty<byte>();

    private bool _hasCurrentSample;
    private int _currentWidth;
    private int _currentHeight;
    private PixelFormat _currentFormat;
    private bool _currentPlayAsBlack;

    private bool _hasConfirmedBaseline;
    private int _confirmedWidth;
    private int _confirmedHeight;
    private PixelFormat _confirmedFormat;
    private bool _confirmedPlayAsBlack;
    private BoardRecognitionResult? _confirmedResult;

    private bool _hasPendingBaseline;
    private int _pendingWidth;
    private int _pendingHeight;
    private PixelFormat _pendingFormat;
    private bool _pendingPlayAsBlack;
    private BoardRecognitionResult? _pendingResult;

    /// <summary>Resets both confirmed and pending baselines.</summary>
    public void Reset()
    {
        _hasCurrentSample = false;
        ResetConfirmed();
        ResetPending();
    }

    /// <summary>Clears only the confirmed baseline so the next frame must run recognition.</summary>
    public void ResetConfirmed()
    {
        _hasConfirmedBaseline = false;
        _confirmedResult = null;
    }

    /// <summary>Clears any cached pending debounce sample without dropping the confirmed baseline.</summary>
    public void ResetPending()
    {
        _hasPendingBaseline = false;
        _pendingResult = null;
    }

    /// <summary>
    /// Samples the board bitmap and determines whether recognition can be skipped or reused.
    /// </summary>
    public BoardFrameCheckResult Inspect(
        Bitmap board,
        bool playAsBlack,
        bool hasPendingTransition,
        bool forceRecognize)
    {
        ArgumentNullException.ThrowIfNull(board);

        if (!TryCaptureSample(board, playAsBlack))
        {
            _hasCurrentSample = false;
            return new BoardFrameCheckResult(BoardFrameCheckOutcome.RunRecognizer, null);
        }

        _hasCurrentSample = true;

        if (forceRecognize)
            return new BoardFrameCheckResult(BoardFrameCheckOutcome.RunRecognizer, null);

        if (!hasPendingTransition
            && _hasConfirmedBaseline
            && _confirmedResult is not null
            && MatchesMetadata(_confirmedWidth, _confirmedHeight, _confirmedFormat, _confirmedPlayAsBlack)
            && IsWithinNoiseThreshold(_currentSample, _confirmedSample))
        {
            return new BoardFrameCheckResult(BoardFrameCheckOutcome.SkipStaticConfirmed, _confirmedResult);
        }

        if (hasPendingTransition
            && _hasPendingBaseline
            && _pendingResult is not null
            && MatchesMetadata(_pendingWidth, _pendingHeight, _pendingFormat, _pendingPlayAsBlack)
            && IsWithinNoiseThreshold(_currentSample, _pendingSample))
        {
            return new BoardFrameCheckResult(BoardFrameCheckOutcome.ReusePending, _pendingResult);
        }

        return new BoardFrameCheckResult(BoardFrameCheckOutcome.RunRecognizer, null);
    }

    /// <summary>
    /// Records the last inspected frame as the confirmed static baseline only when the board
    /// is visible with sufficient confidence.
    /// </summary>
    public void CommitConfirmedFrame(
        BoardRecognitionResult result,
        bool boardVisible,
        double minConfidenceThreshold = ScanStabilityGuard.DefaultMinConfidenceThreshold)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!boardVisible || !_hasCurrentSample || result.MeanConfidence < minConfidenceThreshold)
        {
            ResetConfirmed();
            return;
        }

        Buffer.BlockCopy(_currentSample, 0, _confirmedSample, 0, SampleByteLength);
        _confirmedWidth = _currentWidth;
        _confirmedHeight = _currentHeight;
        _confirmedFormat = _currentFormat;
        _confirmedPlayAsBlack = _currentPlayAsBlack;
        _confirmedResult = result;
        _hasConfirmedBaseline = true;
        ResetPending();
    }

    /// <summary>
    /// Records the last inspected frame as a reusable pending debounce sample only when the board
    /// is visible and both mean and min confidences are crisp.
    /// </summary>
    public void CommitPendingFrame(BoardRecognitionResult result, bool boardVisible)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!boardVisible
            || !_hasCurrentSample
            || result.MeanConfidence < GameStateTracker.UncertainTransitionMeanConfidence
            || result.MinConfidence < GameStateTracker.UncertainTransitionMinConfidence)
        {
            ResetPending();
            return;
        }

        Buffer.BlockCopy(_currentSample, 0, _pendingSample, 0, SampleByteLength);
        _pendingWidth = _currentWidth;
        _pendingHeight = _currentHeight;
        _pendingFormat = _currentFormat;
        _pendingPlayAsBlack = _currentPlayAsBlack;
        _pendingResult = result;
        _hasPendingBaseline = true;
    }

    private bool MatchesMetadata(int width, int height, PixelFormat format, bool playAsBlack) =>
        _currentWidth == width
        && _currentHeight == height
        && _currentFormat == format
        && _currentPlayAsBlack == playAsBlack;

    private bool TryCaptureSample(Bitmap board, bool playAsBlack)
    {
        int width = board.Width;
        int height = board.Height;
        if (width < 16 || height < 16)
            return false;

        PixelFormat format = board.PixelFormat;
        int bytesPerPixel = format switch
        {
            PixelFormat.Format24bppRgb => 3,
            PixelFormat.Format32bppRgb => 4,
            PixelFormat.Format32bppArgb => 4,
            PixelFormat.Format32bppPArgb => 4,
            _ => 0
        };
        if (bytesPerPixel == 0)
            return false;

        int rowBytes = width * bytesPerPixel;
        if (_rowScratch.Length < rowBytes)
            _rowScratch = new byte[rowBytes];

        BitmapData bmpData = board.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            format);
        try
        {
            IntPtr scan0 = bmpData.Scan0;
            int stride = bmpData.Stride;
            if (Math.Abs(stride) < rowBytes)
                return false;

            for (int sr = 0; sr < 8; sr++)
            {
                for (int sy = 0; sy < SamplesPerAxisPerSquare; sy++)
                {
                    int y = Math.Clamp((int)((sr + 0.18 + sy * 0.21) * height / 8.0), 0, height - 1);
                    Marshal.Copy(IntPtr.Add(scan0, y * stride), _rowScratch, 0, rowBytes);

                    for (int sc = 0; sc < 8; sc++)
                    {
                        int squareBase = ((sr << 3) | sc) * ChannelsPerSquare + (sy * SamplesPerAxisPerSquare * ChannelsPerSample);
                        for (int sx = 0; sx < SamplesPerAxisPerSquare; sx++)
                        {
                            int x = Math.Clamp((int)((sc + 0.18 + sx * 0.21) * width / 8.0), 0, width - 1);
                            int srcIdx = x * bytesPerPixel;
                            int dst = squareBase + sx * ChannelsPerSample;
                            _currentSample[dst] = _rowScratch[srcIdx];
                            _currentSample[dst + 1] = _rowScratch[srcIdx + 1];
                            _currentSample[dst + 2] = _rowScratch[srcIdx + 2];
                        }
                    }
                }
            }

            _currentWidth = width;
            _currentHeight = height;
            _currentFormat = format;
            _currentPlayAsBlack = playAsBlack;
            return true;
        }
        finally
        {
            board.UnlockBits(bmpData);
        }
    }

    private static bool IsWithinNoiseThreshold(byte[] current, byte[] baseline)
    {
        for (int sq = 0; sq < 64; sq++)
        {
            int offset = sq * ChannelsPerSquare;
            int squareDiff = 0;
            for (int i = 0; i < ChannelsPerSquare; i++)
            {
                int delta = Math.Abs(current[offset + i] - baseline[offset + i]);
                if (delta > MaxNoiseChannelDelta)
                    return false;
                squareDiff += delta;
            }

            if (squareDiff > MaxNoiseSquareDiffSum)
                return false;
        }

        return true;
    }
}
