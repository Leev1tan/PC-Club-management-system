using Cms.Setup.Core;
using Cms.Shared.Enrollment;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>Core/CodeCheck: what the PC setup does with an enrollment code after the server proof (phase 21).</summary>
public class CodeCheckTests
{
    private static EnrollProofResult Result(EnrollProofOutcome outcome, string detail = "") => new(outcome, detail);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_proven_server_gets_the_code_without_a_question(bool fromSearch) =>
        Assert.Equal(CodeAction.Install, CodeCheck.ForWindow(EnrollProofOutcome.Proven, fromSearch));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_wrong_proof_refuses_the_code_for_a_found_and_for_a_typed_address(bool fromSearch) =>
        Assert.Equal(CodeAction.Refuse, CodeCheck.ForWindow(EnrollProofOutcome.Wrong, fromSearch));

    [Theory]
    [InlineData(EnrollProofOutcome.NotSupported)]
    [InlineData(EnrollProofOutcome.Failed)]
    public void Without_a_proof_the_window_does_what_it_did_before(EnrollProofOutcome outcome)
    {
        // Found address: the confirmation "Is this your club server?"; typed address: no question (v1.0.0-rc.2)
        Assert.Equal(CodeAction.Confirm, CodeCheck.ForWindow(outcome, fromSearch: true));
        Assert.Equal(CodeAction.Install, CodeCheck.ForWindow(outcome, fromSearch: false));
    }

    [Theory]
    [InlineData(EnrollProofOutcome.Proven, CodeAction.Install)]
    [InlineData(EnrollProofOutcome.Wrong, CodeAction.Refuse)]
    [InlineData(EnrollProofOutcome.NotSupported, CodeAction.Install)]
    [InlineData(EnrollProofOutcome.Failed, CodeAction.Install)]
    public void Quiet_mode_refuses_only_a_wrong_proof(EnrollProofOutcome outcome, CodeAction action) =>
        Assert.Equal(action, CodeCheck.ForQuiet(outcome));

    [Fact]
    public void The_exit_code_of_a_refused_code_is_3_and_not_one_of_the_other_codes()
    {
        Assert.Equal(3, CodeCheck.RefusedExitCode);
        Assert.DoesNotContain(CodeCheck.RefusedExitCode, new[] { 0, 1, 2 }); // OK, the install failed, cancelled or not started
    }

    [Fact]
    public void The_refusal_is_in_ukrainian_and_in_english()
    {
        var lines = CodeCheck.RefusedText.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal("Цей сервер не приймає цей код підключення.", lines[0]);
        Assert.Equal("This server does not accept this enrollment code.", lines[1]);
    }

    [Fact]
    public void The_quiet_log_line_says_what_happened_without_the_code()
    {
        Assert.StartsWith("ERROR: ", CodeCheck.QuietLine(Result(EnrollProofOutcome.Wrong)));
        Assert.Contains("does not accept this enrollment code", CodeCheck.QuietLine(Result(EnrollProofOutcome.Wrong)));
        Assert.StartsWith("WARNING: ", CodeCheck.QuietLine(Result(EnrollProofOutcome.NotSupported, "HTTP 401")));
        Assert.Contains("older", CodeCheck.QuietLine(Result(EnrollProofOutcome.NotSupported, "HTTP 401")));
        Assert.StartsWith("WARNING: ", CodeCheck.QuietLine(Result(EnrollProofOutcome.Failed, "HTTP 429")));
        Assert.Contains("HTTP 429", CodeCheck.QuietLine(Result(EnrollProofOutcome.Failed, "HTTP 429")));
        Assert.DoesNotContain("WARNING", CodeCheck.QuietLine(Result(EnrollProofOutcome.Proven)));
    }

    [Fact]
    public void The_confirmation_says_why_it_asks()
    {
        Assert.Contains("older", CodeCheck.ConfirmReason(Result(EnrollProofOutcome.NotSupported, "HTTP 404")));
        Assert.Contains("HTTP 500", CodeCheck.ConfirmReason(Result(EnrollProofOutcome.Failed, "HTTP 500")));
    }

