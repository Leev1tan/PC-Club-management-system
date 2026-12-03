using Cms.Shared.Enrollment;

namespace Cms.Setup.Core;

public enum CodeAction
{
    /// <summary>Install with the enrollment code.</summary>
    Install,
    /// <summary>Ask staff first: "Is this your club server?" (the window only).</summary>
    Confirm,
    /// <summary>No install with this code: the server does not know it.</summary>
    Refuse,
}

/// <summary>
/// What the PC setup does with an enrollment code after the server proof (phase 21, Cms.Shared.Enrollment). Before the code
/// goes to an address (found by the search or typed), the setup asks the server for a proof with a new nonce:
///   Proven       install with the code; no confirmation (the server knows the code already)
///   Wrong        no install with the code: the red text in Ukrainian and English; quiet mode exits with 3
///   NotSupported no proof endpoint: an older server (401), a server without an enrollment code (404), or an address that
///                is not the server's own, for example a relay (404 "not_this_server"). The behaviour of v1.0.0-rc.2, so a
///                found address needs the confirmation of staff and a typed address does not; quiet mode installs
///   Failed       no usable answer (no connection, 429, 5xx): the same as NotSupported. The agent checks the proof again
///                before it sends the code (Cms.Client.EnrollmentTokenGuard)
/// A false server can always answer 404 and so get the old confirmation; the proof removes the question only where the
/// server proves the code.
/// DESIGN LIMIT (Windows test 2026-12-01, LOW 1; kept by the ruling of the product owner): a TYPED address (the window),
/// /server= (quiet mode) and -ServerUrl (the agent) that gives no proof gets the code with no question, like v1.0.0-rc.2.
/// So a relay of the server at a typed address (404 not_this_server) gets the code too. The setup says so in the hint
/// before the click (ServerChoice.Hint), on the progress and the result page and in the log (Note, LogLine, QuietLine).
/// A strict option (the code only after a proof) needs all club servers with the proof endpoint first.
/// </summary>
public static class CodeCheck
{
    /// <summary>Quiet mode: the server does not accept the enrollment code (0 OK, 1 the install failed, 2 cancelled or not started).</summary>
    public const int RefusedExitCode = 3;

    /// <summary>The red text of the window. The setup window is in English; this text is in Ukrainian and English.</summary>
    public const string RefusedText = "Цей сервер не приймає цей код підключення.\nThis server does not accept this enrollment code.";

    /// <summary>
    /// Why a server gives no proof (EnrollProofOutcome.NotSupported). A 404 also comes from a current server without an
    /// enrollment code and from a relay of the server (Windows test 2026-12-01, LOW 4), so the text names all three causes.
    /// </summary>
    public const string NoProofCauses = "an older server version, a server without an enrollment code, or an address that is not the server's own";

    public static CodeAction ForWindow(EnrollProofOutcome outcome, bool fromSearch) => outcome switch
    {
        EnrollProofOutcome.Proven => CodeAction.Install,
        EnrollProofOutcome.Wrong => CodeAction.Refuse,
        _ => fromSearch ? CodeAction.Confirm : CodeAction.Install,
    };

    public static CodeAction ForQuiet(EnrollProofOutcome outcome) =>
        outcome == EnrollProofOutcome.Wrong ? CodeAction.Refuse : CodeAction.Install;

    /// <summary>
    /// True while a proof result in the form (the status line, the red refusal next to the main button) still belongs to the
    /// form: the same address (normalised) and the same code as the check. An edit of the address or the code, or a new
    /// address from the search, makes it stale (Windows test 2026-12-01, LOW 5: the refusal stayed after the address was
    /// changed and checked).
    /// </summary>
    public static bool ResultHolds(string? checkedUrl, string? checkedCode, string? addressText, string? codeText) =>
        checkedUrl != null && checkedCode != null && ServerAddress.Same(checkedUrl, addressText) &&
        string.Equals(checkedCode.Trim(), (codeText ?? "").Trim(), System.StringComparison.Ordinal);

    /// <summary>The status line under the address after the check.</summary>
    public static string StatusText(EnrollProofResult result, string url) => result.Outcome switch
    {
        EnrollProofOutcome.Proven => "The club server at " + url + " knows the enrollment code.",
        EnrollProofOutcome.Wrong => "The server at " + url + " does not accept this enrollment code. Check the code and the address.",
        EnrollProofOutcome.NotSupported => "The server at " + url + " cannot prove that it knows the enrollment code (" + NoProofCauses + ", " + result.Detail + ").",
        _ => "The check of the enrollment code at " + url + " did not work (" + result.Detail + ").",
    };

    /// <summary>The first paragraph of the confirmation: why the setup asks.</summary>
    public static string ConfirmReason(EnrollProofResult result) => result.Outcome == EnrollProofOutcome.NotSupported
        ? "The server cannot prove that it knows the enrollment code (" + NoProofCauses + ", " + result.Detail + ")."
        : "The server did not prove that it knows the enrollment code (" + result.Detail + ").";

    /// <summary>
    /// The proof result of an install with the code, for the window: on the progress page, on the result page and (with
    /// LogLine) in the window log, so staff see it and the saved log has it (Windows test 2026-12-01, LOW 3: the progress view
    /// replaced the status line at once, and the saved log had no proof line). A wrong proof never installs, so it has no
    /// note. It never holds the code.
    /// </summary>
    /// <param name="fromSearch">The address answered a search in this run, so staff confirmed it (ForWindow: Confirm); false:
    /// a typed address, which gets the code without a proof (the design limit above).</param>
    public static string Note(EnrollProofResult result, string url, bool fromSearch) => result.Outcome switch
    {
        EnrollProofOutcome.Proven => "The club server at " + url + " proved that it knows the enrollment code.",
        EnrollProofOutcome.Wrong => "The server at " + url + " does not accept this enrollment code.",
        EnrollProofOutcome.NotSupported => "The server at " + url + " cannot prove that it knows the enrollment code (" + NoProofCauses + ", " +
                                           result.Detail + "). " + (fromSearch
                                               ? "The setup installs with the code, because you confirmed that this is your club server."
                                               : "The setup installs with the code, because the address was typed. A typed address gets the code " +
                                                 "without a proof, like before. If this is not the address of your club server, change the " +
                                                 "enrollment code on the server."),
        _ => "The check of the enrollment code at " + url + " did not work (" + result.Detail + "). The setup installs with the code; " +
             "the agent checks the server again before it sends the code.",
    };

    /// <summary>The line of Note in the window log: "WARNING: " in front when the server did not prove the code.</summary>
    public static string LogLine(EnrollProofResult result, string url, bool fromSearch) =>
        (result.Outcome == EnrollProofOutcome.Proven ? "" : "WARNING: ") + Note(result, url, fromSearch);

    /// <summary>The line in the log of a quiet run. It never holds the code.</summary>
    public static string QuietLine(EnrollProofResult result) => result.Outcome switch
    {
        EnrollProofOutcome.Proven => "The server proved that it knows the enrollment code.",
        EnrollProofOutcome.Wrong => "ERROR: This server does not accept this enrollment code. Nothing was installed (exit code " + RefusedExitCode + ").",
        EnrollProofOutcome.NotSupported => "WARNING: The server cannot prove that it knows the enrollment code (" + NoProofCauses + ", " +
                                           result.Detail + "). The setup installs with the code, like before: the address of /server= " +
                                           "gets the code without a proof. If this is not the address of your club server, change the " +
                                           "enrollment code on the server.",
        _ => "WARNING: The check of the enrollment code did not work (" + result.Detail + "). The setup installs with the code; " +
             "the agent checks the server again before it sends the code.",
    };
}
