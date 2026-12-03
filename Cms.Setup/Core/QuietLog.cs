using System;
using System.IO;
using System.Text;

namespace Cms.Setup.Core;

/// <summary>
/// The /log= file of a quiet run (QuietRun): a new UTF-8 file without a byte order mark for each run. A second setup that
/// does not start because another setup runs writes its reason there too (Windows test 2026-12-01, LOW 8: it exited with 2
/// and no log line, so an RMM tool could not tell it from a wrong option). A running setup holds its own log file open, so
/// a second setup with the same /log= file cannot write it and does not change it.
/// </summary>
public static class QuietLog
{
    /// <summary>The line of a second setup. The exit code stays 2 (cancelled or not started).</summary>
    public const string AnotherSetupRuns =
        "ERROR: Another PC Club setup runs on this PC. Nothing was installed (exit code 2). Start this setup again when the other setup ends.";

    /// <summary>The first line of each quiet log.</summary>
    public static string Header(string version, string kind, DateTime time) =>
        "PC Club setup " + version + " (" + kind + "), quiet run " + time.ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>
    /// True: no /log= (the writer is null) or the file is open for this run. False: the file cannot be written (a wrong path,
    /// no access, or another program holds it open).
    /// </summary>
    public static bool TryOpen(string? path, out StreamWriter? writer)
    {
        writer = null;
        if (path == null) return true;
        try
        {
            writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>A log of a run that stops at once: these lines only. False when the file cannot be written.</summary>
    public static bool Write(string? path, params string[] lines)
    {
        if (!TryOpen(path, out var writer)) return false;
        using (writer)
        {
            foreach (var line in lines) writer?.WriteLine(line);
        }
        return true;
    }
}
