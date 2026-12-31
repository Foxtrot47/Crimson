using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Core;

/// <summary>Stops transfer workers between two pieces of work while paused; what is already in flight finishes.</summary>
internal sealed class PauseGate
{
    private readonly object _sync = new();
    private TaskCompletionSource _open = CreateOpen();

    internal bool IsPaused { get; private set; }

    internal void Pause()
    {
        lock (_sync)
        {
            if (IsPaused) return;
            IsPaused = true;
            _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void Resume()
    {
        lock (_sync)
        {
            if (!IsPaused) return;
            IsPaused = false;
            _open.TrySetResult();
        }
    }

    internal Task WaitAsync(CancellationToken ct)
    {
        Task open;
        lock (_sync) open = _open.Task;
        return open.IsCompleted ? Task.CompletedTask : open.WaitAsync(ct);
    }

    private static TaskCompletionSource CreateOpen()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
