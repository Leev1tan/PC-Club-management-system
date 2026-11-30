using System;
using System.Text;

namespace Cms.Setup.Core;

/// <summary>What the PC setup gives install-client.ps1.</summary>
public sealed class PcInstallOptions
{
    /// <summary>A fixed server address (-ServerUrl), or null for search mode (-AutoDiscovery).</summary>
    public string? ServerUrl { get; set; }
    public string? EnrollmentCode { get; set; }
    public bool KioskMode { get; set; }
}

/// <summary>What the server setup gives install-server.ps1. Null = the default of the script (or the value of an earlier install).</summary>
public sealed class ServerInstallOptions
{
    public int? HttpPort { get; set; }
    public string? TimeZone { get; set; }
    /// <summary>True: the PostgreSQL connection string comes from standard input (it holds a password).</summary>
    public bool UsePostgres { get; set; }
}

/// <summary>
/// The PowerShell text that runs an install script for the setup window. The setup starts
/// <c>powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand &lt;this text&gt;</c> and writes one
/// line to standard input: the secret (ClubAdmin password or PostgreSQL connection string) or an empty line. So a
/// secret is never on a command line (other programs can read command lines). CMS_SETUP_UI=1 makes the scripts print
/// "##cms-setup key=value" lines for the result page. The exit code of the script is the exit code of PowerShell.
/// </summary>
public static class ScriptCommand
{
    public static string ForPc(string scriptPath, PcInstallOptions o)
    {
        var sb = Begin();
        if (o.ServerUrl == null) sb.Append("$a.AutoDiscovery = $true\n");
        else sb.Append("$a.ServerUrl = ").Append(Quote(o.ServerUrl)).Append('\n');
        if (!string.IsNullOrWhiteSpace(o.EnrollmentCode)) sb.Append("$a.EnrollmentToken = ").Append(Quote(o.EnrollmentCode!.Trim())).Append('\n');
        if (o.KioskMode) sb.Append("$a.KioskMode = $true\n");
        sb.Append("if ($secret) { $a.AdminPassword = ConvertTo-SecureString $secret -AsPlainText -Force }\n");
        return End(sb, scriptPath);
    }

    public static string ForServer(string scriptPath, ServerInstallOptions o)
    {
        var sb = Begin();
        if (o.HttpPort is int port) sb.Append("$a.HttpPort = ").Append(port).Append('\n');
        if (!string.IsNullOrWhiteSpace(o.TimeZone)) sb.Append("$a.TimeZone = ").Append(Quote(o.TimeZone!.Trim())).Append('\n');
        if (o.UsePostgres) sb.Append("if ($secret) { $a.PostgresConnectionString = $secret }\n");
        return End(sb, scriptPath);
    }

    public static string PowerShellArguments(string command) =>
        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

    /// <summary>A PowerShell single-quoted string: inside it only ' is special, and '' stands for one '.</summary>
    public static string Quote(string value) => "'" + value.Replace("\0", "").Replace("'", "''") + "'";

    private static StringBuilder Begin() => new StringBuilder()
        .Append("$ErrorActionPreference = 'Stop'\n")
        .Append("$ProgressPreference = 'SilentlyContinue'\n") // progress records reach a redirected error stream as "#< CLIXML"
        .Append("try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { }\n")
        .Append("$env:CMS_SETUP_UI = '1'\n")
        .Append("$secret = [Console]::In.ReadLine()\n")
        .Append("$a = @{}\n");

    private static string End(StringBuilder sb, string scriptPath) => sb
        .Append("Remove-Variable secret\n")
        .Append("& ").Append(Quote(scriptPath)).Append(" @a\n")
        .Append("exit $LASTEXITCODE\n")
        .ToString();
}
