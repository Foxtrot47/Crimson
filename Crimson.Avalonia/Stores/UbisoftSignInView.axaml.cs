using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Providers.Ubisoft;
using Crimson.Resources;

namespace Crimson.Avalonia.Stores;

/// <summary>
/// Password sign-in in two steps: credentials, then the authenticator code when the account asks for one.
/// Ubisoft's hosted login page is no alternative: it only offers account creation to the PC client's app ID.
/// </summary>
public partial class UbisoftSignInView : UserControl, IStoreSignInView
{
    private static readonly Uri AccountPage = new("https://account.ubisoft.com/");

    private readonly UbisoftAuthentication _auth = CrimsonServices.Get<UbisoftAuthentication>();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;

    public UbisoftSignInView()
    {
        InitializeComponent();
        EmailBox.Text = _auth.LastEmail;
    }

    public double? PreferredHeight => null;

    private bool IsCodeStep => CodePanel.IsVisible;

    public void Stop()
    {
        _lifetime.Cancel();
        _auth.CancelSignIn();
        // Credentials must not outlive the dialog.
        PasswordBox.Text = CodeBox.Text = EmailBox.Text = string.Empty;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Returning accounts type only the password.
        (string.IsNullOrEmpty(EmailBox.Text) ? EmailBox : (Control)PasswordBox).Focus();
    }

    private void Field_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SubmitAsync();
    }

    private void SubmitButton_Click(object? sender, RoutedEventArgs e) => _ = SubmitAsync();

    private void OtherAccountButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _auth.CancelSignIn();
        ShowError(null);
        ShowStep(codeStep: false);
        EmailBox.Focus();
    }

    private void ManageAccountButton_Click(object? sender, RoutedEventArgs e) =>
        _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(AccountPage);

    private Task SubmitAsync()
    {
        if (_busy) return Task.CompletedTask;
        return IsCodeStep ? SubmitCodeAsync() : SubmitCredentialsAsync();
    }

    private async Task SubmitCredentialsAsync()
    {
        var email = EmailBox.Text?.Trim() ?? string.Empty;
        var password = PasswordBox.Text ?? string.Empty;
        if (email.Length == 0 || password.Length == 0)
        {
            ShowError(UiStrings.UbisoftEmailPasswordRequired);
            (email.Length == 0 ? EmailBox : (Control)PasswordBox).Focus();
            return;
        }

        var needsCode = false;
        var remember = RememberBox.IsChecked == true;
        if (!await RunAsync(UiStrings.UbisoftSigningIn,
                async () => needsCode = await _auth.SignIn(email, password, remember, _lifetime.Token)))
            return;

        // Without a second step the account is connected now, and the shell closes this dialog.
        if (!needsCode) return;
        ShowStep(codeStep: true);
        CodeBox.Focus();
    }

    private async Task SubmitCodeAsync()
    {
        var code = CodeBox.Text?.Trim() ?? string.Empty;
        if (code.Length == 0)
        {
            ShowError(UiStrings.UbisoftCodeRequired);
            CodeBox.Focus();
            return;
        }

        if (await RunAsync(UiStrings.UbisoftVerifying, () => _auth.CompleteTwoFactor(code, _lifetime.Token)) ||
            _lifetime.IsCancellationRequested)
            return;

        // A rejected code also ends Ubisoft's challenge, so another code needs a new sign-in.
        ShowStep(codeStep: false);
        PasswordBox.Focus();
    }

    /// <summary>One request behind one busy state; failures become advice, never protocol detail.</summary>
    private async Task<bool> RunAsync(string busyLabel, Func<Task> request)
    {
        ShowError(null);
        SetBusy(true, busyLabel);
        try
        {
            // Off the UI thread: closing the dialog waits for the sign-in gate, which this must release first.
            await Task.Run(request);
            return !_lifetime.IsCancellationRequested;
        }
        catch (Exception exception)
        {
            if (!_lifetime.IsCancellationRequested) ShowError(UbisoftSignInFailure.Describe(exception, IsCodeStep));
            return false;
        }
        finally
        {
            SetBusy(false, IsCodeStep ? UiStrings.VerifyCode : UiStrings.SignIn);
        }
    }

    private void ShowStep(bool codeStep)
    {
        CredentialsPanel.IsVisible = !codeStep;
        CodePanel.IsVisible = codeStep;
        PasswordBox.Text = CodeBox.Text = string.Empty;
        SubmitButton.Content = codeStep ? UiStrings.VerifyCode : UiStrings.SignIn;
    }

    private void SetBusy(bool busy, string label)
    {
        _busy = busy;
        CredentialsPanel.IsEnabled = CodePanel.IsEnabled = !busy;
        SubmitButton.IsLoading = busy;
        SubmitButton.Content = label;
    }

    private void ShowError(string? message)
    {
        Error.Title = message ?? string.Empty;
        Error.IsOpen = message is not null;
    }
}
