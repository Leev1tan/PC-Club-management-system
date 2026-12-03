using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace Cms.Setup.Core;

/// <summary>An earlier install of the club PC software.</summary>
public sealed class PcInstall
{
    public bool Installed { get; set; }
    /// <summary>
    /// The fixed server address of C:\ClubAgent\appsettings.json; null = search mode or not known. A local address
    /// (ServerAddress.IsLocal) is null too: the agent ignores it and searches.
    /// </summary>
    public string? ServerUrl { get; set; }
    /// <summary>C:\ClubLauncher\kiosk.json exists: install-client.ps1 -KioskMode ran.</summary>
    public bool Kiosk { get; set; }
}

/// <summary>An earlier install of the club server.</summary>
public sealed class ServerInstall
{
    public bool Installed { get; set; }
    /// <summary>The port of "Urls" in C:\ClubServer\appsettings.json ("http://0.0.0.0:5081").</summary>
    public int? HttpPort { get; set; }
    /// <summary>Database:Provider is "postgres" (install-server.ps1 -PostgresConnectionString ran).</summary>
    public bool Postgres { get; set; }
}

/// <summary>Reads an earlier install, so an update shows and keeps its settings. A broken file only loses that value.</summary>
public static class ExistingInstall
{
    public static PcInstall ReadPc(string agentPath, string launcherPath)
    {
        var pc = new PcInstall
        {
            Installed = File.Exists(Path.Combine(agentPath, "Cms.Agent.Service.exe")),
            Kiosk = File.Exists(Path.Combine(launcherPath, "kiosk.json")),
        };
        var settings = Read<AgentSettings>(Path.Combine(agentPath, "appsettings.json"));
        var url = settings?.Server?.BaseUrl;
        if (!string.IsNullOrWhiteSpace(url) && !ServerAddress.IsLocal(url)) pc.ServerUrl = url!.Trim();
        return pc;
    }

    public static ServerInstall ReadServer(string installPath)
    {
        var server = new ServerInstall { Installed = File.Exists(Path.Combine(installPath, "Cms.Server.exe")) };
        var settings = Read<ServerSettings>(Path.Combine(installPath, "appsettings.json"));
        server.Postgres = string.Equals(settings?.Database?.Provider, "postgres", StringComparison.OrdinalIgnoreCase);
        var urls = settings?.Urls;
        var m = Regex.Match(urls ?? "", @":(\d{1,5})(/|;|$)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var port) && port > 0 && port < 65536) server.HttpPort = port;
        return server;
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path); // drops a UTF-8 byte order mark (Windows PowerShell 5.1 writes one)
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            return new DataContractJsonSerializer(typeof(T)).ReadObject(stream) as T;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException || ex is InvalidCastException ||
                                   ex is System.Xml.XmlException)
        {
            return null;
        }
    }

    [DataContract]
    private sealed class AgentSettings
    {
        [DataMember(Name = "Server")] public ServerSection? Server { get; set; }
    }

    [DataContract]
    private sealed class ServerSection
    {
        [DataMember(Name = "BaseUrl")] public string? BaseUrl { get; set; }
    }

    [DataContract]
    private sealed class ServerSettings
    {
        [DataMember(Name = "Urls")] public string? Urls { get; set; }
        [DataMember(Name = "Database")] public DatabaseSection? Database { get; set; }
    }

    [DataContract]
    private sealed class DatabaseSection
    {
        [DataMember(Name = "Provider")] public string? Provider { get; set; }
    }
}
