using System.Drawing;
using ChGhost.Core.Models;
using ChGhost.Core.Vision;

namespace ChGhost.Tests;

public class OnnxBoardRecognizerTests
{
    [Fact]
    public void MissingModelThrowsFileNotFoundException()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "pieces.onnx");

        Assert.Throws<FileNotFoundException>(() => new OnnxBoardRecognizer(missingPath));
    }

    [Fact]
    public void TryDetectPlayAsBlack_ReturnsFalse_ForWhiteStartingPosition()
    {
        char[,] grid = CreateStartingGrid();

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlack(grid, currentPlayAsBlack: false);

        Assert.Equal(false, detected);
    }

    [Fact]
    public void TryDetectPlayAsBlack_ReturnsTrue_ForBlackStartingPosition()
    {
        char[,] grid = CreateStartingGrid();

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlack(grid, currentPlayAsBlack: true);

        Assert.Equal(true, detected);
    }

    [Fact]
    public void TryDetectPlayAsBlack_ReturnsTrue_WhenWhiteAssumptionIsMisoriented()
    {
        char[,] rotated = Rotate180(CreateStartingGrid());

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlack(rotated, currentPlayAsBlack: false);

        Assert.Equal(true, detected);
    }

    [Fact]
    public void TryDetectPlayAsBlackStrict_MisorientedFlippedFen_ReturnsTrue()
    {
        char[,] grid = CreateGridFromRows(
            "RNBKQBNR",
            "PPP1PPPP",
            "11111111",
            "111P1111",
            "11111111",
            "11111111",
            "pppppppp",
            "rnbkqbnr");

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(grid, currentPlayAsBlack: false);

        Assert.Equal(true, detected);
    }

    [Fact]
    public void TryDetectPlayAsBlackStrict_WhiteStartingPosition_ReturnsFalse()
    {
        char[,] grid = CreateStartingGrid();

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(grid, currentPlayAsBlack: false);

        Assert.Equal(false, detected);
    }

    [Fact]
    public void TryDetectPlayAsBlackStrict_LateEndgame_ReturnsNull()
    {
        char[,] grid = CreateGridFromRows(
            "R1111111",
            "111K1111",
            "11111111",
            "11111111",
            "11111111",
            "11111111",
            "1111k111",
            "1111111r");

        bool? detected = OnnxBoardRecognizer.TryDetectPlayAsBlackStrict(grid, currentPlayAsBlack: false);

        Assert.Null(detected);
    }

    [Fact]
    public void ResolveModelPath_PrefersUniversal64x64_WhenBothModelsExist()
    {
        using var directory = new TemporaryDirectory();
        string modelsDir = Path.Combine(directory.Path, "models");
        Directory.CreateDirectory(modelsDir);
        string tinyPath = Path.Combine(modelsDir, "pieces_48x48_tiny.onnx");
        string universalPath = Path.Combine(modelsDir, "pieces_64x64_universal.onnx");
        File.WriteAllBytes(tinyPath, [0x08, 0x01]);
        File.WriteAllBytes(universalPath, [0x08, 0x01]);

        string resolved = OnnxBoardRecognizer.ResolveModelPath(
            OnnxBoardRecognizer.DefaultModelRelativePath, directory.Path);

        Assert.Equal(universalPath, resolved);
    }

    [Fact]
    public void ResolveModelPath_FallsBackToTiny48x48_WhenOnlyTinyExists()
    {
        using var directory = new TemporaryDirectory();
        string modelsDir = Path.Combine(directory.Path, "models");
        Directory.CreateDirectory(modelsDir);
        string tinyPath = Path.Combine(modelsDir, "pieces_48x48_tiny.onnx");
        File.WriteAllBytes(tinyPath, [0x08, 0x01]);

        string resolved = OnnxBoardRecognizer.ResolveModelPath(
            OnnxBoardRecognizer.DefaultModelRelativePath, directory.Path);

        Assert.Equal(tinyPath, resolved);
    }

    [Fact]
    public void ResolveModelPath_CustomExistingPathWinsOverUniversal()
    {
        using var directory = new TemporaryDirectory();
        string modelsDir = Path.Combine(directory.Path, "models");
        Directory.CreateDirectory(modelsDir);
        string tinyPath = Path.Combine(modelsDir, "pieces_48x48_tiny.onnx");
        string universalPath = Path.Combine(modelsDir, "pieces_64x64_universal.onnx");
        string customPath = Path.Combine(directory.Path, "custom", "my_model.onnx");
        Directory.CreateDirectory(Path.GetDirectoryName(customPath)!);
        File.WriteAllBytes(tinyPath, [0x08, 0x01]);
        File.WriteAllBytes(universalPath, [0x08, 0x01]);
        File.WriteAllBytes(customPath, [0x08, 0x01]);

        string resolved = OnnxBoardRecognizer.ResolveModelPath(customPath, directory.Path);

        Assert.Equal(customPath, resolved);
    }

    [Fact]
    public void ResolveModelPath_BlankConfiguredUsesUniversalThenTiny()
    {
        using var directory = new TemporaryDirectory();
        string modelsDir = Path.Combine(directory.Path, "models");
        Directory.CreateDirectory(modelsDir);
        string tinyPath = Path.Combine(modelsDir, "pieces_48x48_tiny.onnx");
        string universalPath = Path.Combine(modelsDir, "pieces_64x64_universal.onnx");
        File.WriteAllBytes(tinyPath, [0x08, 0x01]);

        string resolvedTinyOnly = OnnxBoardRecognizer.ResolveModelPath("  ", directory.Path);
        Assert.Equal(tinyPath, resolvedTinyOnly);

        File.WriteAllBytes(universalPath, [0x08, 0x01]);
        string resolvedUniversal = OnnxBoardRecognizer.ResolveModelPath(null, directory.Path);
        Assert.Equal(universalPath, resolvedUniversal);
    }

    [Fact]
    public void ResolveModelPath_MissingEverythingReturnsDefaultPath()
    {
        using var directory = new TemporaryDirectory();

        string resolved = OnnxBoardRecognizer.ResolveModelPath(
            OnnxBoardRecognizer.DefaultModelRelativePath, directory.Path);

        Assert.Equal(
            Path.GetFullPath(Path.Combine(directory.Path, "models", "pieces_48x48_tiny.onnx")),
            resolved);
    }

    [Theory]
    [InlineData(48)]
    [InlineData(64)]
    public void ValidateModelMetadata_AcceptsStandardTileSizes(int tileSize)
    {
        OnnxBoardRecognizer.ValidateModelMetadata(
            new[] { -1, 3, tileSize, tileSize }, typeof(float), "input",
            new[] { -1, 13 }, typeof(float), "output",
            out int actualTileSize, out bool fixedBatchOne);

        Assert.Equal(tileSize, actualTileSize);
        Assert.False(fixedBatchOne);
    }

    [Theory]
    [InlineData(0.719, true)]
    [InlineData(0.72, false)]
    [InlineData(0.721, false)]
    public void IsLowConfidence_UsesExclusiveThresholdBoundary(double meanConfidence, bool expectedLow)
    {
        var grid = CreateStartingGrid();
        var result = new ChGhost.Core.Models.BoardRecognitionResult(
            grid, new double[8, 8, 13], new double[8, 8], "fen",
            meanConfidence: meanConfidence, minConfidence: meanConfidence);

        Assert.Equal(expectedLow, OnnxBoardRecognizer.IsLowConfidence(result));
    }

    [Fact]
    public void ValidateModelMetadata_RejectsNonFloatInputElementType()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OnnxBoardRecognizer.ValidateModelMetadata(
                new[] { 1, 3, 64, 64 }, typeof(double), "input",
                new[] { 1, 13 }, typeof(float), "output",
                out _, out _));
    }

    [Fact]
    public void ValidateModelMetadata_RejectsNonFloatOutputElementType()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OnnxBoardRecognizer.ValidateModelMetadata(
                new[] { 1, 3, 64, 64 }, typeof(float), "input",
                new[] { 1, 13 }, typeof(double), "output",
                out _, out _));
    }

    [Fact]
    public void ValidateModelMetadata_RejectsFixedOutputBatchGreaterThanOne()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OnnxBoardRecognizer.ValidateModelMetadata(
                new[] { -1, 3, 64, 64 }, typeof(float), "input",
                new[] { 4, 13 }, typeof(float), "output",
                out _, out _));
    }

    [Fact]
    public void ValidateModelMetadata_OutputBatchOneForcesFixedBatchOne()
    {
        OnnxBoardRecognizer.ValidateModelMetadata(
            new[] { -1, 3, 48, 48 }, typeof(float), "input",
            new[] { 1, 13 }, typeof(float), "output",
            out int tileSize, out bool fixedBatchOne);

        Assert.Equal(48, tileSize);
        Assert.True(fixedBatchOne);
    }

    [Theory]
    [InlineData(257)]
    [InlineData(512)]
    public void ValidateModelMetadata_RejectsTileSizeGreaterThan256(int tileSize)
    {
        Assert.Throws<InvalidOperationException>(() =>
            OnnxBoardRecognizer.ValidateModelMetadata(
                new[] { -1, 3, tileSize, tileSize }, typeof(float), "input",
                new[] { -1, 13 }, typeof(float), "output",
                out _, out _));
    }

    [Fact]
    public void ValidateModelMetadata_AcceptsTileSize256()
    {
        OnnxBoardRecognizer.ValidateModelMetadata(
            new[] { -1, 3, 256, 256 }, typeof(float), "input",
            new[] { -1, 13 }, typeof(float), "output",
            out int tileSize, out bool fixedBatchOne);

        Assert.Equal(256, tileSize);
        Assert.False(fixedBatchOne);
    }

    [Fact]
    public void ComputeConfidenceStats_ComputesExactMeanAndMinAcross64Squares()
    {
        var probs = new double[8, 8, 13];
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
                probs[r, c, 0] = 0.80;
        }
        probs[0, 0, 1] = 0.40;
        probs[0, 0, 0] = 0.40; // max on (0,0) becomes 0.40

        var (mean, min) = OnnxBoardRecognizer.ComputeConfidenceStats(probs);

        Assert.Equal(0.40, min, precision: 6);
        Assert.Equal((63 * 0.80 + 0.40) / 64.0, mean, precision: 6);

        var grid = CreateStartingGrid();
        var lowResult = new ChGhost.Core.Models.BoardRecognitionResult(grid, probs, new double[8, 8], "fen", mean, min);
        Assert.False(OnnxBoardRecognizer.IsLowConfidence(lowResult));

        var veryLow = new ChGhost.Core.Models.BoardRecognitionResult(grid, probs, new double[8, 8], "fen", 0.71, 0.25);
        Assert.True(OnnxBoardRecognizer.IsLowConfidence(veryLow));
    }

    [Fact]
    public void Recognize_IdenticalSourceFrameIsFastPathedWithoutResizeOrInference()
    {
        string? modelPath = FindTinyModel();
        if (modelPath is null)
            return;

        using var recognizer = new OnnxBoardRecognizer(modelPath);
        using Bitmap board = CreateCheckerboardBitmap(512);

        BoardRecognitionResult first = recognizer.Recognize(board, playAsBlack: false);
        Assert.True(recognizer.LastBoardVisible);
        Assert.False(recognizer.LastFrameFastPathed);

        BoardRecognitionResult second = recognizer.Recognize(board, playAsBlack: false);
        Assert.True(recognizer.LastFrameFastPathed);
        Assert.Equal(0, recognizer.LastDirtySquareCount);
        Assert.Equal(first.RawFen, second.RawFen);
        Assert.Equal(first.MeanConfidence, second.MeanConfidence);
    }

    [Fact]
    public void Recognize_ChangedPixelOrSizeOrSideSkipsTheFastPath()
    {
        string? modelPath = FindTinyModel();
        if (modelPath is null)
            return;

        using var recognizer = new OnnxBoardRecognizer(modelPath);
        using Bitmap board = CreateCheckerboardBitmap(512);
        recognizer.Recognize(board, playAsBlack: false);

        // A solid 16x16 block inside one tile -> MAD threshold is exceeded -> at least one dirty tile.
        using (Graphics g = Graphics.FromImage(board))
        using (var brush = new SolidBrush(System.Drawing.Color.FromArgb(255, 0, 0, 255)))
        {
            g.FillRectangle(brush, 4, 4, 16, 16);
        }
        recognizer.Recognize(board, playAsBlack: false);
        Assert.False(recognizer.LastFrameFastPathed);
        Assert.True(recognizer.LastDirtySquareCount > 0);

        // Identical again -> fast path resumes.
        BoardRecognitionResult afterChange = recognizer.Recognize(board, playAsBlack: false);
        Assert.True(recognizer.LastFrameFastPathed);
        Assert.Equal(afterChange.RawFen, recognizer.Recognize(board, playAsBlack: false).RawFen);

        // Changed side -> fast path must not trigger.
        recognizer.Recognize(board, playAsBlack: true);
        Assert.False(recognizer.LastFrameFastPathed);

        // Changed source size -> fast path must not trigger.
        using Bitmap smaller = CreateCheckerboardBitmap(256);
        recognizer.Recognize(smaller, playAsBlack: true);
        Assert.False(recognizer.LastFrameFastPathed);
    }

    [Fact]
    public void Recognize_InvalidateCacheResetsTheFastPath()
    {
        string? modelPath = FindTinyModel();
        if (modelPath is null)
            return;

        using var recognizer = new OnnxBoardRecognizer(modelPath);
        using Bitmap board = CreateCheckerboardBitmap(512);
        recognizer.Recognize(board, playAsBlack: false);

        recognizer.InvalidateCache();
        recognizer.Recognize(board, playAsBlack: false);

        Assert.False(recognizer.LastFrameFastPathed);
    }

    [Fact]
    public void Recognize_SubThresholdChangeOnCleanTilePreservesBaselineUntilCumulativeChangeExceedsThreshold()
    {
        string? modelPath = FindTinyModel();
        if (modelPath is null)
            return;

        using var recognizer = new OnnxBoardRecognizer(modelPath);
        using Bitmap board = CreateCheckerboardBitmap(512);
        BoardRecognitionResult frame0 = recognizer.Recognize(board, playAsBlack: false);

        double conf10 = Enumerable.Range(0, 13).Max(k => frame0.ClassScores[1, 0, k]);
        double conf00 = Enumerable.Range(0, 13).Max(k => frame0.ClassScores[0, 0, k]);

        // Frame 1:
        // - tile (7,7) changes strongly (>= 2.6 MAD) -> triggers dirty update;
        // - dark tile (1,0) changes by 2.0 MAD (60 -> 62, below DirtyTileMadThreshold 2.6);
        // - light tile (0,0) changes by 0.5 MAD (half-tile -1, below UncertainTileMadThreshold 0.8).
        using (Graphics g = Graphics.FromImage(board))
        {
            using var tile77Brush = new SolidBrush(System.Drawing.Color.FromArgb(255, 0, 0, 255));
            g.FillRectangle(tile77Brush, 7 * 64 + 4, 7 * 64 + 4, 32, 32);

            using var subtleDark = new SolidBrush(System.Drawing.Color.FromArgb(62, 62, 62));
            g.FillRectangle(subtleDark, 0, 64, 64, 64);

            using var subtleLight = new SolidBrush(System.Drawing.Color.FromArgb(234, 234, 234));
            g.FillRectangle(subtleLight, 0, 0, 64, 32);
        }
        recognizer.Recognize(board, playAsBlack: false);
        int[] frame1Dirty = recognizer.GetLastDirtyTileIndices();
        Assert.Contains(63, frame1Dirty);
        Assert.True(
            !frame1Dirty.Contains(0),
            $"Expected tile (0,0) to stay clean on 0.5 MAD (conf00={conf00:F3}), dirty=[{string.Join(',', frame1Dirty)}]");
        Assert.True(
            !frame1Dirty.Contains(8),
            $"Expected confident tile (1,0) to stay clean on 2.0 MAD (conf10={conf10:F3}), dirty=[{string.Join(',', frame1Dirty)}]");

        // Frame 2: cumulative shifts push both clean tiles past threshold without touching (7,7):
        // - tile (1,0): 62 -> 64 (cumulative 4.0 MAD >= 2.6);
        // - tile (0,0): half-tile 234 -> 233 (cumulative 1.0 MAD >= 0.8 uncertain threshold, or wait 231 if >= 0.85).
        using (Graphics g = Graphics.FromImage(board))
        {
            using var subtleDark2 = new SolidBrush(System.Drawing.Color.FromArgb(64, 64, 64));
            g.FillRectangle(subtleDark2, 0, 64, 64, 64);

            using var subtleLight2 = new SolidBrush(System.Drawing.Color.FromArgb(229, 229, 229));
            g.FillRectangle(subtleLight2, 0, 0, 64, 64);
        }
        recognizer.Recognize(board, playAsBlack: false);
        int[] frame2Dirty = recognizer.GetLastDirtyTileIndices();
        Assert.Contains(8, frame2Dirty);
        Assert.Contains(0, frame2Dirty);
        Assert.DoesNotContain(63, frame2Dirty);
    }

    private static string? FindTinyModel()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "models", "pieces_48x48_tiny.onnx");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent!;
        }
        return null;
    }

    private static Bitmap CreateCheckerboardBitmap(int size)
    {
        var bitmap = new Bitmap(size, size);
        using Graphics g = Graphics.FromImage(bitmap);
        int tile = size / 8;
        for (int sr = 0; sr < 8; sr++)
        for (int sc = 0; sc < 8; sc++)
        {
            using var brush = new SolidBrush(((sr + sc) & 1) == 0
                ? System.Drawing.Color.FromArgb(235, 235, 235)
                : System.Drawing.Color.FromArgb(60, 60, 60));
            g.FillRectangle(brush, sc * tile, sr * tile, tile, tile);
        }
        return bitmap;
    }

    private static char[,] CreateGridFromRows(params string[] rows)
    {
        Assert.Equal(8, rows.Length);
        var grid = new char[8, 8];
        for (int r = 0; r < 8; r++)
        {
            Assert.Equal(8, rows[r].Length);
            for (int c = 0; c < 8; c++)
                grid[r, c] = rows[r][c];
        }
        return grid;
    }

    private static char[,] CreateStartingGrid()
    {
        const string blackBackRank = "rnbqkbnr";
        const string whiteBackRank = "RNBQKBNR";
        var grid = new char[8, 8];

        for (int c = 0; c < 8; c++)
        {
            grid[0, c] = blackBackRank[c];
            grid[1, c] = 'p';
            grid[6, c] = 'P';
            grid[7, c] = whiteBackRank[c];
        }

        for (int r = 2; r <= 5; r++)
        for (int c = 0; c < 8; c++)
            grid[r, c] = '1';

        return grid;
    }

    private static char[,] Rotate180(char[,] source)
    {
        var result = new char[8, 8];
        for (int r = 0; r < 8; r++)
        for (int c = 0; c < 8; c++)
            result[r, c] = source[7 - r, 7 - c];
        return result;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
