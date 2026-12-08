using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Crimson.Updates;

/// <summary>
/// A named mutex per install folder, held by the update helper while it replaces files. A Crimson launched in
/// that window (the old instance is gone, so single-instance redirection no longer protects it) waits here
/// instead of starting against a half-replaced folder.
/// </summary>
internal sealed class UpdateApplyLock : IDisposable
{
    private readonly Mutex _mutex;
    private bool _held;

    private UpdateApplyLock(Mutex mutex, bool held)
    {
        _mutex = mutex;
        _held = held;
    }

    /// <summary>Takes the lock for <paramref name="installDirectory"/>, waiting for another helper if needed.</summary>
    public static UpdateApplyLock Acquire(string installDirectory)
    {
        var mutex = new Mutex(false, NameFor(installDirectory));
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // A helper died holding it; the lock is ours now.
        }
        return new UpdateApplyLock(mutex, held: true);
    }

    /// <summary>Returns once no helper is replacing files in <paramref name="installDirectory"/>.</summary>
    public static void WaitForFinish(string installDirectory, TimeSpan timeout)
    {
        if (!Mutex.TryOpenExisting(NameFor(installDirectory), out var mutex)) return;
        using (mutex)
        {
            try
            {
                if (mutex.WaitOne(timeout)) mutex.ReleaseMutex();
            }
            catch (AbandonedMutexException)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    /// <summary>Lets go early, before the helper starts Crimson again.</summary>
    public void Release()
    {
        if (!_held) return;
        _held = false;
        _mutex.ReleaseMutex();
    }

    public void Dispose()
    {
        Release();
        _mutex.Dispose();
    }

    private static string NameFor(string installDirectory)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        return $@"Local\Crimson.UpdateApply.{hash}";
    }
}
