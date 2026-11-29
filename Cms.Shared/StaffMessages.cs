using System.Text;
using System.Text.Json;

namespace Cms.Shared;

/// <summary>
/// A staff message for the screen of a club PC (the "message" command, payload {"text": "..."}). The agent runs as LocalService in
/// session 0 and cannot show a window, so it hands the text to the lock screen as a job in state.json (ProcessJobKinds.Message);
/// the lock screen shows it once and answers Shown. Windows test 2026-11-30 (MEDIUM 1): before, the agent only logged it.
/// The text is plain text: no control characters or direction overrides, at most MaxLines lines and MaxLength characters.
/// </summary>
public static class StaffMessages
{
    public const int MaxLength = 500;
    public const int MaxLines = 8;
    /// <summary>How long the notice stays on the screen when the player does not close it.</summary>
    public static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(60);

    /// <summary>The answer of the lock screen and the Result of the acknowledgement: the message is on the screen.</summary>
    public const string Shown = "shown";
    /// <summary>The lock screen could not open the notice (the Result of a failed acknowledgement).</summary>
    public const string NotShown = "not_shown";

    /// <summary>The cleaned text of a payload ({"text": "..."}, a JSON string, or its JSON text); null when there is none.</summary>
    public static string? ParseText(object? payload)
    {
        try
        {
            return payload switch
            {
                JsonElement e => Clean(TextOf(e)),
                string s when s.TrimStart().StartsWith('{') || s.TrimStart().StartsWith('"') => Clean(TextOf(JsonDocument.Parse(s).RootElement)),
                string s => Clean(s),
                _ => null
            };
        }
        catch (JsonException)
        {
            return payload is string raw ? Clean(raw) : null;
        }
    }

    private static string? TextOf(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) return e.GetString();
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, "text", StringComparison.OrdinalIgnoreCase)) return p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
        return null;
    }

    /// <summary>
    /// Plain text for the screen: line breaks as "\n", a tab as a space, no other control character, no direction override or
    /// isolate (a fake "evil.exe"), no byte order mark; a lone half of a surrogate pair becomes U+FFFD. Each line without spaces
    /// at its ends, at most one empty line in a row, at most MaxLines lines and MaxLength characters ("…" at a cut). Null when
    /// nothing is left.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(Math.Min(text.Length, MaxLength * 2));
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                sb.Append('\n');
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (c == '\n') sb.Append('\n');
            else if (c == '\t') sb.Append(' ');
            else if (char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '﻿') continue;
            else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { sb.Append(c).Append(text[i + 1]); i++; }
            else if (char.IsSurrogate(c)) sb.Append('�');
            else sb.Append(c);
        }

        var lines = new List<string>();
        foreach (var raw in sb.ToString().Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0)) continue;
            lines.Add(line);
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) return null;

        var cut = lines.Count > MaxLines;
        var result = string.Join("\n", cut ? lines.Take(MaxLines) : lines);
        if (result.Length > MaxLength - (cut ? 1 : 0))
        {
            var keep = MaxLength - 1;
            if (char.IsLowSurrogate(result[keep]) || char.IsHighSurrogate(result[keep - 1])) keep--; // never half of a pair
            result = result[..keep].TrimEnd();
            cut = true;
        }
        return cut ? result + "…" : result;
    }
}
