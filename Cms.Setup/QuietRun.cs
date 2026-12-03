using System;
using System.Linq;
using System.Threading.Tasks;
using Cms.Setup.Core;

namespace Cms.Setup;

/// <summary>
/// "/quiet": the install without a window, for RMM tools and tests. The exit code is the exit code of the script (0 OK,
/// 1 the install failed), or 2 (a wrong option, no log file, another setup runs: the /log= file says which), or 3 (the
/// server does not accept the enrollment code: nothing is installed).
///   PC:     /server=&lt;address&gt; (a fixed address; a local one gives exit code 2) or none (search mode),
///           /code=&lt;enrollment code&gt;, /kiosk (an installed kiosk PC keeps kiosk mode without it). With /server= and
///           /code= the server must first prove that it knows the code (Core/CodeCheck): a wrong proof gives exit code 3;
///           an older server gets the code like before (the design limit of Core/CodeCheck: the log says so).
///   Server: /port=&lt;port&gt;, /timezone=&lt;zone&gt;
///   Both:   /log=&lt;file&gt; (the output of the script; the setup code and a new enrollment token are left out)
/// No ClubAdmin password: in a run without a console install-client.ps1 creates no ClubAdmin and says so.
/// A command line is visible to other programs, so the enrollment code of /code= is too. For a stricter setup run
/// install-client.ps1 of the agent zip.
/// </summary>
internal static class QuietRun
{
    public static bool IsQuiet(string[] args) => args.Any(a => Name(a) == "quiet");

    public static async Task<int> RunAsync(string[] args)
    {
        if (!QuietLog.TryOpen(Value(args, "log"), out var log)) return 2;

        var gate = new object();
        void Line(string raw)
        {
            var line = ScriptOutput.Parse(raw);
            if (line.Kind == LineKind.Marker && (line.Key == "setupCode" || line.Key == "enrollmentToken")) return;
            lock (gate) log?.WriteLine(raw);
        }

        using (log)
        {
            Line(QuietLog.Header(SetupInfo.Version, SetupInfo.Kind.ToString(), DateTime.Now));
            if (SetupInfo.Kind == SetupKind.Pc)
            {
                // An installed kiosk PC keeps kiosk mode, like in the window (Windows test 2026-11-30: without /kiosk the
                // script skipped its kiosk step, so the ClubUser password was not renewed and the kiosk was not checked)
                var before = ExistingInstall.ReadPc(SetupInfo.AgentPath, SetupInfo.LauncherPath);
                var options = new PcInstallOptions
                {
                    EnrollmentCode = Value(args, "code"),
                    KioskMode = args.Any(a => Name(a) == "kiosk") || before.Kiosk,
                };
                var server = Value(args, "server");
                if (server != null)
                {
                    if (!ServerAddress.TryNormalize(server, out var url, out var error))
                    {
                        Line("ERROR: /server: " + error);
                        return 2;
                    }
                    // The agent ignores a local address (Windows test 2026-12-01, LOW 2): a wrong option, like a bad address
                    var localError = ServerChoice.FixedAddressError(url, null, options.EnrollmentCode);
                    if (localError != null)
                    {
                        Line("ERROR: /server: " + localError);
                        return 2;
                    }
                    options.ServerUrl = url;
                    // Before the code goes to the server, the server proves that it knows the code (phase 21, Core/CodeCheck).
                    // Without /server= the agent searches the server and never sends the code to a found server.
                    if (!string.IsNullOrWhiteSpace(options.EnrollmentCode))
                    {
                        var proof = await ServerCheck.ProveCodeAsync(url, options.EnrollmentCode!.Trim(), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        Line(CodeCheck.QuietLine(proof));
                        if (CodeCheck.ForQuiet(proof.Outcome) == CodeAction.Refuse) return CodeCheck.RefusedExitCode;
                    }
                }
                return await ScriptRunner.RunAsync(script => ScriptCommand.ForPc(script, options), null, Line).ConfigureAwait(false);
            }

            var serverOptions = new ServerInstallOptions { TimeZone = Value(args, "timezone") };
            var port = Value(args, "port");
            if (port != null)
            {
                if (!int.TryParse(port, out var p) || p < 1 || p > 65535)
                {
                    Line("ERROR: /port must be a number from 1 to 65535.");
                    return 2;
                }
                serverOptions.HttpPort = p;
            }
            return await ScriptRunner.RunAsync(script => ScriptCommand.ForServer(script, serverOptions), null, Line).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A second setup in quiet mode does not start (App: exit code 2). It writes the reason to its /log= file, so an RMM tool
    /// can tell it from a wrong option (Windows test 2026-12-01, LOW 8).
    /// </summary>
    public static void WriteAnotherSetupRuns(string[] args) =>
        QuietLog.Write(Value(args, "log"), QuietLog.Header(SetupInfo.Version, SetupInfo.Kind.ToString(), DateTime.Now), QuietLog.AnotherSetupRuns);

    /// <summary>"/kiosk", "-kiosk" and "--kiosk" are the same; the name is not case-sensitive.</summary>
    private static string Name(string arg)
    {
        var a = arg.TrimStart('/', '-');
        var eq = a.IndexOf('=');
        return (eq >= 0 ? a.Substring(0, eq) : a).ToLowerInvariant();
    }

    private static string? Value(string[] args, string name)
    {
        foreach (var arg in args)
        {
            var a = arg.TrimStart('/', '-');
            var eq = a.IndexOf('=');
            if (eq > 0 && a.Substring(0, eq).Equals(name, StringComparison.OrdinalIgnoreCase)) return a.Substring(eq + 1);
        }
        return null;
    }
}
