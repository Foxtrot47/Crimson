using System;
using System.Collections.Generic;
using Avalonia.Threading;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Receives activation arguments forwarded by a secondary process and dispatches them on the UI
/// thread. Arguments that arrive before the shell exists are queued.
/// </summary>
public static class ActivationRouter
{
    private static readonly object Gate = new();
    private static readonly Queue<string[]> Pending = new();
    private static Action<string[]>? _handler;

    public static void Attach(Action<string[]> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        string[][] pending;
        lock (Gate)
        {
            _handler = handler;
            pending = [.. Pending];
            Pending.Clear();
        }

        foreach (var args in pending)
            handler(args);
    }

    public static void Handle(string[] args)
    {
        if (args.Length == 0) return;

        Action<string[]>? handler;
        lock (Gate)
        {
            if (_handler is null)
            {
                Pending.Enqueue(args);
                return;
            }

            handler = _handler;
        }

        Dispatcher.UIThread.Post(() =>
        {
            lock (Gate)
            {
                if (_handler is null)
                {
                    Pending.Enqueue(args);
                    return;
                }
            }

            handler(args);
        });
    }
}
