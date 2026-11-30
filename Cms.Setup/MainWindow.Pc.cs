using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Cms.Setup.Core;
using Cms.Shared.Discovery;

namespace Cms.Setup;

/// <summary>
/// The PC setup: the club server address with the search and the check next to it, the enrollment code, kiosk mode and
/// the ClubAdmin password. The address rule (search mode or a fixed address) is Core/ServerChoice.
/// </summary>
public partial class MainWindow
{
    private PcInstall _pcBefore = new();
    private bool _adminExists;
    private string? _found;           // the normalised URL that the search found
    private readonly AddressOrigin _origin = new(); // the field text came from the search (until staff edit it)
    private string? _checkedUrl;      // the last address that was checked, and the outcome
    private CheckOutcome? _checkedOutcome;
    private int _pcRun;               // a newer search or check makes an older answer stale
    private bool _settingText;
    private string _installedUrl = "";

    private void PcInit()
    {
        Title = "PC Club setup - gaming PC";
        HeaderTitle.Text = "Set up this gaming PC";
        HeaderSubtitle.Text = "Installs the club agent and the lock screen. The PC then shows in the admin page.";
        _pcBefore = ExistingInstall.ReadPc(SetupInfo.AgentPath, SetupInfo.LauncherPath);
        _adminExists = SetupInfo.LocalUserExists("ClubAdmin");
        if (_pcBefore.Installed)
        {
            PcUpdateBanner.Visibility = Visibility.Visible;
            var version = FileVersion(System.IO.Path.Combine(SetupInfo.AgentPath, "Cms.Agent.Service.exe"));
            PcUpdateText.Text = "The club software is on this PC" + (version != null ? " (version " + version + ")" : "") +
                                ". This setup updates it to " + SetupInfo.Version + ". The settings stay.";
            PrimaryButton.Content = "_Update";
        }
        KioskCheck.IsChecked = !_pcBefore.Installed || _pcBefore.Kiosk;
        if (_pcBefore.Kiosk)
        {
            KioskCheck.IsEnabled = false;
            KioskHint.Text = "Kiosk mode is on, and the update keeps it. The player account ClubUser signs in by itself; staff leave the kiosk with Ctrl+Alt+Del, Switch user, ClubAdmin.";
        }
        UpdateAdminPanel();
        ServerBox.Focus();
    }

    private async Task PcLoadedAsync()
    {
        if (_pcBefore.ServerUrl != null)
        {
            SetServerText(_pcBefore.ServerUrl);
            _origin.FromEarlierInstall();
            if (await CheckServerAsync(CheckSource.Kept)) return;
            await SearchAsync("The address of the earlier install does not answer. ");
            return;
        }
        await SearchAsync(null);
    }

    private enum CheckSource { Search, Kept, Typed }

    private async Task SearchAsync(string? prefix)
    {
        var run = ++_pcRun;
        SetPcStatus(Tone.Busy, (prefix ?? "") + "Searching the club server on this network...");
        SearchButton.IsEnabled = false;
        var found = await LanDiscovery.FindAsync(TimeSpan.FromSeconds(3));
        SearchButton.IsEnabled = true;
        if (run != _pcRun) return;

        var urls = found.Select(f => ServerAddress.TryNormalize(f.Url, out var u, out _) ? u : null).Where(u => u != null).Select(u => u!)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (urls.Count == 0)
        {
            _found = null;
            SetPcStatus(Tone.Warn, (prefix ?? "") + "No club server answered on this network. Type the server address, then press Check.");
            UpdateModeHint();
            ServerBox.Focus();
            ServerBox.SelectAll();
            return;
        }
        _found = urls[0];
        SetServerText(urls[0]);
        _origin.FromSearch(urls[0], found.FirstOrDefault(f => ServerAddress.Same(f.Url, urls[0]))?.From.ToString() ?? "");
        await CheckServerAsync(CheckSource.Search, urls.Count > 1 ? " Other servers that answered: " + string.Join(", ", urls.Skip(1)) + "." : "");
    }

