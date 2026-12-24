using System;
using System.Diagnostics;
using Crimson.Core;

namespace Crimson.Avalonia.Services;

public sealed class AvaloniaFolderLauncher : IFolderLauncher
{
    public void Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Process.Start(new ProcessStartInfo
        {
            UseShellExecute = true,
            FileName = path
        });
    }
}
