using System;
using Avalonia.Threading;
using Crimson.Core;

namespace Crimson.Avalonia.Services;

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool TryEnqueue(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var dispatcher = Dispatcher.UIThread;
        if (dispatcher.CheckAccess())
        {
            callback();
            return true;
        }

        try
        {
            dispatcher.Post(callback);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The dispatcher is shutting down and dropped the callback.
            return false;
        }
    }
}
