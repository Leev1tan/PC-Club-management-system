using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Cms.Setup.Core;
using Cms.Shared.Discovery;
using Cms.Shared.Enrollment;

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
    private readonly AddressOrigin _origin = new(); // every address that answered a search in this run
    private string? _checkedUrl;      // the last address that was checked, and the outcome
    private CheckOutcome? _checkedOutcome;
    private int _pcRun;               // a newer search or check makes an older answer stale
    private bool _settingText;
    private string _installedUrl = "";
    private EnrollProofResult? _installProof; // the proof of the code for this install (null: no code), and its address
    private string _installProofUrl = "";
    private bool _installProofFromSearch;     // the address answered a search: staff confirmed it (no proof)
    private string? _proofUrl;                // the address and the code of the last proof in the form (null: none)
    private string? _proofCode;
    private bool _statusShowsProof;           // the status line shows that proof result
    private readonly FormRefusal _refusal = new(); // the red refusal next to the main button, with its address and code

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
        foreach (var f in found) _origin.Remember(f.Url, f.From.ToString()); // all answers, also the ones not shown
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

    private void SetPcStatus(Tone tone, string message)
    {
        _statusShowsProof = false;
        SetStatus(StatusDot, StatusText, tone, message);
    }

    /// <summary>
    /// After an edit of the address or the code: a result for another address or code is stale. The red refusal next to the
    /// main button goes, for the code (Windows test 2026-12-01, LOW 5) and for a local address (Windows test 2026-12-03,
    /// defect 2; Core/FormRefusal). True when the status line still shows a stale proof result.
    /// </summary>
    private bool ClearStaleProof()
    {
        var shown = _refusal.Text;
        if (_refusal.ClearIfStale(ServerBox.Text, CodeBox.Text) && FormError.Text == shown) FormError.Text = "";
        if (_proofUrl == null || CodeCheck.ResultHolds(_proofUrl, _proofCode, ServerBox.Text, CodeBox.Text)) return false;
        _proofUrl = null;
        _proofCode = null;
        return _statusShowsProof;
    }

    private void UpdateModeHint()
    {
        if (!ServerAddress.TryNormalize(ServerBox.Text, out var url, out _))
        {
            ModeHint.Text = "";
            return;
        }
        // A local address: the agent would ignore it (Windows test 2026-12-01, LOW 2); the install refuses it
        var localError = ServerChoice.FixedAddressError(url, _found, CodeBox.Text);
        if (localError != null)
        {
            ModeHint.Text = localError;
            return;
        }
        // The confirmation is decided by content (Core/AddressOrigin), so the hint is too
        ModeHint.Text = ServerChoice.Hint(ServerChoice.UsesSearch(url, _found, CodeBox.Text), !string.IsNullOrWhiteSpace(CodeBox.Text),
            _origin.CodeNeedsConfirmation(url, CodeBox.Text));
    }

    private void ServerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearStaleProof(); // also for an address from the search; the status line changes below or with the check
        if (_settingText || !IsLoaded) return;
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

    private void CodeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ClearStaleProof())
            SetPcStatus(Tone.Neutral, CodeBox.Text.Trim().Length == 0
                ? "Press Check to test this address."
                : "The enrollment code changed. The setup checks it with the server when the install starts.");
        UpdateModeHint();
    }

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
        _refusal.Reset();
        if (!ServerAddress.TryNormalize(ServerBox.Text, out var url, out var error))
        {
            FormError.Text = error;
            ServerBox.Focus();
            return;
        }
        // Before the proof: a local address never gets the code, and the agent would ignore it (LOW 2)
        var localError = ServerChoice.FixedAddressError(url, _found, CodeBox.Text);
        if (localError != null)
        {
            FormError.Text = _refusal.Refuse(localError, url, CodeBox.Text); // goes when the address or the code changes
            ServerBox.Focus();
            ServerBox.SelectAll();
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
        var code = string.IsNullOrWhiteSpace(CodeBox.Text) ? null : CodeBox.Text.Trim();
        EnrollProofResult? proof = null;
        var fromSearch = false;
        if (code != null)
        {
            // Before the code goes to any address (found or typed), the server proves that it knows the code (phase 21,
            // Core/CodeCheck). The form is closed during the check, so the address and the code stay the checked ones.
            ++_pcRun; // a search or a check that still runs is stale now
            PcForm.IsEnabled = false;
            PrimaryButton.IsEnabled = false;
            SetPcStatus(Tone.Busy, "Checking the enrollment code with " + url + " ...");
            try { proof = await ServerCheck.ProveCodeAsync(url, code, TimeSpan.FromSeconds(6)); }
            finally
            {
                PcForm.IsEnabled = true;
                PrimaryButton.IsEnabled = true;
            }
            SetPcStatus(proof.Outcome == EnrollProofOutcome.Proven ? Tone.Ok : proof.Outcome == EnrollProofOutcome.Wrong ? Tone.Bad : Tone.Warn,
                CodeCheck.StatusText(proof, url));
            _proofUrl = url; // this result belongs to this address and this code (ClearStaleProof)
            _proofCode = code;
            _statusShowsProof = true;
            // By content: any address that answered a search in this run, whatever happened to the field (Core/AddressOrigin)
            fromSearch = _origin.CodeNeedsConfirmation(url, code);
            switch (CodeCheck.ForWindow(proof.Outcome, fromSearch))
            {
                case CodeAction.Refuse:
                    FormError.Text = _refusal.Refuse(CodeCheck.RefusedText, url, code);
                    CodeBox.Focus();
                    CodeBox.SelectAll();
                    return;
                case CodeAction.Confirm:
                    // No proof (an older server, no code on the server, a relay, or no answer): anybody on the network can
                    // answer the search, a player PC too; the code lets a device in without approval (security review
                    // 2026-11-30). Here staff decide.
                    var confirm = MessageBox.Show(this,
                        CodeCheck.ConfirmReason(proof) + "\n\n" +
                        "The enrollment code goes to " + url + (_origin.AnsweredFrom(url).Length > 0 ? " (the PC " + _origin.AnsweredFrom(url) + " answered the search)" : "") + ".\n\n" +
                        "Any PC on the network can answer the search. Send the code only if this is the address of your club server.\n\n" +
                        "Is this your club server?",
                        "PC Club setup", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (confirm != MessageBoxResult.Yes) return;
                    break;
            }
        }
        // A server that proved the code answers at this address
        if (proof?.Outcome != EnrollProofOutcome.Proven && !(ServerAddress.Same(_checkedUrl, url) && _checkedOutcome == CheckOutcome.Answers))
        {
            var answer = MessageBox.Show(this,
                "No club server answers at " + url + " now.\n\nInstall anyway? The PC connects when the server answers at this address.",
                "PC Club setup", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        var options = new PcInstallOptions
        {
            ServerUrl = ServerChoice.ScriptServerUrl(url, _found, code),
            EnrollmentCode = code,
            KioskMode = KioskCheck.IsChecked == true,
        };
        _installedUrl = options.ServerUrl ?? "";
        _installProof = proof;
        _installProofUrl = url;
        _installProofFromSearch = fromSearch;
        AdminPass1.Clear();
        AdminPass2.Clear();
        await RunInstallAsync(script => ScriptCommand.ForPc(script, options), password);
    }

    /// <summary>
    /// The proof result of this install stays visible on the progress page and goes into the window log, so the saved log
    /// has it like the quiet log (Windows test 2026-12-01, LOW 3: the progress view replaced the status line at once).
    /// </summary>
    private void ShowInstallProof()
    {
        ProofPanel.Visibility = _installProof != null ? Visibility.Visible : Visibility.Collapsed;
        if (_installProof == null) return;
        SetStatus(ProofDot, ProofText, _installProof.Outcome == EnrollProofOutcome.Proven ? Tone.Ok : Tone.Warn,
            CodeCheck.Note(_installProof, _installProofUrl, _installProofFromSearch));
        AppendLog(CodeCheck.LogLine(_installProof, _installProofUrl, _installProofFromSearch));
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
        if (_installProof != null)
        {
            var note = CodeCheck.Note(_installProof, _installProofUrl, _installProofFromSearch);
            if (_installProof.Outcome == EnrollProofOutcome.Proven) AddNote(note, "Brush.TextSecondary");
            else AddNote("Warning: " + note, "Brush.Warn");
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
