using ChGhost.Core.Models;

namespace ChGhost.Tests;

public class PathResolutionSafetyTests
{
    [Fact]
    public void ResolveOnnxModelPath_InvalidNulPathFallsBackToDefaultWithoutThrowing()
    {
        using var directory = new TemporaryDirectory();

        var resolved = MainWindow.ResolveOnnxModelPath("bad\0path.onnx", directory.Path);

        Assert.Equal(
            Path.GetFullPath(Path.Combine(directory.Path, "models", "pieces_48x48_tiny.onnx")),
            resolved.Path);
        Assert.True(resolved.UsedFallback);
        Assert.True(resolved.ConfiguredInvalid);
    }

    [Fact]
    public void ResolveOnnxModelPath_TooLongPathFallsBackToDefaultWithoutThrowing()
    {
        using var directory = new TemporaryDirectory();
        string tooLong = new string('a', 40_000);

        var resolved = MainWindow.ResolveOnnxModelPath(tooLong, directory.Path);

        Assert.EndsWith("pieces_48x48_tiny.onnx", resolved.Path);
        Assert.True(resolved.UsedFallback);
        Assert.True(resolved.ConfiguredInvalid);
    }

    [Fact]
    public void ResolveOnnxModelPath_ExistingValidCustomPathStillWins()
    {
        using var directory = new TemporaryDirectory();
        string customPath = Path.Combine(directory.Path, "custom.onnx");
        File.WriteAllBytes(customPath, [0x08, 0x01]);

        var resolved = MainWindow.ResolveOnnxModelPath("custom.onnx", directory.Path);

        Assert.Equal(customPath, resolved.Path);
        Assert.False(resolved.UsedFallback);
        Assert.False(resolved.ConfiguredInvalid);
    }

    [Fact]
    public void ResolveEnginePathSafe_InvalidNulPathFallsBackToDefaultExecutable()
    {
        using var directory = new TemporaryDirectory();

        var resolved = MainWindow.ResolveEnginePathSafe("bad\0stockfish.exe", directory.Path);

        Assert.Equal(Path.Combine(directory.Path, "stockfish.exe"), resolved.Path);
        Assert.True(resolved.UsedFallback);
    }

    [Fact]
    public void ResolveEnginePathSafe_TooLongPathFallsBackToDefaultExecutable()
    {
        using var directory = new TemporaryDirectory();
        string tooLong = new string('a', 40_000);

        var resolved = MainWindow.ResolveEnginePathSafe(tooLong, directory.Path);

        Assert.Equal(Path.Combine(directory.Path, "stockfish.exe"), resolved.Path);
        Assert.True(resolved.UsedFallback);
    }

    [Fact]
    public void ResolveEnginePathSafe_RelativePathResolvesAgainstBaseDirectory()
    {
        using var directory = new TemporaryDirectory();

        var resolved = MainWindow.ResolveEnginePathSafe(@"engines\stockfish.exe", directory.Path);

        Assert.Equal(Path.Combine(directory.Path, "engines", "stockfish.exe"), resolved.Path);
        Assert.False(resolved.UsedFallback);
    }

    [Fact]
    public void ResolveEnginePathSafe_RootedPathIsKeptAsIs()
    {
        using var directory = new TemporaryDirectory();
        string rooted = Path.Combine(directory.Path, "sf.exe");

        var resolved = MainWindow.ResolveEnginePathSafe(rooted, directory.Path);

        Assert.Equal(rooted, resolved.Path);
        Assert.False(resolved.UsedFallback);
    }

    [Fact]
    public void AppSettingsNormalize_ReplacesNulPathsByDefaultValues()
    {
        AppSettings settings = AppSettings.CreateDefaults();
        settings.OnnxModelPath = "bad\0model.onnx";
        settings.EngineExecutablePath = "bad\0stockfish.exe";

        settings.Normalize();

        Assert.Equal("models/pieces_48x48_tiny.onnx", settings.OnnxModelPath);
        Assert.Equal("stockfish.exe", settings.EngineExecutablePath);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
