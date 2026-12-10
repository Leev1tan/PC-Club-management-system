using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using Cms.Setup.Core;
using Cms.Shared.Discovery;

namespace Cms.Setup;

/// <summary>
/// The server setup: a check for another club server on the network, the advanced settings (port, time zone, database),
/// and a result page with the admin page address, the one-time setup code and the enrollment code (Copy buttons).
/// </summary>
public partial class MainWindow
{
    private ServerInstall _srvBefore = new();
    private int _installedPort = ServerAddress.DefaultPort;

    private void ServerInit()
    {
        Title = "PC Club setup - club server";
        HeaderTitle.Text = "Set up the club server";
        HeaderSubtitle.Text = "Installs the server and the admin page on this PC. The club PCs then find it on the network.";
        _srvBefore = ExistingInstall.ReadServer(SetupInfo.ServerPath);
        if (_srvBefore.Installed)
        {
            SrvUpdateBanner.Visibility = Visibility.Visible;
            SrvUpdateText.Text = "The club server is on this PC. This setup updates it to " + SetupInfo.Version + ". The data and the settings stay.";
            PrimaryButton.Content = "_Update";
        }
        PortBox.Text = (_srvBefore.HttpPort ?? ServerAddress.DefaultPort).ToString();
        if (_srvBefore.Postgres)
        {
            DbPostgres.IsChecked = true;
            PgHint.Text = "Empty: keep the PostgreSQL connection of the earlier install.";
        }
        PortBox.TextChanged += (_, _) => UpdatePlanText();
        UpdatePlanText();
    }

    private void UpdatePlanText()
    {
        var port = int.TryParse(PortBox.Text.Trim(), out var p) ? p : ServerAddress.DefaultPort;
        SrvPlanText.Text =
            "1. Installs the server in C:\\ClubServer as the Windows service ClubServer. It starts with Windows.\n" +
            "2. Keeps the club data in C:\\ProgramData\\PCClub" + (DbPostgres.IsChecked == true ? " (the database is on the PostgreSQL server)" : "") + ".\n" +
            "3. Opens the Windows firewall to the local subnet: TCP " + port + " for the admin page and the club PCs, UDP 5082 for the search of the club PCs.";
    }

    private async Task ServerLoadedAsync()
    {
        SetStatus(SrvScanDot, SrvScanText, Tone.Busy, "Looking for another club server on this network...");
        var found = await LanDiscovery.FindAsync(TimeSpan.FromSeconds(3));
        var own = LanDiscovery.LocalNetworks().Select(n => n.Address).ToList();
        var others = found.Where(f => !IPAddress.IsLoopback(f.From) && !own.Contains(f.From)).Select(f => f.Url).Distinct().ToList();
        if (others.Count == 0)
        {
            SetStatus(SrvScanDot, SrvScanText, Tone.Ok, "No other club server answers on this network.");
            return;
        }
        SetStatus(SrvScanDot, SrvScanText, Tone.Warn, "Another club server answers: " + string.Join(", ", others) + ".");
        OtherServerBanner.Visibility = Visibility.Visible;
        OtherServerText.Text = "Another club server answers on this network: " + string.Join(", ", others) +
                               ". A club needs one server. Install a second server only for a test, and only if you know why.";
    }

    private void AdvancedButton_Click(object sender, RoutedEventArgs e)
    {
        var show = AdvancedPanel.Visibility != Visibility.Visible;
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedButton.Content = show ? "Hide advanced settings" : "Show advanced settings";
    }

    private void Db_Changed(object sender, RoutedEventArgs e)
    {
        if (PgBox == null) return; // during InitializeComponent
        var pg = DbPostgres.IsChecked == true;
        PgBox.Visibility = pg ? Visibility.Visible : Visibility.Collapsed;
        PgHint.Visibility = pg ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlanText();
    }

