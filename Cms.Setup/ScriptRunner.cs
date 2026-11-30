using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Cms.Setup.Core;

namespace Cms.Setup;

/// <summary>
/// Unpacks the payload into a new folder in the temp folder of this user (the temp folder of SYSTEM for an RMM run),
/// runs the install script in 64-bit Windows PowerShell 5.1 with the wrapper of ScriptCommand, gives each output line to
/// <c>onLine</c> (on a worker thread), and deletes the folder. The secret goes to standard input, never on a command line.
/// </summary>
internal static class ScriptRunner
{
    public static async Task<int> RunAsync(Func<string, string> commandForScript, string? secret, Action<string> onLine)
    {
        using var payload = SetupInfo.OpenPayload();
        if (payload == null)
        {
            onLine("ERROR: This build of the setup has no install files (a compile-only build). Use the setup from the release.");
            return 1;
        }

        var work = Path.Combine(Path.GetTempPath(), "ccms-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            onLine("Unpacking the install files...");
            await Task.Run(() => Payload.Extract(payload, work)).ConfigureAwait(false);
            var script = Path.Combine(work, SetupInfo.ScriptName);
            if (!File.Exists(script))
            {
                onLine("ERROR: The install files have no " + SetupInfo.ScriptName + ".");
                return 1;
            }
            return await Task.Run(() => Run(work, commandForScript(script), secret, onLine)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
        {
            onLine("ERROR: The setup could not unpack its files: " + ex.Message);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static int Run(string work, string command, string? secret, Action<string> onLine)
    {
        // A 64-bit process: System32 is the 64-bit PowerShell (the 32-bit one sees another registry view)
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo(powershell, ScriptCommand.PowerShellArguments(command))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = work,
        };
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        process.ErrorDataReceived += (_, e) =>
        {
            foreach (var text in ScriptOutput.ErrorLines(e.Data)) onLine("ERROR: " + text); // CLIXML becomes plain text
        };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            onLine("ERROR: Windows PowerShell did not start: " + ex.Message);
            return 1;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.WriteLine(secret ?? "");
        process.StandardInput.Close();
        process.WaitForExit(); // without a timeout it also waits for the last output line
        return process.ExitCode;
    }
}
