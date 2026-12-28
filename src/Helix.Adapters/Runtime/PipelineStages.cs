using System.Threading.Channels;

namespace Helix.Adapters.Runtime;

/// <summary>A bounded sequence of asynchronous stages. Each item is owned by exactly one stage at a time.</summary>
public sealed class PipelineStages<T> where T : class
{
    private readonly ExecutionRuntime _runtime;
    private readonly List<Stage> _stages = [];
    private readonly Action<T> _release;

    private sealed record Stage(string Name, int Workers, Func<T, Task> Execute);

    public PipelineStages(ExecutionRuntime runtime, Action<T> release)
    {
        _runtime = runtime;
        _release = release;
    }

    public PipelineStages<T> Add(string name, Func<T, Task> execute, int? workers = null)
    {
        _stages.Add(new Stage(name, workers ?? _runtime.Parallelism, execute));
        return this;
    }

    public async Task RunAsync(Func<Func<T, ValueTask>, Task> produce, Action<T> complete)
    {
        if (_stages.Count == 0)
            throw new InvalidOperationException("A pipeline requires at least one stage.");

        var channels = new Channel<T>[_stages.Count];
        for (var i = 0; i < channels.Length; i++)
        {
            channels[i] = Channel.CreateBounded<T>(new BoundedChannelOptions(_runtime.Parallelism)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = i == 0,
                SingleReader = _stages[i].Workers == 1,
                AllowSynchronousContinuations = false
            });
        }

        var tasks = new List<Task>();
        tasks.Add(Guard(async () =>
        {
            try
            {
                await produce(item => channels[0].Writer.WriteAsync(item, _runtime.Token)).ConfigureAwait(false);
            }
            finally
            {
                channels[0].Writer.TryComplete();
            }
        }));

        for (var s = 0; s < _stages.Count; s++)
        {
            var index = s;
            var stage = _stages[index];
            var workers = new Task[stage.Workers];
            for (var w = 0; w < workers.Length; w++)
            {
                workers[w] = Guard(async () =>
                {
                    await foreach (var item in channels[index].Reader.ReadAllAsync(_runtime.Token).ConfigureAwait(false))
                    {
                        var transferred = false;
                        try
                        {
                            await stage.Execute(item).ConfigureAwait(false);
                            if (index + 1 < channels.Length)
                            {
                                await channels[index + 1].Writer.WriteAsync(item, _runtime.Token).ConfigureAwait(false);
                                transferred = true;
                            }
                            else
                            {
                                complete(item);
                            }
                        }
                        finally
                        {
                            if (!transferred)
                                _release(item);
                        }
                    }
                });
            }

            tasks.Add(CompleteStage(workers, index + 1 < channels.Length ? channels[index + 1].Writer : null));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var channel in channels)
        {
            while (channel.Reader.TryRead(out var item))
                _release(item);
        }
    }

    private async Task Guard(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _runtime.Fail(ex);
        }
    }

    private static async Task CompleteStage(Task[] workers, ChannelWriter<T>? next)
    {
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            next?.TryComplete();
        }
    }
}
