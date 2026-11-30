using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Cms.Setup.Core;

namespace Cms.Setup;

/// <summary>
/// "/quiet": the install without a window, for RMM tools and tests. The exit code is the exit code of the script (0 OK).
///   PC:     /server=&lt;address&gt; (a fixed address) or none (search mode), /code=&lt;enrollment code&gt;, /kiosk (an
///           installed kiosk PC keeps kiosk mode without it)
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
        StreamWriter? log = null;
        var logPath = Value(args, "log");
        try
        {
            if (logPath != null) log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            return 2;
        }

        var gate = new object();
        void Line(string raw)
        {
            var line = ScriptOutput.Parse(raw);
            if (line.Kind == LineKind.Marker && (line.Key == "setupCode" || line.Key == "enrollmentToken")) return;
            lock (gate) log?.WriteLine(raw);
        }

        using (log)
        {
            Line("PC Club setup " + SetupInfo.Version + " (" + SetupInfo.Kind + "), quiet run " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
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
                    options.ServerUrl = url;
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
