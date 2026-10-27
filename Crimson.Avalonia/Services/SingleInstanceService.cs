using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Keeps a single UI process per user session. Secondary launches forward their command line to the
/// primary instance and exit. Windows-first: the named mutex is session-scoped on Windows.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = "Crimson.Avalonia.SingleInstance";
    private const string PipeName = "Crimson.Avalonia.Activation";

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _listener;
    private bool _disposed;

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        IsPrimary = createdNew;
        if (!createdNew)
            _mutex.Dispose();
    }

    public bool IsPrimary { get; }

    public event Action<string[]>? ActivationReceived;

    public void StartListening()
    {
        if (!IsPrimary || _listener is not null) return;
        _listener = Task.Run(ListenAsync);
    }

    public static bool TrySend(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client);
            writer.WriteLine(JsonSerializer.Serialize(args));
            writer.Flush();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_cancellation.Token);

                using var reader = new StreamReader(server);
                var payload = await reader.ReadLineAsync(_cancellation.Token);
                if (payload is null) continue;

                var args = JsonSerializer.Deserialize<string[]>(payload);
                if (args is { Length: > 0 })
                    ActivationReceived?.Invoke(args);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                // A malformed or interrupted client must not stop the listener.
                try
                {
                    await Task.Delay(250, _cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cancellation.Cancel();
        _cancellation.Dispose();

        if (IsPrimary)
            _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
