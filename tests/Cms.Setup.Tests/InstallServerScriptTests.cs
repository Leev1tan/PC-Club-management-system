using System.Text.RegularExpressions;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// The firewall rules of install-server.ps1, which the server setup runs for an install and for an update. The rules of
/// v1.0.0 opened TCP 5081 and UDP 5082 to every network (audit v1.0.0, must fix 7).
/// </summary>
public sealed class InstallServerScriptTests
{
    [Fact]
    public void The_server_ports_are_open_to_the_local_subnet_only_also_after_an_update()
    {
        var script = File.ReadAllText(RepoFile("scripts/installer/install-server.ps1")).Replace("`\r\n", " ").Replace("`\n", " ");
        var rules = Regex.Matches(script, @"^\s*New-NetFirewallRule (?<args>[^\r\n]*)", RegexOptions.Multiline);

        Assert.Equal(2, rules.Count);
        foreach (Match rule in rules)
        {
            Assert.Contains("-RemoteAddress LocalSubnet", rule.Groups["args"].Value);
            // An update runs the same script: it removes the rule of the earlier version (by its name) before it adds the new one
            var name = Regex.Match(rule.Groups["args"].Value, "-DisplayName (\"[^\"]+\")").Groups[1].Value;
            var remove = script.IndexOf($"Remove-NetFirewallRule -DisplayName {name}", StringComparison.Ordinal);
            Assert.InRange(remove, 0, rule.Index);
        }
    }

    private static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ClubManagementSystem.sln"))) return Path.Combine(dir.FullName, relative);
        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
