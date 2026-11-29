namespace ChGhost.Core.Vision;

/// <summary>
/// Потокобезопасный отложенный освобождатель ресурсов (например, ONNX-распознавателей).
/// Старый ресурс уходит в «отставку» немедленно, но физически освобождается только
/// после завершения активных in-flight задач (или по явному <see cref="DisposeAll"/> при shutdown),
/// чтобы конкурирующие задачи, удерживающие snapshot ссылки, не получили <see cref="ObjectDisposedException"/>.
/// Никогда не блокирует вызывающий поток: ожидание idle-задачи ограничено таймаутом через <c>Task.WhenAny</c>.
/// </summary>
public sealed class DeferredDisposer<T> where T : class, IDisposable
{
    private readonly object _sync = new();
    private readonly List<T> _retired = new();
    private readonly TimeSpan _idleWaitTimeout;
    private readonly Action<T> _dispose;
    private bool _draining;

    /// <param name="idleWaitTimeout">Сколько ждать завершения in-flight задач, прежде чем оставить ресурс до shutdown.</param>
    /// <param name="dispose">Делегат освобождения; исключения одного ресурса не должны прерывать остальные.</param>
    public DeferredDisposer(TimeSpan idleWaitTimeout, Action<T>? dispose = null)
    {
        if (idleWaitTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleWaitTimeout));
        _idleWaitTimeout = idleWaitTimeout;
        _dispose = dispose ?? (static resource => resource.Dispose());
    }

    /// <summary>Число ресурсов, ожидающих освобождения (для диагностики и тестов).</summary>
    public int RetiredCount
    {
        get { lock (_sync) return _retired.Count; }
    }

    /// <summary>
    /// Переводит ресурс в отставку: он больше не используется новым кодом,
    /// но будет освобождён только когда завершатся in-flight задачи.
    /// </summary>
    public void Retire(T resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_sync)
        {
            _retired.Add(resource);
        }
    }

    /// <summary>
    /// Асинхронно освобождает все отставшие ресурсы, когда указанные in-flight задачи завершатся.
    /// Возвращает завершённую задачу, если отставших ресурсов нет. Если задачи не успели
    /// завершиться за таймаут, ресурсы возвращаются в очередь до следующего вызова или
    /// <see cref="DisposeAll"/>. Параллельные вызовы не создают гонок: активный drain
    /// одинарный (single-flight) и подхватывает ресурсы, отставшие во время его работы.
    /// </summary>
    public async Task DisposeRetiredWhenIdleAsync(Func<Task?>? pendingWorkProvider)
    {
        T[] snapshot;
        lock (_sync)
        {
            if (_retired.Count == 0 || _draining)
                return;
            _draining = true;
            snapshot = _retired.ToArray();
            _retired.Clear();
        }

        try
        {
            Task? pending = pendingWorkProvider?.Invoke();
            if (pending is not null && !pending.IsCompleted)
            {
                using var waitTimeout = new CancellationTokenSource(_idleWaitTimeout);
                Task completed = await Task.WhenAny(pending, Task.Delay(_idleWaitTimeout, waitTimeout.Token)).ConfigureAwait(false);
                if (completed != pending)
                {
                    // In-flight задачи не успели завершиться за таймаут: ресурсы возвращаются
                    // в очередь отставки и будут освобождены следующим drain или DisposeAll (shutdown).
                    lock (_sync)
                    {
                        _retired.InsertRange(0, snapshot);
                    }
                    return;
                }
            }

            foreach (T resource in snapshot)
                DisposeOne(resource);

            // Цикл: подхватываем ресурсы, отставшие ПОКА этот drain ждал/освобождал.
            while (true)
            {
                T[] lateSnapshot;
                lock (_sync)
                {
                    if (_retired.Count == 0)
                        return;
                    lateSnapshot = _retired.ToArray();
                    _retired.Clear();
                }

                foreach (T resource in lateSnapshot)
                    DisposeOne(resource);
            }
        }
        finally
        {
            lock (_sync)
            {
                _draining = false;
            }
        }
    }

    /// <summary>Немедленно освобождает все отставшие ресурсы (путь shutdown).</summary>
    public void DisposeAll()
    {
        T[] snapshot;
        lock (_sync)
        {
            snapshot = _retired.ToArray();
            _retired.Clear();
        }

        foreach (T resource in snapshot)
            DisposeOne(resource);
    }

    private void DisposeOne(T resource)
    {
        try
        {
            _dispose(resource);
        }
        catch
        {
            // Освобождение не должно ронять shutdown-путь; делегат освобождения
            // отвечает за собственное логирование.
        }
    }
}
