using ChGhost.Core.Models;

namespace ChGhost.Tests;

/// <summary>
/// Решение из LoadConfig: полностью нулевые координаты в SavedConfig — это
/// пустой профиль, а не реальная калибровка с углом (0,0). Такие конфиги не
/// должны подменять отсутствующие углы и блокировать legacy-миграцию
/// board_auto_v12.json.
/// </summary>
public class ProfileCornerCalibrationTests
{
    [Fact]
    public void AllZeroCoordinates_AreNotCalibratedCorners()
    {
        var emptyProfile = new SavedConfig
        {
            TopLeftX = 0,
            TopLeftY = 0,
            BottomRightX = 0,
            BottomRightY = 0
        };

        Assert.False(MainWindow.HasCalibratedCorners(emptyProfile));
    }

    [Fact]
    public void RealBoardCoordinates_AreCalibratedCorners()
    {
        var fullCalibration = new SavedConfig
        {
            TopLeftX = 12,
            TopLeftY = 34,
            BottomRightX = 650,
            BottomRightY = 672
        };
        Assert.True(MainWindow.HasCalibratedCorners(fullCalibration));

        // Реальная доска может начинаться и в левом верхнем углу экрана (0,0):
        // такой профиль отличается от пустого ненулевым нижним правым углом.
        var topLeftAtScreenOrigin = new SavedConfig
        {
            TopLeftX = 0,
            TopLeftY = 0,
            BottomRightX = 512,
            BottomRightY = 512
        };
        Assert.True(MainWindow.HasCalibratedCorners(topLeftAtScreenOrigin));

        var bottomRightOnly = new SavedConfig
        {
            TopLeftX = 0,
            TopLeftY = 0,
            BottomRightX = 900,
            BottomRightY = 901
        };
        Assert.True(MainWindow.HasCalibratedCorners(bottomRightOnly));
    }
}
