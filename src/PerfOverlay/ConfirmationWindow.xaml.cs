using System.Windows;
using System.Windows.Input;

namespace PerfOverlay;

public partial class ConfirmationWindow : Window
{
    public bool Confirmed { get; private set; }

    public ConfirmationWindow(string title, string message, bool noticeOnly = false)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        if (noticeOnly)
        {
            YesButton.Content = "OK";
            NoButton.Visibility = Visibility.Collapsed;
            YesButton.Margin = new Thickness(0);
        }
    }

    private void Yes_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        DialogResult = true;
    }

    private void No_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
