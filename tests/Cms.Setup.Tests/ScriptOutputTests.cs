using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>The progress bar and the result page read the lines of the install scripts.</summary>
public class ScriptOutputTests
{
    [Fact]
    public void A_step_line_gives_the_step_and_the_count()
    {
        var line = ScriptOutput.Parse("[3/8] Stopping the agent and the lock screen...");

        Assert.Equal(LineKind.Step, line.Kind);
        Assert.Equal(3, line.Step);
        Assert.Equal(8, line.Of);
        Assert.Equal("Stopping the agent and the lock screen...", line.Text);
    }

    [Theory]
    [InlineData("WARNING: Could not register the task", LineKind.Warning, "Could not register the task")]
    [InlineData("ERROR: Agent files not found", LineKind.Error, "Agent files not found")]
    [InlineData("  RESULT: OK - the club PC software is updated", LineKind.Result, "OK - the club PC software is updated")]
    [InlineData("RESULT: FAILED (exit code 1)", LineKind.Result, "FAILED (exit code 1)")]
    [InlineData("   Admin 'ClubAdmin' already exists", LineKind.Text, "   Admin 'ClubAdmin' already exists")]
    [InlineData("[0/8] odd", LineKind.Text, "[0/8] odd")]
    [InlineData("[9/8] odd", LineKind.Text, "[9/8] odd")]
    public void Other_lines_are_sorted(string text, LineKind kind, string expected)
    {
        var line = ScriptOutput.Parse(text);

        Assert.Equal(kind, line.Kind);
        Assert.Equal(expected, line.Text);
    }

    [Fact]
    public void A_setup_line_gives_a_key_and_a_value()
    {
        var line = ScriptOutput.Parse("##cms-setup setupCode=AB12-CD34=x");

        Assert.Equal(LineKind.Marker, line.Kind);
        Assert.Equal("setupCode", line.Key);
        Assert.Equal("AB12-CD34=x", line.Value);
    }

    [Theory]
    [InlineData("##cms-setup")]
    [InlineData("##cms-setup novalue")]
    [InlineData("##cms-setup =x")]
    public void A_broken_setup_line_is_kept_out_of_the_log_but_gives_nothing(string text)
    {
        var line = ScriptOutput.Parse(text);

        Assert.Equal(LineKind.Marker, line.Kind);
        Assert.Null(line.Key);
    }

    [Fact]
    public void An_error_line_in_xml_becomes_plain_text()
    {
        // Windows PowerShell can write its error stream as CLIXML (seen on the test VMs, 2026-11-30)
        Assert.Empty(ScriptOutput.ErrorLines("#< CLIXML"));
        var lines = ScriptOutput.ErrorLines("<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
            "<S S=\"Error\">query : No User exists for *_x000D__x000A_</S><S S=\"Error\">At line:1 char:41 &lt;a&gt; &amp; b_x000D__x000A_</S>" +
            "<S S=\"Error\"> _x000D__x000A_</S></Objs>");

        Assert.Equal(new[] { "query : No User exists for *", "At line:1 char:41 <a> & b" }, lines);
    }

    [Fact]
    public void A_plain_error_line_stays_as_it_is()
    {
        Assert.Equal(new[] { "Something failed" }, ScriptOutput.ErrorLines("Something failed"));
        Assert.Empty(ScriptOutput.ErrorLines("   "));
    }

    [Fact]
    public void No_line_is_an_empty_text()
    {
        Assert.Equal(LineKind.Text, ScriptOutput.Parse(null).Kind);
        Assert.Equal("", ScriptOutput.Parse(null).Text);
    }
}
