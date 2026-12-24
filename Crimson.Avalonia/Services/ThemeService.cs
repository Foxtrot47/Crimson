using System;
using System.Threading.Tasks;
using AtomUI;
using AtomUI.Theme;
using AtomUI.Theme.Algorithms;
using AtomUI.Theme.Configuration;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Crimson.Core;
using Serilog;
using TKCode.Arc;
using TKCode.Arc.Themes.Corners;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Applies the Arc theme that matches the saved System/Light/Dark preference and keeps it in sync
/// with OS theme changes while the preference is System.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string CrimsonAccent = "#C42B1C";

    /// <summary>Collection holding the bundled fonts under Assets/Fonts.</summary>
    public const string FontCollection = "fonts:Crimson";
    public const string FontFamily = FontCollection + "#IBM Plex Sans";

    /// <summary>Arc ships very round corners; surfaces the app draws itself use 8 (panels) and 6 (tiles) to match.</summary>
    private static readonly ArcCornerStyle CornerStyle = ArcCornerStyle.Scale(0.5);

    private readonly SettingsManager _settings;
    private readonly ILogger _log;
    private bool _initialized;
    private bool _applying;

    public ThemeService(SettingsManager settings, ILogger log)
    {
        _settings = settings;
        _log = log;
    }

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        _settings.ThemeChanged += OnThemeChanged;
        if (Application.Current is { } app)
            app.ActualThemeVariantChanged += OnActualThemeVariantChanged;

        ApplyCurrent(ThemeTransitionReason.Startup);
    }

    /// <summary>Re-applies the current preference (for example after the window is created).</summary>
    public void Refresh() => ApplyCurrent(ThemeTransitionReason.UserRequest);

    private void OnThemeChanged(object? sender, EventArgs e) =>
        ApplyCurrent(ThemeTransitionReason.UserRequest);

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_settings.ThemeMode == SettingsManager.ThemeModeSystem)
            ApplyCurrent(ThemeTransitionReason.FollowSystem);
    }

    private void ApplyCurrent(ThemeTransitionReason reason) => _ = ApplyAsync(reason);

    private async Task ApplyAsync(ThemeTransitionReason reason)
    {
        // Theme application is asynchronous and can race with OS-change events; keep a single
        // in-flight application and let the next user/system change apply afterwards.
        if (_applying) return;

        var app = Application.Current;
        if (app is null) return;

        _applying = true;
        try
        {
            var dark = ResolveDark(app);
            app.RequestedThemeVariant = ResolveVariant();

            var config = new ThemeConfigBuilder()
                .WithAlgorithms(dark ? ThemeAlgorithm.Dark : ThemeAlgorithm.Default)
                .WithArc(arc => arc
                    .Accent(Color.Parse(CrimsonAccent))
                    .Token("BodyFontFamily", FontFamily + ", $Default")
                    .Token("DisplayFontFamily", FontFamily + ", $Default")
                    .Corners(CornerStyle, ArcCornerScope.Controls)
                    // The top navigation, the only Tabs in the app, keeps Arc's own rounding.
                    .ControlToken("TKCode.Arc", "Tabs", "PillRadius", "15")
                    .ControlToken("TKCode.Arc", "TabItem", "TriggerRadius", "15")
                    .ControlToken("TKCode.Arc", "TabItem", "FocusRingRadius", "19"))
                .Build();

            await app.GetThemeManager().ApplyThemeAsync(new ThemeRequest(
                IThemeManager.DEFAULT_THEME_ID,
                config,
                reason));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Applying the Arc theme failed");
        }
        finally
        {
            _applying = false;
        }
    }

    private bool ResolveDark(Application app) => _settings.ThemeMode switch
    {
        SettingsManager.ThemeModeLight => false,
        SettingsManager.ThemeModeDark => true,
        _ => app.ActualThemeVariant == ThemeVariant.Dark
    };

    private ThemeVariant ResolveVariant() => _settings.ThemeMode switch
    {
        SettingsManager.ThemeModeLight => ThemeVariant.Light,
        SettingsManager.ThemeModeDark => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    public void Dispose()
    {
        _settings.ThemeChanged -= OnThemeChanged;
        if (Application.Current is { } app)
            app.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
    }
}
