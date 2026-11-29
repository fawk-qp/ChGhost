namespace ChGhost;

/// <summary>
/// Состояние отложенного (дебаунсированного) сохранения профиля.
/// Логика вынесена из MainWindow, чтобы флаш при смене профиля (SwitchProfile)
/// и отмену при сбросе калибровки (ResetAllCalibration) можно было покрыть
/// юнит-тестами без DispatcherTimer.
/// </summary>
internal sealed class ProfileSaveDebounce
{
    private bool _pending;

    /// <summary>Запланировано ли сохранение, которое ещё не флешнуто и не отменено.</summary>
    public bool IsPending => _pending;

    /// <summary>Планирует отложенное сохранение (вызывающий код перезапускает таймер дебаунса).</summary>
    public void Schedule() => _pending = true;

    /// <summary>
    /// Забирает запланированное сохранение для немедленного выполнения:
    /// true — ровно один раз до следующего Schedule, повторно false.
    /// </summary>
    public bool TryTakePending()
    {
        if (!_pending)
            return false;
        _pending = false;
        return true;
    }

    /// <summary>Отменяет запланированное сохранение без записи на диск.</summary>
    public void Cancel() => _pending = false;
}
