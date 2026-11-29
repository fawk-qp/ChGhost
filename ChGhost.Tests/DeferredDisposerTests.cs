using ChGhost.Core.Contracts;
using ChGhost.Core.Vision;

namespace ChGhost.Tests;

public class DeferredDisposerTests
{
    [Fact]
    public async Task RetiredResourceIsDisposedOnlyAfterPendingWorkCompletes()
    {
        var disposable = new FakeDisposable();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(disposable);
        Task drain = disposer.DisposeRetiredWhenIdleAsync(() => pending.Task);

        Assert.False(disposable.IsDisposed);

        pending.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(disposable.IsDisposed);
    }

    [Fact]
    public async Task RetiredResourceIsKeptWhenPendingWorkExceedsIdleTimeout()
    {
        var disposable = new FakeDisposable();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromMilliseconds(100));

        disposer.Retire(disposable);

        await disposer.DisposeRetiredWhenIdleAsync(() => pending.Task).WaitAsync(TimeSpan.FromSeconds(5));

        // Timeout: the retired resource stays alive until an explicit shutdown.
        Assert.False(disposable.IsDisposed);

        disposer.DisposeAll();
        Assert.True(disposable.IsDisposed);
    }

    [Fact]
    public async Task AlreadyCompletedPendingWorkDisposesImmediately()
    {
        var disposable = new FakeDisposable();
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(disposable);
        await disposer.DisposeRetiredWhenIdleAsync(() => Task.CompletedTask);

        Assert.True(disposable.IsDisposed);
    }

    [Fact]
    public async Task NothingHappensWhenNoResourceIsRetired()
    {
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        Task drain = disposer.DisposeRetiredWhenIdleAsync(() => new TaskCompletionSource().Task);

        await drain.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ResourceRetiredDuringActiveDrainIsDisposedWithinTheSameDrain()
    {
        var first = new FakeDisposable();
        var second = new FakeDisposable();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(first);
        Task firstDrain = disposer.DisposeRetiredWhenIdleAsync(() => pending.Task);

        disposer.Retire(second); // arrives while the first drain is waiting

        pending.SetResult();
        await firstDrain.WaitAsync(TimeSpan.FromSeconds(5));

        // The drain loop must pick up resources retired mid-drain without a second call.
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
    }

    [Fact]
    public void DisposeAllDisposesEverythingImmediately()
    {
        var first = new FakeDisposable();
        var second = new FakeDisposable();
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(first);
        disposer.Retire(second);
        disposer.DisposeAll();

        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
    }

    [Fact]
    public async Task DisposeFailureOfOneResourceDoesNotBlockTheOthers()
    {
        var throwing = new FakeDisposable(throwOnDispose: true);
        var healthy = new FakeDisposable();
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(throwing);
        disposer.Retire(healthy);

        Task drain = disposer.DisposeRetiredWhenIdleAsync(() => Task.CompletedTask);
        await drain.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(throwing.IsDisposed);
        Assert.True(healthy.IsDisposed);
    }

    [Fact]
    public async Task RetireWithNoPendingWorkNeverBlocksTheCaller()
    {
        var disposable = new FakeDisposable();
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));

        disposer.Retire(disposable);

        Task drain = disposer.DisposeRetiredWhenIdleAsync(() => null);
        await drain.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(disposable.IsDisposed);
    }

    [Fact]
    public async Task RetireDuringDrainWaitsForTheFreshPendingWorkOfItsOwnBatch()
    {
        var first = new FakeDisposable();
        var second = new FakeDisposable();
        var firstWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWorkQueried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int providerCalls = 0;

        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));
        Func<Task?> provider = () =>
        {
            int call = Interlocked.Increment(ref providerCalls);
            if (call == 1)
                return firstWork.Task;
            secondWorkQueried.TrySetResult();
            return secondWork.Task;
        };

        disposer.Retire(first);
        Task drain = disposer.DisposeRetiredWhenIdleAsync(provider);
        disposer.Retire(second); // lands while the drain waits on the first batch

        firstWork.SetResult();
        await secondWorkQueried.Task.WaitAsync(TimeSpan.FromSeconds(5)); // second batch taken, provider re-queried

        Assert.True(first.IsDisposed);
        Assert.False(second.IsDisposed); // must wait for the SECOND batch's own pending work

        secondWork.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(second.IsDisposed);
    }

    [Fact]
    public async Task TimeoutRequeuesWithoutDisposingAndAutoReDrainsWhenDelayedWorkCompletes()
    {
        var disposable = new FakeDisposable();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromMilliseconds(100), logger: logger);

        disposer.Retire(disposable);
        await disposer.DisposeRetiredWhenIdleAsync(() => pending.Task).WaitAsync(TimeSpan.FromSeconds(5));

        // Timeout: no premature dispose, batch requeued, warning logged.
        Assert.False(disposable.IsDisposed);
        Assert.Equal(1, disposer.RetiredCount);
        Assert.NotEmpty(logger.Warnings);

        // Delayed work completes -> the scheduled continuation re-drains automatically, no new Retire.
        pending.SetResult();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!disposable.IsDisposed && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(25);

        Assert.True(disposable.IsDisposed, "The re-drain continuation must dispose the requeued resource.");
    }

    [Fact]
    public async Task ConcurrentRetiresAtTheQueueBoundaryAreNotLost()
    {
        var disposer = new DeferredDisposer<FakeDisposable>(TimeSpan.FromSeconds(30));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var items = new List<FakeDisposable>();

        disposer.Retire(new FakeDisposable());
        Task drain = disposer.DisposeRetiredWhenIdleAsync(() => pending.Task);

        var retireAll = Task.Run(() =>
        {
            for (int i = 0; i < 256; i++)
            {
                var item = new FakeDisposable();
                lock (items) items.Add(item);
                disposer.Retire(item);
            }
        });
        await retireAll.WaitAsync(TimeSpan.FromSeconds(5));

        pending.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(10));

        lock (items)
        {
            int lost = items.Count(item => !item.IsDisposed);
            Assert.True(lost == 0, $"Lost {lost} retired resource(s) at the queue boundary.");
        }
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<string> Warnings { get; } = new();

        public void Info(string message) { }
        public void Warn(string message)
        {
            lock (Warnings) Warnings.Add(message);
        }
        public void Error(string message, Exception? ex = null) { }
    }

    private sealed class FakeDisposable : IDisposable
    {
        private readonly bool _throwOnDispose;

        public FakeDisposable(bool throwOnDispose = false)
        {
            _throwOnDispose = throwOnDispose;
        }

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (_throwOnDispose)
                throw new InvalidOperationException("Dispose failed.");
            IsDisposed = true;
        }
    }
}
