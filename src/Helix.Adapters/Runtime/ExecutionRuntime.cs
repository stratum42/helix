using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Runtime;

/// <summary>Per-invocation scheduler for CPU work, vision requests, and page memory.</summary>
public sealed class ExecutionRuntime : IDisposable
{
    private readonly SemaphoreSlim _cpu;
    private readonly SemaphoreSlim _vision;
    private readonly SemaphoreSlim _pages;
    private readonly CancellationTokenSource _cancellation;
    private readonly Action<ExecutionTrace>? _trace;
    private readonly object _memoryGate = new();
    private readonly LinkedList<MemoryWaiter> _memoryWaiters = [];
    private long _memoryUsed;
    private int _activeCpu;
    private Exception? _failure;
    private bool _disposed;
    private int _callbackFailures;

    public int CallbackFailures => Volatile.Read(ref _callbackFailures);

    private sealed record MemoryWaiter(long Bytes, TaskCompletionSource Completion);

    public ExecutionRuntime(int parallelism, long memoryBudget, CancellationToken cancellationToken, Action<ExecutionTrace>? trace = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryBudget, 1);
        Parallelism = parallelism;
        MemoryBudget = memoryBudget;
        _cpu = new SemaphoreSlim(parallelism, parallelism);
        _vision = new SemaphoreSlim(parallelism, parallelism);
        _pages = new SemaphoreSlim(parallelism, parallelism);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _trace = trace;
        Buffers = new BufferPool(Math.Min(memoryBudget / 8, 128L * 1024 * 1024));
        Kernels = Imaging.PixelKernels.Select();
    }

    public int Parallelism { get; }
    public long MemoryBudget { get; }
    public BufferPool Buffers { get; }
    public Imaging.IPixelKernels Kernels { get; }
    public CancellationToken Token => _cancellation.Token;
    public Exception? Failure => Volatile.Read(ref _failure);

    public void Fail(Exception exception)
    {
        if (exception is OperationCanceledException && _cancellation.IsCancellationRequested)
            return;
        Interlocked.CompareExchange(ref _failure, exception, null);
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<T> CpuAsync<T>(string stage, int page, Func<CancellationToken, T> work)
    {
        var queued = Stopwatch.GetTimestamp();
        await _cpu.WaitAsync(Token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await Task.Run(() =>
            {
                Interlocked.Increment(ref _activeCpu);
                try
                {
                    Token.ThrowIfCancellationRequested();
                    return work(Token);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeCpu);
                }
            }, Token).ConfigureAwait(false);
        }
        finally
        {
            _cpu.Release();
            Trace(stage, page, queued, started);
        }
    }

    public Task CpuAsync(string stage, int page, Action<CancellationToken> work) =>
        CpuAsync(stage, page, token => { work(token); return true; });

    public async Task<T> CpuTaskAsync<T>(string stage, int page, Func<CancellationToken, Task<T>> work)
    {
        var queued = Stopwatch.GetTimestamp();
        await _cpu.WaitAsync(Token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        try
        {
            Interlocked.Increment(ref _activeCpu);
            try
            {
                Token.ThrowIfCancellationRequested();
                return await work(Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeCpu);
            }
        }
        finally
        {
            _cpu.Release();
            Trace(stage, page, queued, started);
        }
    }

    public async Task<T> VisionAsync<T>(string stage, int page, Func<CancellationToken, Task<T>> work)
    {
        var queued = Stopwatch.GetTimestamp();
        await _vision.WaitAsync(Token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await work(Token).ConfigureAwait(false);
        }
        finally
        {
            _vision.Release();
            Trace(stage, page, queued, started);
        }
    }

    /// <summary>
    /// Partitions rows across available CPU workers. The calling thread already owns a CPU permit;
    /// additional workers are started only when a permit is immediately available.
    /// </summary>
    public void ForRows(int width, int height, CancellationToken cancellationToken, Action<int, int> body)
    {
        const int minimumPixelsPerPartition = 64 * 1024;
        var desired = Math.Min(Parallelism, Math.Max(1, (int)((long)width * height / minimumPixelsPerPartition)));
        desired = Math.Min(desired, Math.Max(1, height));
        if (desired == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            body(0, height);
            return;
        }

        var workers = 1;
        while (workers < desired && _cpu.Wait(0))
            workers++;

        var next = -1;
        var partitions = workers * 2;
        void RunPartition()
        {
            while (true)
            {
                var index = Interlocked.Increment(ref next);
                if (index >= partitions) return;
                cancellationToken.ThrowIfCancellationRequested();
                var start = (int)((long)height * index / partitions);
                var end = (int)((long)height * (index + 1) / partitions);
                if (start < end) body(start, end);
            }
        }

        var tasks = new Task[workers - 1];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Factory.StartNew(() =>
            {
                Interlocked.Increment(ref _activeCpu);
                try { RunPartition(); }
                finally
                {
                    Interlocked.Decrement(ref _activeCpu);
                    _cpu.Release();
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        Exception? error = null;
        try { RunPartition(); }
        catch (Exception ex) { error = ex; }

        try { Task.WaitAll(tasks); }
        catch (AggregateException ex) { error ??= ex.InnerExceptions[0]; }

        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    public async Task<IDisposable> AdmitPageAsync(long estimatedBytes)
    {
        if (estimatedBytes > MemoryBudget)
            throw new HelixException(HelixErrorKind.ZipBombRejection,
                $"Page requires an estimated {estimatedBytes} bytes, exceeding the memory budget of {MemoryBudget} bytes.");

        await _pages.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            await AcquireMemoryAsync(Math.Max(1, estimatedBytes)).ConfigureAwait(false);
            return new PageLease(this, Math.Max(1, estimatedBytes));
        }
        catch
        {
            _pages.Release();
            throw;
        }
    }

    private async Task AcquireMemoryAsync(long bytes)
    {
        LinkedListNode<MemoryWaiter>? node;
        lock (_memoryGate)
        {
            if (_memoryWaiters.Count == 0 && _memoryUsed + bytes <= MemoryBudget)
            {
                _memoryUsed += bytes;
                return;
            }
            node = _memoryWaiters.AddLast(new MemoryWaiter(bytes, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        }

        try
        {
            await node.Value.Completion.Task.WaitAsync(Token).ConfigureAwait(false);
        }
        catch
        {
            lock (_memoryGate)
            {
                if (node.List is not null)
                    _memoryWaiters.Remove(node);
                else if (node.Value.Completion.Task.IsCompletedSuccessfully)
                    ReleaseMemory(bytes);
                DrainMemoryWaiters();
            }
            throw;
        }
    }

    private void ReleaseMemory(long bytes)
    {
        _memoryUsed -= bytes;
    }

    private void DrainMemoryWaiters()
    {
        while (_memoryWaiters.First is { } first && _memoryUsed + first.Value.Bytes <= MemoryBudget)
        {
            _memoryWaiters.RemoveFirst();
            _memoryUsed += first.Value.Bytes;
            first.Value.Completion.TrySetResult();
        }
    }

    private sealed class PageLease(ExecutionRuntime owner, long bytes) : IDisposable
    {
        private ExecutionRuntime? _owner = owner;
        public void Dispose()
        {
            var runtime = Interlocked.Exchange(ref _owner, null);
            if (runtime is null) return;
            lock (runtime._memoryGate)
            {
                runtime.ReleaseMemory(bytes);
                runtime.DrainMemoryWaiters();
            }
            runtime._pages.Release();
        }
    }

    /// <summary>Starts independent operations and waits for every operation before propagating a failure.</summary>
    public static async Task<(T1, T2)> ForkJoin<T1, T2>(Func<Task<T1>> first, Func<Task<T2>> second)
    {
        var a = Start(first);
        var b = Start(second);
        await Join(a, b).ConfigureAwait(false);
        return (await a.ConfigureAwait(false), await b.ConfigureAwait(false));
    }

    public static async Task<T[]> MapAsync<TInput, T>(
        IReadOnlyList<TInput> inputs, int parallelism, Func<TInput, int, Task<T>> work)
    {
        var results = new T[inputs.Count];
        if (inputs.Count == 0) return results;
        var next = -1;
        async Task Worker()
        {
            while (true)
            {
                var index = Interlocked.Increment(ref next);
                if (index >= inputs.Count) return;
                results[index] = await work(inputs[index], index).ConfigureAwait(false);
            }
        }
        var workers = new Task[Math.Min(Math.Max(1, parallelism), inputs.Count)];
        for (var i = 0; i < workers.Length; i++)
            workers[i] = Worker();
        await Join(workers).ConfigureAwait(false);
        return results;
    }

    public static async Task Join(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            foreach (var task in tasks)
            {
                if (task.IsFaulted && task.Exception is { } error)
                {
                    var inner = error.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException);
                    if (inner is not null)
                        ExceptionDispatchInfo.Capture(inner).Throw();
                }
            }
            throw;
        }
    }

    private static async Task<T> Start<T>(Func<Task<T>> work) => await work().ConfigureAwait(false);

    private void Trace(string stage, int page, long queued, long started)
    {
        if (_trace is null) return;
        try
        {
            _trace(new ExecutionTrace(
                stage,
                page,
                Stopwatch.GetElapsedTime(queued, started).TotalMilliseconds,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Volatile.Read(ref _activeCpu)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _callbackFailures);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Buffers.Dispose();
        _cpu.Dispose();
        _vision.Dispose();
        _pages.Dispose();
        _cancellation.Dispose();
    }
}