    /// <summary>GET /health of the address in the field. True when a club server answers.</summary>
    private async Task<bool> CheckServerAsync(CheckSource source, string extra = "")
    {
        if (!ServerAddress.TryNormalize(ServerBox.Text, out var url, out var error))
        {
            SetPcStatus(Tone.Bad, error);
            return false;
        }
        var run = ++_pcRun;
        SetPcStatus(Tone.Busy, "Checking " + url + " ...");
        CheckButton.IsEnabled = false;
        // 6 s: a host name can resolve to IPv6 first, and the server listens on IPv4 only; Windows needs about 2 s to give up on
        // an address that refuses (Windows test 2026-11-30)
        var (outcome, info, detail) = await ServerCheck.CheckAsync(url, TimeSpan.FromSeconds(6));
        CheckButton.IsEnabled = true;
        if (run != _pcRun) return false;
        _checkedUrl = url;
        _checkedOutcome = outcome;

        switch (outcome)
        {
            case CheckOutcome.Answers:
                var what = source switch
                {
                    CheckSource.Search => "Found on this network",
                    CheckSource.Kept => "The address of the earlier install answers",
                    _ => "A club server answers at this address",
                };
                var version = info!.DisplayVersion.Length > 0 ? " (server " + info.DisplayVersion + ")" : "";
                if (info.DemoMode) SetPcStatus(Tone.Warn, what + version + ". It is a DEMO server: its data is reset often." + extra);
                else SetPcStatus(Tone.Ok, what + version + "." + extra);
                break;
            case CheckOutcome.NotAClubServer:
                SetPcStatus(Tone.Bad, "Something answers at " + url + ", but it is not a club server (" + detail + "). Check the address and the port.");
                break;
            default:
                SetPcStatus(Tone.Bad, source == CheckSource.Search
                    ? "The server answered the search, but " + url + " does not answer (" + detail + "). Open TCP port 5081 in the firewall of the server PC."
                    : "No answer at " + url + " (" + detail + "). Check the address, and that the club server runs.");
                break;
        }
        UpdateModeHint();
        return outcome == CheckOutcome.Answers;
    }

    private void SetServerText(string url)
    {
        _settingText = true;
        ServerBox.Text = url;
        ServerBox.CaretIndex = url.Length;
        _settingText = false;
        UpdateModeHint();
    }

    private void SetPcStatus(Tone tone, string message) => SetStatus(StatusDot, StatusText, tone, message);

    private void UpdateModeHint()
    {
        if (!ServerAddress.TryNormalize(ServerBox.Text, out var url, out _))
        {
            ModeHint.Text = "";
            return;
        }
        if (ServerChoice.UsesSearch(url, _found, CodeBox.Text))
            ModeHint.Text = "This PC finds the server by itself, also when the server gets a new address.";
        else if (_found != null && ServerAddress.Same(url, _found))
            ModeHint.Text = "With an enrollment code, this PC always uses this address. Check that it is the address of your club server: the code goes there.";
        else
            ModeHint.Text = "This PC always uses this address.";
    }

