using System;
using System.Text.RegularExpressions;

namespace Cms.Setup.Core;

public enum LineKind { Text, Step, Warning, Error, Result, Marker }

/// <summary>One line of an install script, sorted for the setup window.</summary>
public sealed class ScriptLine
{
    public LineKind Kind { get; set; }
    public int Step { get; set; }
    public int Of { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Only for a valid "##cms-setup key=value" line.</summary>
    public string? Key { get; set; }
    public string? Value { get; set; }
}

/// <summary>
/// Reads the lines of install-client.ps1 and install-server.ps1: "[3/8] text" (a step: the progress bar), "WARNING: ",
/// "ERROR: ", "RESULT: ", and "##cms-setup key=value" (CMS_SETUP_UI=1: values for the result page, for example the
/// one-time setup code; the window keeps these lines out of the visible log).
/// </summary>
public static class ScriptOutput
{
    public const string MarkerPrefix = "##cms-setup";
    private static readonly Regex StepLine = new(@"^\[(\d{1,2})/(\d{1,2})\]\s*(.*)$", RegexOptions.CultureInvariant);

    /// <summary>The text lines of one error-stream line: CLIXML ("#< CLIXML", "&lt;Objs&gt;&lt;S S="Error"&gt;...") becomes plain text.</summary>
    public static System.Collections.Generic.IReadOnlyList<string> ErrorLines(string? line)
    {
        var result = new System.Collections.Generic.List<string>();
        var text = (line ?? "").Trim();
        if (text.Length == 0 || text.StartsWith("#< CLIXML", StringComparison.Ordinal)) return result;
        if (!text.StartsWith("<Objs", StringComparison.Ordinal))
        {
            result.Add(text);
            return result;
        }
        foreach (Match m in ClixmlString.Matches(text))
        {
            var value = System.Net.WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "_x([0-9A-Fa-f]{4})_",
                x => ((char)Convert.ToInt32(x.Groups[1].Value, 16)).ToString()));
            foreach (var part in value.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                if (part.Trim().Length > 0) result.Add(part.TrimEnd());
        }
        return result;
    }

    private static readonly Regex ClixmlString = new("<S S=\"Error\">(.*?)</S>", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    public static ScriptLine Parse(string? line)
    {
        var raw = line ?? "";
        var text = raw.Trim();

        if (text.StartsWith(MarkerPrefix, StringComparison.Ordinal))
        {
            var marker = new ScriptLine { Kind = LineKind.Marker };
            var rest = text.Substring(MarkerPrefix.Length).Trim();
            var eq = rest.IndexOf('=');
            if (eq > 0)
            {
                marker.Key = rest.Substring(0, eq);
                marker.Value = rest.Substring(eq + 1);
            }
            return marker;
        }

        var m = StepLine.Match(text);
        if (m.Success)
        {
            var step = int.Parse(m.Groups[1].Value);
            var of = int.Parse(m.Groups[2].Value);
            if (step >= 1 && step <= of) return new ScriptLine { Kind = LineKind.Step, Step = step, Of = of, Text = m.Groups[3].Value };
        }

        if (text.StartsWith("WARNING:", StringComparison.Ordinal)) return new ScriptLine { Kind = LineKind.Warning, Text = text.Substring(8).Trim() };
        if (text.StartsWith("ERROR:", StringComparison.Ordinal)) return new ScriptLine { Kind = LineKind.Error, Text = text.Substring(6).Trim() };
        if (text.StartsWith("RESULT:", StringComparison.Ordinal)) return new ScriptLine { Kind = LineKind.Result, Text = text.Substring(7).Trim() };
        return new ScriptLine { Kind = LineKind.Text, Text = raw };
    }
}
