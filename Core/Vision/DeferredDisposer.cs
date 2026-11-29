using ChGhost.Core.Contracts;

namespace ChGhost.Core.Vision;

/// <summary>
/// Потокобезопасный отложенный освобождатель ресурсов (например, ONNX-распознавателей).
/// Старый ресурс уходит в «отставку» немедленно, но физически освобождается только
/// после завершения активных in-flight задач (или по явному <see cref="DisposeAll"/> при shutdown),
/// чтобы конкурирующие задачи, удерживающие snapshot ссылки, не получили <see cref="ObjectDisposedException"/>.
/// Никогда не блокирует вызывающий поток: ожидание idle-задач ограничено таймаутом через <c>Task.WhenAny</c>,
/// а при таймауте повторный drain планируется автоматически (continuation на задержавшейся задаче).
/// </summary>
public sealed class DeferredDisposer<T> where T : class, IDisposable
{
    private readonly object _sync = new();
    private readonly List<T> _retired = new();
    private readonly TimeSpan _idleWaitTimeout;
    private readonly Action<T> _dispose;
    private readonly IAppLogger? _logger;
    private bool _draining;
    private bool _disposed;

    /// <param name="idleWaitTimeout">Сколько ждать завершения in-flight задач, прежде чем запланировать автоматический повторный drain.</param>
    /// <param name="dispose">Делегат освобождения; исключения одного ресурса не должны прерывать остальные.</param>
    /// <param name="logger">Логгер предупреждений (таймаут drain, ошибка освобождения).</param>
    public DeferredDisposer(TimeSpan idleWaitTimeout, Action<T>? dispose = null, IAppLogger? logger = null)
    {
        if (idleWaitTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleWaitTimeout));
        _idleWaitTimeout = idleWaitTimeout;
        _dispose = dispose ?? (static resource => resource.Dispose());
        _logger = logger;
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
            // После DisposeAll (shutdown) никаких in-flight задач не остаётся —
            // освобождаем немедленно, иначе ресурс остался бы без drain-а навсегда.
            if (_disposed)
            {
                DisposeOne(resource);
                return;
            }

            _retired.Add(resource);
        }
    }

    /// <summary>
    /// Асинхронно освобождает все отставшие ресурсы, когда указанные in-flight задачи завершатся.
    /// Единый цикл: на каждой итерации батч извлекается из очереди под <c>_sync</c>
    /// (проверка пустой очереди и сброс <c>_draining</c> атомарны в одном lock — это закрывает
    /// гонку потерянного wakeup), затем <paramref name="pendingWorkProvider"/> опрашивается
    /// ЗАНОВО уже после извлечения батча, чтобы захватить все актуальные задачи, стартовавшие
    /// до вызова <see cref="Retire"/> этих элементов. Если задачи не успели завершиться за
    /// таймаут, батч возвращается в очередь, и повторный drain планируется автоматически
    /// (continuation на задержавшейся задаче), не дожидаясь следующего Retire или shutdown.
    /// </summary>
    public async Task DisposeRetiredWhenIdleAsync(Func<Task?>? pendingWorkProvider)
    {
        lock (_sync)
        {
            if (_disposed || _retired.Count == 0 || _draining)
                return;
            _draining = true;
        }

        try
        {
            while (true)
            {
                T[] snapshot;
                lock (_sync)
                {
                    if (_retired.Count == 0)
                    {
                        // Гонка потерянного wakeup закрыта: проверка пустой очереди и сброс
                        // гейта происходят атомарно внутри одного lock.
                        _draining = false;
                        return;
                    }

                    snapshot = _retired.ToArray();
                    _retired.Clear();
                }

                // Повторный опрос in-flight задач ПОСЛЕ извлечения батча: захватывает
                // задачи, которые могли стартовать до Retire(...) этих элементов.
                Task? pending = pendingWorkProvider?.Invoke();
                if (pending is { IsCompleted: false })
                {
                    using var waitTimeout = new CancellationTokenSource(_idleWaitTimeout);
                    Task completed = await Task.WhenAny(pending, Task.Delay(_idleWaitTimeout, waitTimeout.Token))
                        .ConfigureAwait(false);

                    if (completed != pending)
                    {
                        // Таймаут: НЕ диспозим преждевременно — возвращаем батч в очередь и
                        // сбрасываем гейт под тем же lock, затем планируем автоматический
                        // повторный drain на завершение задержавшейся задачи.
                        lock (_sync)
                        {
                            _retired.InsertRange(0, snapshot);
                            _draining = false;
                        }

                        _logger?.Warn(
                            $"Deferred disposal of {snapshot.Length} retired resource(s) timed out after {_idleWaitTimeout.TotalSeconds:F0}s; pending work still running. An automatic re-drain is scheduled.");

                        ScheduleReDrain(pending, pendingWorkProvider);
                        return;
                    }
                }

                foreach (T resource in snapshot)
                    DisposeOne(resource);
                // Следующая итерация: очередь снова проверяется под _sync.
            }
        }
        catch
        {
            lock (_sync)
            {
                // Гейт всё ещё наш: конкурентный drain не мог стартовать, пока он поднят.
                if (_draining)
                    _draining = false;
            }

            throw;
        }
    }

    /// <summary>Немедленно освобождает все отставшие ресурсы (путь shutdown).
    /// После этого continuation-ы авто-re-drain безопасно ничего не делают.</summary>
    public void DisposeAll()
    {
        T[] snapshot;
        lock (_sync)
        {
            _disposed = true;
            snapshot = _retired.ToArray();
            _retired.Clear();
        }

        foreach (T resource in snapshot)
            DisposeOne(resource);
    }

    private void ScheduleReDrain(Task delayedWork, Func<Task?>? pendingWorkProvider)
    {
        delayedWork.ContinueWith(
            _ =>
            {
                try
                {
                    lock (_sync)
                    {
                        if (_disposed || _retired.Count == 0)
                            return;
                    }

                    _ = RunDrainSafelyAsync(pendingWorkProvider);
                }
                catch
                {
                    // Continuation авто-re-drain не должен порождать необработанных
                    // исключений (безопасность пути shutdown).
                }
            },
            TaskScheduler.Default);
    }

    private async Task RunDrainSafelyAsync(Func<Task?>? pendingWorkProvider)
    {
        try
        {
            await DisposeRetiredWhenIdleAsync(pendingWorkProvider).ConfigureAwait(false);
        }
        catch
        {
            // Автоматический re-drain выполняется без наблюдателя — исключения глотаются.
        }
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
