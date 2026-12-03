using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>The /log= file of a quiet run, also for a second setup that does not start (Windows test 2026-12-01, LOW 8).</summary>
public sealed class QuietLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccms-quietlog-test-" + Guid.NewGuid().ToString("N"));

    public QuietLogTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Without_log_there_is_nothing_to_open()
    {
        Assert.True(QuietLog.TryOpen(null, out var writer));
        Assert.Null(writer);
        Assert.True(QuietLog.Write(null, "a line"));
    }

    [Fact]
    public void A_second_setup_writes_why_it_did_not_start()
    {
        // An RMM tool can now tell "another setup runs" from a wrong option: both exit with 2
        var path = Path.Combine(_root, "pc.log");
        File.WriteAllText(path, "the log of an earlier run\n");
        var header = QuietLog.Header("1.2.3", "Pc", new DateTime(2026, 12, 3, 7, 8, 9));

        Assert.True(QuietLog.Write(path, header, QuietLog.AnotherSetupRuns));

        Assert.Equal(new[] { "PC Club setup 1.2.3 (Pc), quiet run 2026-12-03 07:08:09", QuietLog.AnotherSetupRuns }, File.ReadAllLines(path));
        Assert.False(File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })); // no byte order mark
    }

    [Fact]
    public void The_reason_is_an_error_with_exit_code_2()
    {
        Assert.StartsWith("ERROR: Another PC Club setup runs on this PC.", QuietLog.AnotherSetupRuns);
        Assert.Contains("Nothing was installed (exit code 2)", QuietLog.AnotherSetupRuns);
    }

    [Fact]
    public void A_log_that_cannot_be_written_gives_false_and_no_exception()
    {
        Assert.False(QuietLog.TryOpen(_root, out var writer)); // a folder
        Assert.Null(writer);
        Assert.False(QuietLog.Write(Path.Combine(_root, "no-such-folder", "pc.log"), "a line"));
        Assert.False(QuietLog.Write("", "a line"));
    }
}
