using System.IO.Compression;
using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>The setup unpacks its embedded payload.zip into a new folder of its own; no entry may land outside it.</summary>
public sealed class PayloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccms-payload-test-" + Guid.NewGuid().ToString("N"));

    public PayloadTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MemoryStream Zip(params (string Name, string Text)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void The_payload_is_unpacked_with_its_folders()
    {
        var dest = Path.Combine(_root, "out");

        Payload.Extract(Zip(("agent/Cms.Agent.Service.exe", "a"), ("install-client.ps1", "s"), ("launcher/", "")), dest);

        Assert.Equal("a", File.ReadAllText(Path.Combine(dest, "agent", "Cms.Agent.Service.exe")));
        Assert.Equal("s", File.ReadAllText(Path.Combine(dest, "install-client.ps1")));
        Assert.True(Directory.Exists(Path.Combine(dest, "launcher")));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("agent/../../evil.txt")]
    [InlineData("/evil.txt")]
    public void An_entry_outside_the_folder_stops_the_unpack(string name)
    {
        var dest = Path.Combine(_root, "out");

        Assert.Throws<InvalidDataException>(() => Payload.Extract(Zip(("ok.txt", "1"), (name, "x")), dest));

        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
        Assert.False(File.Exists("/evil.txt"));
    }

    [Fact]
    public void The_folder_must_be_new()
    {
        var dest = Path.Combine(_root, "out");
        Directory.CreateDirectory(dest);

        Assert.Throws<IOException>(() => Payload.Extract(Zip(("ok.txt", "1")), dest));
    }
}
