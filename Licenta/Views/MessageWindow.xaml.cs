using System.Windows;
using Licenta.Resources;
using Serilog;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;

namespace Licenta.Views;

/// <summary>
/// Modal message in the style of the application. Only localized resource keys are accepted,
/// never exception text: the details of an error go to the log, not to the screen.
/// </summary>
public partial class MessageWindow : FluentWindow
{
    private MessageWindow(string message, InfoBarSeverity severity)
    {
        InitializeComponent();
        MessageBar.Message = message;
        MessageBar.Severity = severity;
        Loaded += (_, _) => OkButton.Focus();
    }

    public static void ShowError(string messageKey) => Show(messageKey, InfoBarSeverity.Error);

    private static void Show(string messageKey, InfoBarSeverity severity)
    {
        string message = Texts.Get(messageKey);
        try
        {
            var window = new MessageWindow(message, severity);
            Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsLoaded);
            if (owner is not null)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            window.ShowDialog();
        }
        catch (Exception ex)
        {
            // The styled window itself failed (for example the theme resources did not load):
            // the user must still be told, with the plain system dialog.
            Log.Error(ex, "The message window could not be shown");
            MessageBox.Show(message, Texts.Get("App_Title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e) => Close();
}