    private void ServerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingText || !IsLoaded) return;
        _origin.EditedByStaff(); // typed by staff: not from the search any more
        ++_pcRun; // an answer for the old text is stale now
        if (ServerBox.Text.Trim().Length == 0) SetPcStatus(Tone.Neutral, "Type the server address, or press Search again.");
        else SetPcStatus(Tone.Neutral, "Press Check to test this address.");
        UpdateModeHint();
    }

    private async void ServerBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true; // Enter in the address field checks the address, it does not start the install
        await CheckServerAsync(CheckSource.Typed);
    }

    private async void CheckButton_Click(object sender, RoutedEventArgs e) =>
        await CheckServerAsync(_found != null && ServerAddress.Same(ServerBox.Text, _found) ? CheckSource.Search : CheckSource.Typed);

    private async void SearchButton_Click(object sender, RoutedEventArgs e) => await SearchAsync(null);

    private void CodeBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateModeHint();

    private void KioskCheck_Changed(object sender, RoutedEventArgs e) => UpdateAdminPanel();

    private void AdminPass_Changed(object sender, RoutedEventArgs e) => FormError.Text = "";

    private void UpdateAdminPanel()
    {
        if (AdminPanel == null) return; // during InitializeComponent
        AdminPanel.Visibility = KioskCheck.IsChecked == true && !_adminExists ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StartPcInstall()
    {
        FormError.Text = "";
        if (!ServerAddress.TryNormalize(ServerBox.Text, out var url, out var error))
        {
            FormError.Text = error;
            ServerBox.Focus();
            return;
        }
        string? password = null;
        if (AdminPanel.Visibility == Visibility.Visible)
        {
            if (AdminPass1.Password.Length < 8)
            {
                FormError.Text = "The ClubAdmin password needs at least 8 characters.";
                AdminPass1.Focus();
                return;
            }
            if (AdminPass1.Password != AdminPass2.Password)
            {
                FormError.Text = "The two ClubAdmin passwords are not the same.";
                AdminPass2.Focus();
                return;
            }
            password = AdminPass1.Password;
        }
        // _origin, not _found: a later search that found nothing clears _found, but the field keeps the searched text
        if (_origin.CodeNeedsConfirmation(url, CodeBox.Text))
        {
            // Anybody on the network can answer the search, a player PC too; the code lets a device in without approval
            // (security review 2026-11-30). The agent never sends the code to a found server; here staff decide.
            var confirm = MessageBox.Show(this,
                "The enrollment code goes to " + url + (_origin.SearchFrom.Length > 0 ? " (the PC " + _origin.SearchFrom + " answered the search)" : "") + ".\n\n" +
                "Any PC on the network can answer the search. Send the code only if this is the address of your club server.\n\n" +
                "Is this your club server?",
                "PC Club setup", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
        }
        if (!(ServerAddress.Same(_checkedUrl, url) && _checkedOutcome == CheckOutcome.Answers))
        {
            var answer = MessageBox.Show(this,
                "No club server answers at " + url + " now.\n\nInstall anyway? The PC connects when the server answers at this address.",
                "PC Club setup", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        var options = new PcInstallOptions
        {
            ServerUrl = ServerChoice.ScriptServerUrl(url, _found, CodeBox.Text),
            EnrollmentCode = string.IsNullOrWhiteSpace(CodeBox.Text) ? null : CodeBox.Text.Trim(),
            KioskMode = KioskCheck.IsChecked == true,
        };
        _installedUrl = options.ServerUrl ?? "";
        AdminPass1.Clear();
        AdminPass2.Clear();
        await RunInstallAsync(script => ScriptCommand.ForPc(script, options), password);
    }

    private Task PcShowResultAsync(int exit)
    {
        if (!_succeeded)
        {
            ShowFailure(exit);
            return Task.CompletedTask;
        }
        ResultTitle.Text = _pcBefore.Installed ? "The club software is updated" : "This PC is ready";
        ResultSubtitle.Text = _installedUrl.Length == 0
            ? "The PC finds the club server by itself."
            : "The PC uses the club server at " + _installedUrl + ".";

        if (!_pcBefore.Installed)
        {
            AddNote(string.IsNullOrWhiteSpace(CodeBox.Text)
                ? "Next: approve this PC in the admin page, under Devices. It waits there as a new PC."
                : "The server approves this PC at once with the enrollment code. It shows in the admin page under Devices.");
        }
        if (KioskCheck.IsChecked == true) AddNote("Unlock with the staff PIN: Ctrl+Shift+U on the lock screen. Set the PIN in the admin page, under Settings.", "Brush.TextSecondary");
        if (_values.TryGetValue("adminMissing", out _))
            AddNote("No ClubAdmin account was made. Create a local administrator for the staff before you need to leave the kiosk.", "Brush.Warn");
        AddWarnings();

        _values.TryGetValue("restart", out var restart);
        if (restart == "needed")
        {
            AddNote("Restart the PC to start the lock screen" + (KioskCheck.IsChecked == true ? " and kiosk mode." : "."), "Brush.Warn");
            AddButtonRow("Restart now", () =>
            {
                try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5 /c \"PC Club setup: restart\"") { UseShellExecute = false, CreateNoWindow = true }); }
                catch (System.ComponentModel.Win32Exception) { }
                Close();
            });
        }
        else if (restart == "agent")
        {
            AddNote("ClubUser was signed out. The agent restarts this PC about 2 minutes after the last user signs out.", "Brush.TextSecondary");
        }
        else
        {
            AddNote("No restart is needed.", "Brush.TextSecondary");
        }
        return Task.CompletedTask;
    }

    private static string? FileVersion(string path)
    {
        try { return System.IO.File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0] : null; }
        catch (Exception) { return null; }
    }
}
