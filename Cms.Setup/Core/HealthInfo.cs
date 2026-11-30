using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Cms.Setup.Core;

/// <summary>
/// The answer of GET /health of the club server: {"status":"healthy","version":"1.0.0.0","demoMode":false,...}
/// (Cms.Server/Program.cs). Null for another web server (a router page, a proxy error). DataContractJsonSerializer is
/// part of .NET Framework 4.8 and of .NET 8, so the setup needs no JSON library.
/// </summary>
public sealed class HealthInfo
{
    private HealthInfo(string status, string? version, bool demoMode)
    {
        Status = status;
        Version = version;
        DemoMode = demoMode;
    }

    public string Status { get; }
    public string? Version { get; }
    public bool DemoMode { get; }
    public bool IsHealthy => string.Equals(Status, "healthy", StringComparison.OrdinalIgnoreCase);

    /// <summary>"1.0.0.0" -> "1.0.0" (the assembly version has four parts; the release names three).</summary>
    public string DisplayVersion
    {
        get
        {
            var v = Version ?? "";
            return v.EndsWith(".0", StringComparison.Ordinal) && v.Split('.').Length == 4 ? v.Substring(0, v.Length - 2) : v;
        }
    }

    public static HealthInfo? Parse(string? body)
    {
        var text = (body ?? "").Trim();
        if (!text.StartsWith("{", StringComparison.Ordinal)) return null;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var dto = (Dto?)new DataContractJsonSerializer(typeof(Dto)).ReadObject(stream);
            if (dto?.Status == null || dto.Status.Length == 0) return null;
            return new HealthInfo(dto.Status, dto.Version, dto.DemoMode ?? false);
        }
        catch (SerializationException) { return null; }
        catch (InvalidCastException) { return null; }
        catch (System.Xml.XmlException) { return null; }
    }

    [DataContract]
    private sealed class Dto
    {
        [DataMember(Name = "status")] public string? Status { get; set; }
        [DataMember(Name = "version")] public string? Version { get; set; }
        [DataMember(Name = "demoMode")] public bool? DemoMode { get; set; }
    }
}
