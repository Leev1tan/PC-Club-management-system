using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>An update fills the fields from the earlier install (C:\ClubAgent, C:\ClubLauncher, C:\ClubServer).</summary>
public sealed class ExistingInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccms-setup-test-" + Guid.NewGuid().ToString("N"));
    private string Agent => Path.Combine(_root, "ClubAgent");
    private string Launcher => Path.Combine(_root, "ClubLauncher");
    private string Server => Path.Combine(_root, "ClubServer");

    public ExistingInstallTests()
    {
        Directory.CreateDirectory(Agent);
        Directory.CreateDirectory(Launcher);
        Directory.CreateDirectory(Server);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("http://localhost:5081")]
    [InlineData("http://127.0.0.1:8099")]
    public void A_local_address_of_an_earlier_install_is_search_mode(string url)
    {
        // The agent ignores it and searches the network, so the update shows what the agent really does (LOW 2)
        File.WriteAllText(Path.Combine(Agent, "appsettings.json"), "{\"Server\":{\"BaseUrl\":\"" + url + "\"}}");

        Assert.Null(ExistingInstall.ReadPc(Agent, Launcher).ServerUrl);
    }

    [Fact]
    public void A_new_pc_has_no_install()
    {
        var pc = ExistingInstall.ReadPc(Agent, Launcher);

        Assert.False(pc.Installed);
        Assert.Null(pc.ServerUrl);
        Assert.False(pc.Kiosk);
    }

    [Fact]
    public void An_installed_pc_with_a_fixed_address_and_kiosk_mode_is_read()
    {
        File.WriteAllText(Path.Combine(Agent, "Cms.Agent.Service.exe"), "x");
        // ConvertTo-Json of Windows PowerShell 5.1 with a UTF-8 BOM, other sections, arrays and nested objects
        File.WriteAllText(Path.Combine(Agent, "appsettings.json"),
            "\uFEFF{\n  \"Logging\": { \"LogLevel\": { \"Default\": \"Information\" } },\n  \"Server\": {\n    \"BaseUrl\": \"http://192.168.1.10:5081\",\n    \"Ports\": [1, 2]\n  },\n  \"Agent\": { \"HeartbeatSeconds\": 30 }\n}");
        File.WriteAllText(Path.Combine(Launcher, "kiosk.json"), "{\"KioskMode\":true}");

        var pc = ExistingInstall.ReadPc(Agent, Launcher);

        Assert.True(pc.Installed);
        Assert.Equal("http://192.168.1.10:5081", pc.ServerUrl);
        Assert.True(pc.Kiosk);
    }

    [Theory]
    [InlineData("{\"Server\":{\"BaseUrl\":\"\"}}")]
    [InlineData("{\"Server\":{}}")]
    [InlineData("not json")]
    public void An_installed_pc_in_search_mode_or_with_a_broken_file_has_no_address(string json)
    {
        File.WriteAllText(Path.Combine(Agent, "Cms.Agent.Service.exe"), "x");
        File.WriteAllText(Path.Combine(Agent, "appsettings.json"), json);

        var pc = ExistingInstall.ReadPc(Agent, Launcher);

        Assert.True(pc.Installed);
        Assert.Null(pc.ServerUrl);
    }

    [Fact]
    public void An_installed_server_gives_its_port()
    {
        File.WriteAllText(Path.Combine(Server, "Cms.Server.exe"), "x");
        File.WriteAllText(Path.Combine(Server, "appsettings.json"), "{\"Urls\":\"http://0.0.0.0:6000\",\"Discovery\":{\"Port\":5082}}");

        var server = ExistingInstall.ReadServer(Server);

        Assert.True(server.Installed);
        Assert.Equal(6000, server.HttpPort);
    }

    [Fact]
    public void An_installed_server_on_postgresql_is_marked()
    {
        File.WriteAllText(Path.Combine(Server, "Cms.Server.exe"), "x");
        File.WriteAllText(Path.Combine(Server, "appsettings.json"),
            "{\"Urls\":\"http://0.0.0.0:5081\",\"Database\":{\"Provider\":\"postgres\"},\"ConnectionStrings\":{\"DefaultConnection\":\"Host=db;Password=x\"}}");

        Assert.True(ExistingInstall.ReadServer(Server).Postgres);
    }

    [Fact]
    public void An_installed_server_on_the_built_in_database_is_not_postgresql()
    {
        File.WriteAllText(Path.Combine(Server, "Cms.Server.exe"), "x");
        File.WriteAllText(Path.Combine(Server, "appsettings.json"), "{\"Urls\":\"http://0.0.0.0:5081\",\"Database\":{\"Provider\":\"sqlite\"}}");

        Assert.False(ExistingInstall.ReadServer(Server).Postgres);
    }

    [Fact]
    public void A_new_server_has_no_port()
    {
        var server = ExistingInstall.ReadServer(Server);

        Assert.False(server.Installed);
        Assert.Null(server.HttpPort);
    }
}
