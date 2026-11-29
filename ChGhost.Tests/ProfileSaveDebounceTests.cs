namespace ChGhost.Tests;

/// <summary>
/// Логика отложенного (дебаунсированного) сохранения профиля, вынесенная
/// из MainWindow: флаш при смене профиля (SwitchProfile) и отмена при
/// сбросе калибровки (ResetAllCalibration) не должны зависеть от
/// DispatcherTimer, чтобы их можно было покрыть юнит-тестами.
/// </summary>
public class ProfileSaveDebounceTests
{
    [Fact]
    public void TryTakePending_ReturnsTrueExactlyOnceAfterSchedule()
    {
        var debounce = new ProfileSaveDebounce();

        // До планирования сохранения нет.
        Assert.False(debounce.IsPending);

        debounce.Schedule();

        // Тик дебаунса / флаш перед сменой профиля: сохранение выполняется
        // ровно один раз; повторный флаш не должен писать второй раз (и тем
        // более в файл уже нового профиля).
        Assert.True(debounce.TryTakePending());
        Assert.False(debounce.TryTakePending());
        Assert.False(debounce.IsPending);
    }

    [Fact]
    public void Cancel_SuppressesPendingSaveSoDebounceTickWritesNothing()
    {
        var debounce = new ProfileSaveDebounce();
        debounce.Schedule();

        // ResetAllCalibration (Alt+5) отменяет отложенное сохранение: иначе
        // тик таймера через 500 мс пересоздал бы только что удалённый
        // board_auto_v13_p{N}.json.
        debounce.Cancel();

        Assert.False(debounce.IsPending);
        Assert.False(debounce.TryTakePending());
    }

    [Fact]
    public void TryTakePending_WithoutSchedule_ReturnsFalse()
    {
        var debounce = new ProfileSaveDebounce();

        // Флаш без запланированного сохранения не должен вызывать запись.
        Assert.False(debounce.TryTakePending());
    }
}
