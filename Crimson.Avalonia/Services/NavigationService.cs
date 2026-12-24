using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Crimson.Interfaces;
using Serilog;

namespace Crimson.Avalonia.Services;

/// <summary>A page kept for the session: returning to it restores its view, filter and scroll position.</summary>
public interface IPersistentPage;

/// <summary>
/// Hosts pages in a <see cref="ContentControl"/> and owns the back stack. Pages keep their
/// parameterless constructors and <see cref="INavigationAware"/> contract.
/// </summary>
public sealed class NavigationService
{
    private readonly ContentControl _host;
    private readonly ILogger _log;
    // Entries are recreated on back navigation so previous pages (and their view models,
    // web views and bitmaps) are released instead of kept alive for the whole session.
    private readonly Stack<(Type PageType, object? Parameter)> _backStack = new();
    private readonly Dictionary<Type, Control> _persistentPages = [];
    private object? _currentParameter;

    public NavigationService(ContentControl host, ILogger log)
    {
        _host = host;
        _log = log;
    }

    public Control? CurrentPage => _host.Content as Control;

    public Type? CurrentPageType => CurrentPage?.GetType();

    public bool CanGoBack => _backStack.Count > 0;

    public event EventHandler? CanGoBackChanged;

    public event EventHandler? Navigated;

    /// <summary>Clears the back stack and shows the page (used after login).</summary>
    public void ResetTo(Type pageType, object? parameter = null)
    {
        _backStack.Clear();
        NavigateCore(pageType, parameter, pushCurrent: false);
        CanGoBackChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NavigateTo(Type pageType, object? parameter = null)
    {
        if (CurrentPageType == pageType && parameter is null)
            return;

        NavigateCore(pageType, parameter, pushCurrent: true);
        CanGoBackChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool GoBack()
    {
        if (_backStack.Count == 0)
            return false;

        var (pageType, parameter) = _backStack.Pop();
        NavigateCore(pageType, parameter, pushCurrent: false);
        CanGoBackChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void NavigateCore(Type pageType, object? parameter, bool pushCurrent)
    {
        Control page;
        try
        {
            page = GetOrCreatePage(pageType);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Navigation to {Page} failed", pageType.Name);
            return;
        }

        if (pushCurrent && CurrentPage is { } current)
            _backStack.Push((current.GetType(), _currentParameter));

        Swap(page, parameter);
    }

    private Control GetOrCreatePage(Type pageType)
    {
        if (_persistentPages.TryGetValue(pageType, out var kept)) return kept;

        var page = (Control)(Activator.CreateInstance(pageType)
            ?? throw new InvalidOperationException($"Could not create page {pageType.FullName}."));
        if (page is IPersistentPage) _persistentPages.Add(pageType, page);
        return page;
    }

    private void Swap(Control page, object? parameter)
    {
        var previous = CurrentPage;
        if (previous is INavigationAware aware)
            aware.OnNavigatedFrom();
        if (previous is IDisposable disposable)
            disposable.Dispose();

        _currentParameter = parameter;
        _host.Content = page;

        if (page is INavigationAware current)
            _ = NavigateAsync(current, parameter);

        Navigated?.Invoke(this, EventArgs.Empty);
    }

    private async Task NavigateAsync(INavigationAware page, object? parameter)
    {
        try
        {
            await page.OnNavigatedTo(parameter!);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Page navigation callback failed for {Page}", page.GetType().Name);
        }
    }
}
