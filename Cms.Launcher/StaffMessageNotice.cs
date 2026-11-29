using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Cms.Client;
using Cms.Shared;

namespace Cms.Launcher;

/// <summary>
/// A staff message (the "message" command of the admin UI) on top of all windows: above the locked screen (the lock guard raises it
/// after the lock screen every second, MainWindow.RaiseStaffNotice) and above a game in a session, also a borderless full-screen
/// game. It never takes the focus when it opens, so a game keeps the keyboard. The player closes it with the button; it closes by
/// itself after StaffMessages.ShowFor. Plain text only: the text goes into TextBlock.Text, which never parses markup or access keys.
/// Windows test 2026-11-30 (MEDIUM 1): before, the message never showed.
/// </summary>
internal sealed class StaffMessageNotice : Window
{
    private readonly DispatcherTimer _autoClose = new() { Interval = StaffMessages.ShowFor };

    public StaffMessageNotice(LauncherTexts texts, string text, Style? buttonStyle)
    {
        Title = texts.StaffMessageTitle;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false; // the guard never gives it the foreground (GuardFocus: it cannot be activated)
        SizeToContent = SizeToContent.WidthAndHeight;
        SetResourceReference(BackgroundProperty, "Brush.BgPanel");
        SetResourceReference(BorderBrushProperty, "Brush.Accent");
        SetResourceReference(FontFamilyProperty, "Font.Body");
        BorderThickness = new Thickness(2);

        var close = new Button
        {
            Content = texts.Ok, MinWidth = 110, Style = buttonStyle, Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0)
        };
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24, 16, 24, 16),
            MaxWidth = 720,
            Children =
            {
                new TextBlock { Text = texts.StaffMessageTitle, FontSize = 14, FontWeight = FontWeights.Bold }.Text("Brush.AccentText", "Font.Display"),
                new TextBlock { Text = text, FontSize = 20, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap }.Text("Brush.Text"),
                close
            }
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 96; // below the low-time warning (WarningToast, at the top)
        };
        _autoClose.Tick += (_, _) => Close();
        Closed += (_, _) => _autoClose.Stop();
        _autoClose.Start();
    }
}