    [Fact]
    public void Without_a_proof_the_texts_name_every_cause_of_the_missing_proof()
    {
        // A 404 also comes from a current server without an enrollment code and from a relay ("not_this_server"), not only
        // from an older server (Windows test 2026-12-01, LOW 4)
        var result = Result(EnrollProofOutcome.NotSupported, "HTTP 404");
        foreach (var text in new[] { CodeCheck.StatusText(result, "http://srv:5081"), CodeCheck.ConfirmReason(result), CodeCheck.QuietLine(result) })
        {
            Assert.Contains("an older server version", text);
            Assert.Contains("a server without an enrollment code", text);
            Assert.Contains("an address that is not the server's own", text);
            Assert.Contains("HTTP 404", text);
        }
    }

    [Fact]
    public void The_window_keeps_the_proof_result_for_the_progress_page_the_result_page_and_the_log()
    {
        // Windows test 2026-12-01, LOW 3: the progress view replaced the green line at once, and the saved log had no proof line
        const string url = "http://srv:5081";
        var proven = Result(EnrollProofOutcome.Proven);
        Assert.Equal("The club server at http://srv:5081 proved that it knows the enrollment code.", CodeCheck.Note(proven, url, fromSearch: false));
        Assert.Equal(CodeCheck.Note(proven, url, fromSearch: false), CodeCheck.LogLine(proven, url, fromSearch: false));

        foreach (var other in new[] { Result(EnrollProofOutcome.NotSupported, "HTTP 401"), Result(EnrollProofOutcome.Failed, "HTTP 429") })
        {
            var note = CodeCheck.Note(other, url, fromSearch: false);
            Assert.Contains(url, note);
            Assert.Contains(other.Detail, note);
            Assert.Contains("installs with the code", note);
            Assert.Equal("WARNING: " + note, CodeCheck.LogLine(other, url, fromSearch: false));
        }
    }

    [Fact]
    public void Without_a_proof_the_window_says_why_the_code_still_goes_to_the_address()
    {
        // The design limit of a typed address (Windows test 2026-12-01, LOW 1): staff see it on the progress page, on the
        // result page and in the saved log
        const string url = "http://10.0.0.5:8099";
        var noProof = Result(EnrollProofOutcome.NotSupported, "HTTP 404");
        var typed = CodeCheck.Note(noProof, url, fromSearch: false);
        Assert.Contains("because the address was typed", typed);
        Assert.Contains("A typed address gets the code without a proof", typed);
        Assert.Contains("change the enrollment code on the server", typed);
        Assert.Equal("WARNING: " + typed, CodeCheck.LogLine(noProof, url, fromSearch: false));

        var found = CodeCheck.Note(noProof, url, fromSearch: true);
        Assert.Contains("because you confirmed that this is your club server", found);
        Assert.DoesNotContain("typed", found);

        // A proven server: no limit text
        Assert.DoesNotContain("typed", CodeCheck.Note(Result(EnrollProofOutcome.Proven), url, fromSearch: false));
    }

    [Fact]
    public void Without_a_proof_the_quiet_log_says_that_the_server_address_gets_the_code()
    {
        var line = CodeCheck.QuietLine(Result(EnrollProofOutcome.NotSupported, "HTTP 404"));
        Assert.Contains("/server=", line);
        Assert.Contains("without a proof", line);
        Assert.Contains("change the enrollment code on the server", line);
    }

    [Fact]
    public void The_proof_result_in_the_form_belongs_to_the_checked_address_and_code()
    {
        // Windows test 2026-12-01, LOW 5: the red refusal stayed next to Update after the address was changed and checked
        const string url = "http://10.77.78.20:5081";
        Assert.True(CodeCheck.ResultHolds(url, "code-1", "10.77.78.20:5081", " code-1 ")); // the same address and code
        Assert.False(CodeCheck.ResultHolds(url, "code-1", "http://10.77.78.21:5081", "code-1")); // another address
        Assert.False(CodeCheck.ResultHolds(url, "code-1", "", "code-1"));
        Assert.False(CodeCheck.ResultHolds(url, "code-1", url, "code-2")); // another code
        Assert.False(CodeCheck.ResultHolds(url, "code-1", url, ""));
        Assert.False(CodeCheck.ResultHolds(null, null, url, "code-1")); // no result shown
    }

    [Fact]
    public void The_status_line_names_the_address()
    {
        Assert.Contains("http://srv:5081", CodeCheck.StatusText(Result(EnrollProofOutcome.Proven), "http://srv:5081"));
        Assert.Contains("knows the enrollment code", CodeCheck.StatusText(Result(EnrollProofOutcome.Proven), "http://srv:5081"));
        Assert.Contains("does not accept this enrollment code", CodeCheck.StatusText(Result(EnrollProofOutcome.Wrong), "http://srv:5081"));
    }
}
