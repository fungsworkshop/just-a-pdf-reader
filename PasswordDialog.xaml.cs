using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using WinPdf = Windows.Data.Pdf;

namespace JustAPDFReader;

public partial class PasswordDialog : Window
{
    private static readonly Geometry EyeOpenGeometry = CreateFrozenGeometry(
        "M2,12 C4.5,7.5 8,5.5 12,5.5 C16,5.5 19.5,7.5 22,12 C19.5,16.5 16,18.5 12,18.5 C8,18.5 4.5,16.5 2,12 Z M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12");
    private static readonly Geometry EyeOffGeometry = CreateFrozenGeometry(
        "M3,3 L21,21 M10.6,10.6 A2,2 0 0 0 13.4,13.4 M9.9,5.7 A10.5,10.5 0 0 1 12,5.5 C16,5.5 19.5,7.5 22,12 A15.6,15.6 0 0 1 19.8,15.2 M14.1,18.3 A10.5,10.5 0 0 1 12,18.5 C8,18.5 4.5,16.5 2,12 A15.6,15.6 0 0 1 5.6,7.6");

    private readonly Func<string, Task<(WinPdf.PdfDocument? Document, string? ErrorMessage, Exception? FatalError)>> _tryUnlockAsync;
    private readonly bool _darkMode;
    private bool _passwordVisible;
    private bool _syncingPassword;
    private bool _isBusy;

    public WinPdf.PdfDocument? UnlockedDocument { get; private set; }
    public string? EnteredPassword { get; private set; }
    public Exception? FatalError { get; private set; }

    public PasswordDialog(
        string fileName,
        bool darkMode,
        Func<string, Task<(WinPdf.PdfDocument? Document, string? ErrorMessage, Exception? FatalError)>> tryUnlockAsync)
    {
        InitializeComponent();
        _darkMode = darkMode;
        _tryUnlockAsync = tryUnlockAsync;

        FilePromptText.Text = $"\"{fileName}\" is encrypted. Enter the password to unlock and open it.";
        FilePromptText.ToolTip = fileName;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            NativeWinApi.SetWindowDarkTitleBar(hwnd, _darkMode);
        };
        Loaded += (_, _) => FocusPasswordInput(selectAll: false);
    }

    private static Geometry CreateFrozenGeometry(string pathData)
    {
        Geometry g = Geometry.Parse(pathData);
        g.Freeze();
        return g;
    }

    private string CurrentPassword => _passwordVisible ? PlainPwdBox.Text : PwdBox.Password;

    private void FocusPasswordInput(bool selectAll)
    {
        if (_passwordVisible)
        {
            PlainPwdBox.Focus();
            if (selectAll)
                PlainPwdBox.SelectAll();
            else
                PlainPwdBox.CaretIndex = PlainPwdBox.Text.Length;
        }
        else
        {
            PwdBox.Focus();
            if (selectAll)
                PwdBox.SelectAll();
        }
    }

    private void UpdatePlaceholderAndClearError()
    {
        PasswordPlaceholder.Visibility = string.IsNullOrEmpty(CurrentPassword)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (ErrorText.Visibility == Visibility.Visible)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            ErrorText.Text = string.Empty;
        }
    }

    private void ShowInlineError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        BtnUnlock.IsEnabled = !busy;
        BtnCancel.IsEnabled = !busy;
        BtnToggleReveal.IsEnabled = !busy;
        PwdBox.IsEnabled = !busy;
        PlainPwdBox.IsEnabled = !busy;
        BtnUnlock.Content = busy ? "Unlocking..." : "Unlock";
    }

    private void PwdBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        PlainPwdBox.Text = PwdBox.Password;
        _syncingPassword = false;
        UpdatePlaceholderAndClearError();
    }

    private void PlainPwdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        PwdBox.Password = PlainPwdBox.Text;
        _syncingPassword = false;
        UpdatePlaceholderAndClearError();
    }

    private void BtnToggleReveal_Click(object sender, RoutedEventArgs e)
    {
        _passwordVisible = !_passwordVisible;

        _syncingPassword = true;
        if (_passwordVisible)
        {
            PlainPwdBox.Text = PwdBox.Password;
            PwdBox.Visibility = Visibility.Collapsed;
            PlainPwdBox.Visibility = Visibility.Visible;
            BtnToggleReveal.ToolTip = "Hide password";
            RevealIconPath.Data = EyeOffGeometry;
        }
        else
        {
            PwdBox.Password = PlainPwdBox.Text;
            PlainPwdBox.Visibility = Visibility.Collapsed;
            PwdBox.Visibility = Visibility.Visible;
            BtnToggleReveal.ToolTip = "Show password";
            RevealIconPath.Data = EyeOpenGeometry;
        }
        _syncingPassword = false;

        FocusPasswordInput(selectAll: false);
    }

    private async void BtnUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        string password = CurrentPassword;
        if (string.IsNullOrEmpty(password))
        {
            ShowInlineError("Please enter a password.");
            FocusPasswordInput(selectAll: false);
            return;
        }

        SetBusy(true);
        try
        {
            var (doc, errorMessage, fatalError) = await _tryUnlockAsync(password);
            if (doc != null)
            {
                UnlockedDocument = doc;
                EnteredPassword = password;
                DialogResult = true;
                Close();
                return;
            }

            if (fatalError != null)
            {
                FatalError = fatalError;
                DialogResult = false;
                Close();
                return;
            }

            ShowInlineError(errorMessage ?? "Incorrect password. Please try again.");
            SetBusy(false);
            FocusPasswordInput(selectAll: true);
        }
        catch (Exception ex)
        {
            FatalError = ex;
            DialogResult = false;
            Close();
        }
    }
}
