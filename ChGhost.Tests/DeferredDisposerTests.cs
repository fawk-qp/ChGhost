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