    private async void StartServerInstall()
    {
        FormError.Text = "";
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            FormError.Text = "The port must be a number from 1 to 65535.";
            ShowAdvanced();
            PortBox.Focus();
            return;
        }
        if (port == LanDiscovery.Port)
        {
            FormError.Text = "Port 5082 is for the search of the club PCs. Use another port.";
            ShowAdvanced();
            PortBox.Focus();
            return;
        }
        string? secret = null;
        if (DbPostgres.IsChecked == true)
        {
            if (PgBox.Password.Trim().Length == 0 && !_srvBefore.Postgres)
            {
                FormError.Text = "Type the PostgreSQL connection, or choose the built-in database.";
                ShowAdvanced();
                PgBox.Focus();
                return;
            }
            secret = PgBox.Password.Trim().Length > 0 ? PgBox.Password.Trim() : null;
        }
        else if (_srvBefore.Postgres)
        {
            var answer = MessageBox.Show(this,
                "This server uses a PostgreSQL database now. With the built-in database it starts with NO club data.\n\nSwitch to the built-in database?",
                "PC Club setup", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            MessageBox.Show(this, "The setup cannot switch a PostgreSQL server to the built-in database. Run install-server.ps1 of the server zip for that.",
                "PC Club setup", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var options = new ServerInstallOptions
        {
            HttpPort = port,
            TimeZone = string.IsNullOrWhiteSpace(TimeZoneBox.Text) ? null : TimeZoneBox.Text.Trim(),
            UsePostgres = DbPostgres.IsChecked == true,
        };
        _installedPort = port;
        PgBox.Clear();
        await RunInstallAsync(script => ScriptCommand.ForServer(script, options), secret);
    }

    private void ShowAdvanced()
    {
        AdvancedPanel.Visibility = Visibility.Visible;
        AdvancedButton.Content = "Hide advanced settings";
    }

    private async Task ServerShowResultAsync(int exit)
    {
        if (!_succeeded)
        {
            ShowFailure(exit);
            return;
        }
        ResultTitle.Text = _srvBefore.Installed ? "The club server is updated" : "The club server is installed";
        ResultSubtitle.Text = "Checking that the server answers...";

        // 127.0.0.1, not localhost: the .NET Framework client tries ::1 first, the server listens on IPv4 only, and Windows
        // took more than 2 s to give up on ::1 (Windows test 2026-11-30: every check timed out, the server ran)
        HealthInfo? info = null;
        for (var i = 1; i <= 15 && info == null; i++) // the first start makes the database: up to about 30 s
        {
            ProgressText.Text = "Waiting for the server to answer" + (i > 1 ? " (" + i + ")" : "") + "...";
            var (outcome, health, _) = await ServerCheck.CheckAsync("http://127.0.0.1:" + _installedPort, TimeSpan.FromSeconds(3));
            if (outcome == CheckOutcome.Answers) info = health;
            else await Task.Delay(1000);
        }
        ResultSubtitle.Text = info != null
            ? "The server runs (version " + info.DisplayVersion + ") and starts with Windows."
            : "The server does not answer yet. Wait a minute, then open the admin page. If it still does not open, save the log.";

        var addresses = LanDiscovery.LocalNetworks().Select(n => n.Address).Where(a =>
        {
            var b = a.GetAddressBytes();
            return !IPAddress.IsLoopback(a) && !(b[0] == 169 && b[1] == 254);
        }).Select(a => "http://" + a + ":" + _installedPort).ToList();
        if (addresses.Count == 0) addresses.Add("http://localhost:" + _installedPort);
        AddValueRow("Admin page", addresses[0],
            addresses.Count > 1 ? "Other addresses of this PC: " + string.Join(", ", addresses.Skip(1)) + "." : "Open it on any PC of the club network.", open: true);

        if (_values.TryGetValue("setupCode", out var setupCode) && setupCode.Length > 0)
            AddValueRow("One-time setup code", setupCode, "Open the admin page and create the Owner account with this code. The code stops working when the Owner exists.");

        if (_values.TryGetValue("enrollmentToken", out var token) && token.Length > 0)
            AddValueRow("Enrollment code for the club PCs", token,
                "Type it in the PC setup of each gaming PC: the server then approves the PC at once. Keep it secret. Without it, approve each PC in the admin page under Devices.");
        else if (_values.ContainsKey("tokenKept"))
            AddNote("The enrollment code did not change. It is Devices:EnrollmentToken in C:\\ClubServer\\appsettings.json (administrators only).", "Brush.TextSecondary");

        AddWarnings();
        AddNote("Next: run " + SetupInfo.PcSetupFileName + " on each gaming PC. It finds this server by itself.");
    }
}
