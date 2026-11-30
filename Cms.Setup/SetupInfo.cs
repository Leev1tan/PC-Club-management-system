using System;
using System.IO;
using System.Reflection;
using System.Security.Principal;

namespace Cms.Setup;

public enum SetupKind { Pc, Server }

/// <summary>What this build of the setup is: the kind (build property SetupKind), the version, the embedded payload.</summary>
internal static class SetupInfo
{
    // Properties, not constants: the code of the other kind stays compiled and checked in each build
#if SETUP_SERVER
    public static SetupKind Kind { get; } = SetupKind.Server;
#else
    public static SetupKind Kind { get; } = SetupKind.Pc;
#endif
    public static string ScriptName => Kind == SetupKind.Server ? "install-server.ps1" : "install-client.ps1";

    public const string AgentPath = @"C:\ClubAgent";
    public const string LauncherPath = @"C:\ClubLauncher";
    public const string ServerPath = @"C:\ClubServer";

    /// <summary>"1.0.0-rc.2" (the informational version without the "+commit" of the SDK), "0.0.0" for a dry run.</summary>
    public static string Version
    {
        get
        {
            var v = typeof(SetupInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v.Substring(0, plus) : v;
        }
    }

    /// <summary>The name in the release file names: "v1.0.0-rc.2", or "dryrun-1a2b3c4" for a dry run.</summary>
    public static string ReleaseName => Version.Length > 0 && char.IsDigit(Version[0]) ? "v" + Version : Version;

    /// <summary>
    /// The release file names that people download (operator 2026-11-30: "What ccms stands for" - so the files carry the
    /// product name, not the short name of the repo): PCClub-PC-Setup-v1.0.0.exe, PCClub-Server-Setup-v1.0.0.exe.
    /// scripts/release/build-release.ps1 uses the same names.
    /// </summary>
    public static string PcSetupFileName => "PCClub-PC-Setup-" + ReleaseName + ".exe";

    /// <summary>The embedded payload.zip, or null in a compile-only build.</summary>
    public static Stream? OpenPayload() => typeof(SetupInfo).Assembly.GetManifestResourceStream("payload.zip");

    /// <summary>The local account ClubAdmin exists (the recovery account of kiosk mode).</summary>
    public static bool LocalUserExists(string name)
    {
        try
        {
            new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
            return true;
        }
        catch (IdentityNotMappedException) { return false; }
        catch (SystemException) { return false; }
    }
}
