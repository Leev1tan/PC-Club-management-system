using System.Text;
using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// The setup runs the tested install scripts through a small PowerShell wrapper (-EncodedCommand). Values are quoted for
/// PowerShell; a secret (ClubAdmin password, PostgreSQL connection) comes from standard input and is never in the command.
/// </summary>
public class ScriptCommandTests
{
    private const string Script = @"C:\Users\admin\AppData\Local\Temp\ccms-setup-1\install-client.ps1";

    [Fact]
    public void A_pc_in_search_mode_gets_AutoDiscovery_and_no_address()
    {
        var text = ScriptCommand.ForPc(Script, new PcInstallOptions { ServerUrl = null, KioskMode = true });

        Assert.Contains("$a.AutoDiscovery = $true", text);
        Assert.DoesNotContain("ServerUrl", text);
        Assert.Contains("$a.KioskMode = $true", text);
        Assert.DoesNotContain("EnrollmentToken", text);
    }

    [Fact]
    public void A_pc_with_a_fixed_address_and_a_code_gets_both()
    {
        var text = ScriptCommand.ForPc(Script, new PcInstallOptions { ServerUrl = "http://192.168.1.10:5081", EnrollmentCode = "abc-DEF_1" });

        Assert.Contains("$a.ServerUrl = 'http://192.168.1.10:5081'", text);
        Assert.Contains("$a.EnrollmentToken = 'abc-DEF_1'", text);
        Assert.DoesNotContain("AutoDiscovery", text);
        Assert.DoesNotContain("KioskMode", text);
    }

    [Fact]
    public void The_password_comes_from_standard_input()
    {
        var text = ScriptCommand.ForPc(Script, new PcInstallOptions { KioskMode = true });

        Assert.Contains("[Console]::In.ReadLine()", text);
        Assert.Contains("$a.AdminPassword = ConvertTo-SecureString", text);
        Assert.Contains("& '" + Script + "' @a", text);
        Assert.EndsWith("exit $LASTEXITCODE", text.TrimEnd());
        Assert.Contains("$env:CMS_SETUP_UI = '1'", text);
    }

    [Fact]
    public void Progress_records_are_off_so_no_xml_reaches_the_log()
    {
        // Windows PowerShell writes Write-Progress records of a script as "#< CLIXML" to a redirected error stream
        Assert.Contains("$ProgressPreference = 'SilentlyContinue'", ScriptCommand.ForPc(Script, new PcInstallOptions()));
        Assert.Contains("$ProgressPreference = 'SilentlyContinue'", ScriptCommand.ForServer(Script, new ServerInstallOptions()));
    }

    [Fact]
    public void A_quote_in_a_value_cannot_end_the_string()
    {
        var text = ScriptCommand.ForPc(@"C:\it's\install-client.ps1", new PcInstallOptions { EnrollmentCode = "a'; Remove-Item C:\\ -Recurse; '" });

        Assert.Contains("$a.EnrollmentToken = 'a''; Remove-Item C:\\ -Recurse; '''", text);
        Assert.Contains(@"& 'C:\it''s\install-client.ps1' @a", text);
    }

    [Fact]
    public void A_server_gets_its_port_and_time_zone_and_the_connection_from_standard_input()
    {
        var text = ScriptCommand.ForServer(@"C:\t\install-server.ps1", new ServerInstallOptions { HttpPort = 6000, TimeZone = "Europe/Kyiv", UsePostgres = true });

        Assert.Contains("$a.HttpPort = 6000", text);
        Assert.Contains("$a.TimeZone = 'Europe/Kyiv'", text);
        Assert.Contains("$a.PostgresConnectionString = $secret", text);
        Assert.DoesNotContain("Host=", text);
    }

    [Fact]
    public void A_server_with_the_defaults_gets_no_parameters()
    {
        var text = ScriptCommand.ForServer(@"C:\t\install-server.ps1", new ServerInstallOptions());

        Assert.DoesNotContain("HttpPort", text);
        Assert.DoesNotContain("TimeZone", text);
        Assert.DoesNotContain("PostgresConnectionString", text);
    }

    [Fact]
    public void The_arguments_carry_the_command_as_utf16_base64()
    {
        var args = ScriptCommand.PowerShellArguments("Write-Host 'ü'");

        Assert.StartsWith("-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand ", args);
        var encoded = args.Substring(args.LastIndexOf(' ') + 1);
        Assert.Equal("Write-Host 'ü'", Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
    }
}
