using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Cms.Setup.Core;
using Microsoft.Win32;

namespace Cms.Setup;

/// <summary>
/// One window, three pages: the form (PC or server: MainWindow.Pc.cs, MainWindow.Server.cs), the progress of the install
/// script, the result. The log of the script is shown on request and can be saved; "##cms-setup" lines never reach it.
/// </summary>
public partial class MainWindow : Window
{
    private enum Page { Form, Progress, Result }
    private enum Tone { Neutral, Busy, Ok, Warn, Bad }

    private readonly StringBuilder _log = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _warnings = new();
    private string? _lastError;
    private bool _running;
    private bool _succeeded;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = SetupInfo.ReleaseName;
        if (SetupInfo.Kind == SetupKind.Pc) PcInit(); else ServerInit();
        ShowPage(Page.Form);
        Loaded += async (_, _) =>
        {
            if (SetupInfo.Kind == SetupKind.Pc) await PcLoadedAsync(); else await ServerLoadedAsync();
        };
        Closing += OnClosing;
    }

    private void ShowPage(Page page)
    {
        var form = page == Page.Form;
        PcForm.Visibility = form && SetupInfo.Kind == SetupKind.Pc ? Visibility.Visible : Visibility.Collapsed;
        ServerForm.Visibility = form && SetupInfo.Kind == SetupKind.Server ? Visibility.Visible : Visibility.Collapsed;
        ProgressPage.Visibility = page == Page.Progress ? Visibility.Visible : Visibility.Collapsed;
        ResultPage.Visibility = page == Page.Result ? Visibility.Visible : Visibility.Collapsed;
        if (form) LogBox.Visibility = Visibility.Collapsed;

        CloseButton.Content = page == Page.Result ? "Close" : "Cancel";
        CloseButton.IsEnabled = page != Page.Progress;
        DetailsButton.Visibility = form ? Visibility.Collapsed : Visibility.Visible;
        DetailsButton.Content = LogBox.Visibility == Visibility.Visible ? "Hide details" : "Show details";
        SaveLogButton.Visibility = page == Page.Result ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = page == Page.Result && !_succeeded ? Visibility.Visible : Visibility.Collapsed;
        PrimaryButton.Visibility = form || (page == Page.Result && _succeeded) ? Visibility.Visible : Visibility.Collapsed;
        if (page == Page.Result) PrimaryButton.Content = "_Finish";
        FormError.Text = "";
        BodyScroll.ScrollToTop();
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultPage.Visibility == Visibility.Visible)
        {
            Close();
            return;
        }
        if (SetupInfo.Kind == SetupKind.Pc) StartPcInstall(); else StartServerInstall();
    }

    /// <summary>Runs the install script with the progress page, then shows the result page.</summary>
    private async Task RunInstallAsync(Func<string, string> command, string? secret)
    {
        _running = true;
        _succeeded = false;
        _values.Clear();
        _warnings.Clear();
        _lastError = null;
        _log.Clear();
        LogBox.Clear();
        Bar.Value = 2;
        ProgressText.Text = "Preparing the files...";
        ProgressCount.Text = "";
        ShowPage(Page.Progress);
        AppendLog("PC Club setup " + SetupInfo.Version + ", " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        ShowInstallProof(); // the PC setup with an enrollment code: the proof result

        var exit = await ScriptRunner.RunAsync(command, secret, line => Dispatcher.BeginInvoke(new Action(() => OnScriptLine(line))));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background); // the queued lines first

        _succeeded = exit == 0;
        AppendLog("Exit code: " + exit);
        Bar.Value = 100;
        ProgressText.Text = "Checking the result...";
        ProgressCount.Text = "";
        ResultRows.Children.Clear();
        SetResultHeader(_succeeded);
        if (SetupInfo.Kind == SetupKind.Pc) await PcShowResultAsync(exit); else await ServerShowResultAsync(exit);
        _running = false;
        if (!_succeeded) LogBox.Visibility = Visibility.Visible;
        ShowPage(Page.Result);
    }

    private void OnScriptLine(string raw)
    {
        var line = ScriptOutput.Parse(raw);
        if (line.Kind == LineKind.Marker)
        {
            if (line.Key != null) _values[line.Key] = line.Value ?? "";
            return;
        }
        AppendLog(raw);
        switch (line.Kind)
        {
            case LineKind.Step:
                Bar.Value = Math.Max(Bar.Value, 100.0 * (line.Step - 0.5) / line.Of);
                ProgressText.Text = line.Text;
                ProgressCount.Text = "Step " + line.Step + " of " + line.Of;
                break;
            case LineKind.Error:
                _lastError ??= line.Text;
                break;
            case LineKind.Warning:
                if (_warnings.Count < 6) _warnings.Add(line.Text);
                break;
        }
    }

    private void AppendLog(string text)
    {
        _log.AppendLine(text);
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void SetResultHeader(bool ok)
    {
        ResultCircle.Fill = Paint(ok ? "Brush.OkSoft" : "Brush.DangerSoft");
        ResultCircle.Stroke = Paint(ok ? "Brush.Ok" : "Brush.Danger");
        ResultMark.Stroke = Paint(ok ? "Brush.Ok" : "Brush.Danger");
        ResultMark.Data = Geometry.Parse(ok ? "M 13,22.5 L 19.5,29 L 31.5,16" : "M 15,15 L 29,29 M 29,15 L 15,29");
    }

    private void ShowFailure(int exit)
    {
        ResultTitle.Text = "The setup did not finish";
        ResultSubtitle.Text = _lastError ?? "The install script stopped with exit code " + exit + ".";
        AddNote("Read the details below. Go back to change the settings and try again, or save the log for support.", "Brush.TextSecondary");
    }

    private void AddWarnings()
    {
        foreach (var w in _warnings) AddNote("Warning: " + w, "Brush.Warn");
    }

    // ---- Result rows ----

    /// <summary>A card with a label, a value, and buttons (Copy; Open for an address).</summary>
    private void AddValueRow(string label, string value, string? hint = null, bool open = false, bool mono = true)
    {
        var card = new Border { Style = (Style)FindResource("Card") };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label") });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new TextBox
        {
            Text = value, IsReadOnly = true, FontSize = 16, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(0, 4, 0, 4), FontFamily = (FontFamily)FindResource(mono ? "Font.Mono" : "Font.Body"),
        };
        AutomationName(text, label);
        grid.Children.Add(text);
        var copy = new Button { Content = "Copy", Style = (Style)FindResource("Small"), Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += async (_, _) => await CopyAsync(copy, value);
        Grid.SetColumn(copy, 1);
        grid.Children.Add(copy);
        if (open)
        {
            var openButton = new Button { Content = "Open", Style = (Style)FindResource("Small"), Margin = new Thickness(8, 0, 0, 0) };
            openButton.Click += (_, _) => OpenInBrowser(value);
            Grid.SetColumn(openButton, 2);
            grid.Children.Add(openButton);
        }
        panel.Children.Add(grid);
        if (hint != null) panel.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("Hint") });
        card.Child = panel;
        ResultRows.Children.Add(card);
    }

    private void AddNote(string text, string brush = "Brush.Text")
    {
        ResultRows.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Paint(brush), Margin = new Thickness(0, 0, 0, 10), LineHeight = 20,
        });
    }

    private void AddButtonRow(string text, Action click)
    {
        var button = new Button { Content = text, Style = (Style)FindResource("Secondary"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 12) };
        button.Click += (_, _) => click();
        ResultRows.Children.Add(button);
    }

    private static async Task CopyAsync(Button button, string value)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                Clipboard.SetText(value);
                button.Content = "Copied";
                await Task.Delay(1500);
                button.Content = "Copy";
                return;
            }
            catch (System.Runtime.InteropServices.COMException) { await Task.Delay(100); } // another program holds the clipboard
        }
    }

    /// <summary>Through explorer.exe, so the browser does not run as administrator like this setup.</summary>
    private static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + url + "\"") { UseShellExecute = false }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private Brush Paint(string key) => (Brush)FindResource(key);

    // ---- Footer ----

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void BackButton_Click(object sender, RoutedEventArgs e) => ShowPage(Page.Form);

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Visibility = LogBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        DetailsButton.Content = LogBox.Visibility == Visibility.Visible ? "Hide details" : "Show details";
        // After the layout: a log that was collapsed has no size yet (Windows test 2026-11-30: it opened at the top)
        if (LogBox.Visibility == Visibility.Visible) Dispatcher.BeginInvoke(new Action(LogBox.ScrollToEnd), DispatcherPriority.Loaded);
    }

    private void SaveLogButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = "pc-club-setup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".log",
            Filter = "Log file (*.log)|*.log|All files (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllText(dialog.FileName, _log.ToString(), new UTF8Encoding(false)); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            MessageBox.Show(this, "The log was not saved: " + ex.Message, "PC Club setup", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_running) return;
        e.Cancel = true;
        MessageBox.Show(this, "The setup is still running. Wait until it ends: a stop now can leave this PC half installed.",
            "PC Club setup", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- Status line (the server address of the PC form, the network check of the server form) ----

    private void SetStatus(System.Windows.Shapes.Ellipse dot, TextBlock text, Tone tone, string message)
    {
        dot.Fill = Paint(tone switch
        {
            Tone.Ok => "Brush.Ok",
            Tone.Warn => "Brush.Warn",
            Tone.Bad => "Brush.Danger",
            Tone.Busy => "Brush.Accent",
            _ => "Brush.TextMuted",
        });
        text.Text = message;
        text.Foreground = Paint(tone == Tone.Bad ? "Brush.Danger" : tone == Tone.Neutral || tone == Tone.Busy ? "Brush.TextSecondary" : "Brush.Text");
        if (tone == Tone.Busy)
        {
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(600)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
            dot.BeginAnimation(OpacityProperty, pulse);
        }
        else
        {
            dot.BeginAnimation(OpacityProperty, null);
            dot.Opacity = 1;
        }
    }
}
