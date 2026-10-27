using System;

namespace Crimson.Models;

class Settings
{
    public bool MicaEnabled { get; set; }

    public double? AcrylicOpacity { get; set; }

    public string? Language { get; set; }

    public string? ThemeMode { get; set; }

    public string DefaultInstallLocation { get; set; }

    public bool? AutoCheckForUpdates { get; set; }

    public DateTimeOffset? LastUpdateCheck { get; set; }
}
