# Client (Gaming PC) Installer Script for Windows
# Run as Administrator, or as SYSTEM (RMM tools, Intune, a VM guest agent): no step needs a console.
# Usage: .\install-client.ps1 -ServerUrl "http://server:5081" [-EnrollmentToken "<token>"] [-KioskMode] [-AdminPassword <SecureString>]
#
# -ServerUrl: the fixed address of the server. Without it a first install uses LAN discovery (UDP 5082), and an update keeps
#   the server URL of the earlier install (Windows test 2026-11-30: an update without it cut a PC with a fixed URL off where
#   the broadcast does not reach the server). -AutoDiscovery (or an empty -ServerUrl) switches an update to LAN discovery.
#   The agent ignores a URL with "localhost" or "127.0.0.1" in it and uses LAN discovery: the installer warns about it.
#   An update keeps the other settings of C:\ClubAgent\appsettings.json too (Set-AgentConfig).
# -EnrollmentToken: the server's CMS_ENROLLMENT_TOKEN / Devices:EnrollmentToken. With it the PC is
#   approved at once; without it the PC waits as "pending" until staff approve it in the admin UI.
#   The token is used only with a fixed server URL (-ServerUrl, or the URL that an update keeps; never sent to a server found
#   by discovery),
#   is stored in C:\ProgramData\ClubAgent\private (SYSTEM, Administrators, agent only) and is
#   deleted by the agent after its first successful registration or heartbeat. On a PC that is registered
#   already (an update) the installer does not store it, and removes a token file of an earlier run.
# -KioskMode: the player account ClubUser signs in automatically and gets the lock screen as its shell.
#   - Its password is random (32 characters) and new on every run. The installer never prints it and never
#     writes it to a file. Windows keeps it for the automatic sign-in as the LSA secret "DefaultPassword"
#     (not as the registry value DefaultPassword, which local users can read). To reset it, run the
#     installer again with the same options.
#   - The shell, "Task Manager off" and the other lockdown policies go into the registry hive of ClubUser
#     only. ClubAdmin and the other administrators keep explorer.exe and Task Manager.
# -AdminPassword: the password of the recovery account ClubAdmin (Administrators) when the installer must
#   create it. Without it the installer asks in an interactive console. In a run without a console (SYSTEM,
#   -NonInteractive) it creates no ClubAdmin and prints a warning. From PowerShell, for example:
#     .\install-client.ps1 -ServerUrl "http://server:5081" -KioskMode -AdminPassword (Read-Host -AsSecureString)

param(
    [string]$ServerUrl = "",  # Not given: the URL of the earlier install, else auto-discovery. Empty: auto-discovery
    [switch]$AutoDiscovery = $false,  # LAN discovery, also on an update of a PC with a fixed server URL
    [string]$EnrollmentToken = "",
    [string]$AgentPath = "C:\ClubAgent",
    [string]$LauncherPath = "C:\ClubLauncher",
    [switch]$KioskMode = $false,
    [System.Security.SecureString]$AdminPassword = $null
)

$ErrorActionPreference = 'Stop'

function Test-IsAdmin {
    $currentIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($currentIdentity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Stops the install with a clear message and exit code 1 (RMM tools and Intune report the exit code).
# A lock screen that this run stopped must not stay away: the watchdog task is switched on again and the sessions of the
# kiosk user are signed out, so the automatic sign-in starts the lock screen (Resume-LockScreens).
function Stop-Install([string]$Message) {
    if (Get-Command Resume-LockScreens -ErrorAction SilentlyContinue) { Resume-LockScreens -OldAgent }
    # The staged files are not needed while the old version was never stopped (later the backup stays for a restore by hand)
    if ($script:workFolder -and $script:workDisposable) { Remove-FolderSafely $script:workFolder (Get-TrustedOwners) | Out-Null }
    Write-Host ""
    Write-Host "ERROR: $Message" -ForegroundColor Red
    Write-Host "RESULT: FAILED (exit code 1)" -ForegroundColor Red
    exit 1
}

# False for SYSTEM, a service, -NonInteractive or redirected input: then nobody can answer Read-Host.
function Test-InteractiveSession {
    if (-not [Environment]::UserInteractive) { return $false }
    if ([Security.Principal.WindowsIdentity]::GetCurrent().IsSystem) { return $false }
    foreach ($arg in [Environment]::GetCommandLineArgs()) {
        if ($arg -like '-NonI*') { return $false }
    }
    try { if ([Console]::IsInputRedirected) { return $false } } catch { }
    return $true
}

# reg.exe with its exit code and text. Windows PowerShell 5.1 turns the error text of a native program into an
# exception when $ErrorActionPreference is 'Stop'; here the exit code decides.
function Invoke-Reg([string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $text = (& reg.exe @Arguments 2>&1 | Out-String).Trim()
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Text = $text }
}

# userenv!CreateProfile (the profile of ClubUser, also as SYSTEM) and the LSA secret of the automatic sign-in.
# C# 5 only: Windows PowerShell 5.1 compiles this with the C# compiler of .NET Framework.
$kioskNativeSource = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace ClubInstall
{
    public static class KioskNative
    {
        // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS): the profile exists
        public const int ProfileExists = unchecked((int)0x800700B7);

        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int CreateProfile(string pszUserSid, string pszUserName, StringBuilder pszProfilePath, uint cchProfilePath);

        [StructLayout(LayoutKind.Sequential)]
        public struct LsaUnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct LsaObjectAttributes
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [DllImport("advapi32.dll")]
        private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes objectAttributes, uint desiredAccess, out IntPtr policyHandle);

        [DllImport("advapi32.dll")]
        private static extern uint LsaStorePrivateData(IntPtr policyHandle, ref LsaUnicodeString keyName, IntPtr privateData);

        [DllImport("advapi32.dll")]
        private static extern uint LsaClose(IntPtr policyHandle);

        [DllImport("advapi32.dll")]
        private static extern int LsaNtStatusToWinError(uint status);

        private const uint PolicyCreateSecret = 0x00000020;
        private const uint StatusObjectNameNotFound = 0xC0000034;
        private const string SecretName = "DefaultPassword";

        // Stores the password as the LSA secret "DefaultPassword": Winlogon uses it for the automatic sign-in.
        // null deletes the secret. The password is in unmanaged memory only for the call and is zeroed after it.
        public static void SetAutoLogonPassword(SecureString password)
        {
            LsaObjectAttributes attributes = new LsaObjectAttributes();
            IntPtr policy;
            uint status = LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyCreateSecret, out policy);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            IntPtr name = Marshal.StringToHGlobalUni(SecretName);
            IntPtr secret = IntPtr.Zero;
            IntPtr data = IntPtr.Zero;
            try
            {
                LsaUnicodeString key = new LsaUnicodeString();
                key.Buffer = name;
                key.Length = (ushort)(SecretName.Length * 2);
                key.MaximumLength = (ushort)(key.Length + 2);
                if (password != null)
                {
                    secret = Marshal.SecureStringToGlobalAllocUnicode(password);
                    LsaUnicodeString value = new LsaUnicodeString();
                    value.Buffer = secret;
                    value.Length = (ushort)(password.Length * 2);
                    value.MaximumLength = (ushort)(value.Length + 2);
                    data = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(LsaUnicodeString)));
                    Marshal.StructureToPtr(value, data, false);
                }
                status = LsaStorePrivateData(policy, ref key, data);
                if (status != 0 && !(password == null && status == StatusObjectNameNotFound))
                    throw new Win32Exception(LsaNtStatusToWinError(status));
            }
            finally
            {
                if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
                if (secret != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(secret);
                Marshal.FreeHGlobal(name);
                LsaClose(policy);
            }
        }
    }
}
'@

# A new random password for ClubUser: 32 characters from a cryptographic random generator, with upper-case and
# lower-case letters, digits and symbols, so every password policy accepts it. It exists only in memory as a
# SecureString: nobody types it, the installer never prints it and never writes it to a file.
function New-KioskPassword {
    $sets = @('ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '!#%+-=?@_~')
    $all = -join $sets
    $length = 32
    $limit = 256 - (256 % $all.Length)   # rejection sampling: every character is equally likely
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $byte = New-Object byte[] 1
    $chars = New-Object char[] $length
    try {
        while ($true) {
            $i = 0
            while ($i -lt $length) {
                $rng.GetBytes($byte)
                if ($byte[0] -lt $limit) {
                    $chars[$i] = $all[$byte[0] % $all.Length]
                    $i++
                }
            }
            $complete = $true
            foreach ($set in $sets) {
                $found = $false
                foreach ($c in $chars) { if ($set.IndexOf($c) -ge 0) { $found = $true; break } }
                if (-not $found) { $complete = $false }
            }
            if ($complete) { break }
        }
        $password = New-Object Security.SecureString
        foreach ($c in $chars) { $password.AppendChar($c) }
        $password.MakeReadOnly()
        return $password
    } finally {
        [Array]::Clear($chars, 0, $chars.Length)
        $rng.Dispose()
    }
}

# The profile folder of a user (ProfileList in the registry); $null when Windows has no profile for the SID.
function Get-ProfilePath([string]$Sid) {
    $key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$Sid"
    if (!(Test-Path $key)) { return $null }
    $path = (Get-ItemProperty -Path $key -Name 'ProfileImagePath' -ErrorAction SilentlyContinue).ProfileImagePath
    if ([string]::IsNullOrWhiteSpace($path)) { return $null }
    return [Environment]::ExpandEnvironmentVariables($path)
}

# The profile of the kiosk user (with NTUSER.DAT) must exist before its shell and policies go into its hive.
# userenv!CreateProfile works also as SYSTEM. A sign-in with Start-Process -Credential (the old way) gives
# "Access is denied" as SYSTEM, so it is only the fallback. Returns the profile folder, or $null.
function New-KioskProfile([string]$UserName, [string]$Sid, [Security.SecureString]$Password) {
    $buffer = New-Object System.Text.StringBuilder 260
    $hr = [ClubInstall.KioskNative]::CreateProfile($Sid, $UserName, $buffer, [uint32]$buffer.Capacity)
    if ($hr -eq 0) {
        Write-Host "   Profile of '$UserName' created: $($buffer.ToString())" -ForegroundColor Gray
    } elseif ($hr -eq [ClubInstall.KioskNative]::ProfileExists) {
        Write-Host "   Profile of '$UserName' exists" -ForegroundColor Gray
    } else {
        Write-Warning ("CreateProfile failed (HRESULT 0x{0:X8}); trying a sign-in of '{1}' with Start-Process" -f $hr, $UserName)
        try {
            $credential = New-Object System.Management.Automation.PSCredential($UserName, $Password)
            Start-Process -FilePath "cmd.exe" -ArgumentList "/c exit 0" -Credential $credential -LoadUserProfile -Wait -NoNewWindow
            Start-Sleep -Seconds 3
        } catch {
            Write-Warning "Start-Process as '$UserName' failed: $($_.Exception.Message)"
        }
    }
    $path = Get-ProfilePath $Sid
    if ($path -and (Test-Path -LiteralPath (Join-Path $path 'NTUSER.DAT'))) { return $path }
    return $null
}

# The registry hive of the kiosk user: HKU\<SID> when the user is signed in (Windows has it loaded), else its
# NTUSER.DAT loaded at HKU\ClubUserHive. $null when it cannot be loaded.
$kioskHiveName = 'ClubUserHive'
function Mount-KioskHive([string]$Sid, [string]$ProfilePath) {
    if (Test-Path "Registry::HKEY_USERS\$Sid") {
        return [pscustomobject]@{ Root = "Registry::HKEY_USERS\$Sid"; Loaded = $false }
    }
    if (Test-Path "Registry::HKEY_USERS\$kioskHiveName") {
        Invoke-Reg @('unload', "HKU\$kioskHiveName") | Out-Null   # left loaded by an interrupted run
    }
    $result = Invoke-Reg @('load', "HKU\$kioskHiveName", (Join-Path $ProfilePath 'NTUSER.DAT'))
    if ($result.ExitCode -ne 0) {
        Write-Host "   reg load: $($result.Text)" -ForegroundColor Red
        return $null
    }
    return [pscustomobject]@{ Root = "Registry::HKEY_USERS\$kioskHiveName"; Loaded = $true }
}

# Unloads a hive that Mount-KioskHive loaded. A hive that stays loaded blocks the next sign-in of the user.
function Dismount-KioskHive($Hive) {
    if ($null -eq $Hive -or -not $Hive.Loaded) { return }
    for ($i = 0; $i -lt 5; $i++) {
        # The registry provider keeps key handles open until the garbage collector closes them
        [gc]::Collect()
        [gc]::WaitForPendingFinalizers()
        if ((Invoke-Reg @('unload', "HKU\$kioskHiveName")).ExitCode -eq 0) { return }
        Start-Sleep -Seconds 1
    }
    Write-Warning "Could not unload HKU\$kioskHiveName. Restart the PC before ClubUser signs in."
}

# The shell and the lockdown policies of the kiosk user, in its own hive only (never machine-wide).
# The shell is the watchdog of the lock screen ("Cms.Launcher.exe --watchdog", no window): it starts the lock screen and
# starts it again within about a second when it ends (a player killed it, or it failed).
function Set-KioskUserPolicies([string]$Root, [string]$LauncherExe) {
    $winlogon = "$Root\Software\Microsoft\Windows NT\CurrentVersion\Winlogon"
    $system = "$Root\Software\Microsoft\Windows\CurrentVersion\Policies\System"
    $explorer = "$Root\Software\Policies\Microsoft\Windows\Explorer"
    foreach ($key in @($winlogon, $system, $explorer)) {
        if (!(Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
    }
    New-ItemProperty -Path $winlogon -Name 'Shell' -Value "`"$LauncherExe`" --watchdog" -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $system -Name 'DisableTaskMgr' -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $explorer -Name 'DisableContextMenusInStart' -Value 1 -PropertyType DWord -Force | Out-Null
}

# The third guard of the lock screen: a scheduled task of the kiosk user starts "Cms.Launcher.exe --watchdog" at its
# sign-in and every minute. The watchdog ends at once while one runs in the session; when a player kills the watchdog
# and the lock screen together, the task starts them again within a minute. Logon type Interactive: no password is
# stored, and the task runs only while the user is signed in. A failure is a warning (the shell watchdog still works).
function Register-LockScreenTask([string]$UserName, [string]$LauncherExe) {
    try {
        $user = "$env:COMPUTERNAME\$UserName"
        $action = New-ScheduledTaskAction -Execute $LauncherExe -Argument '--watchdog' -WorkingDirectory (Split-Path -Parent $LauncherExe)
        $atLogon = New-ScheduledTaskTrigger -AtLogOn -User $user
        $everyMinute = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 1)
        $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
            -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
        Register-ScheduledTask -TaskName 'ClubLauncherWatchdog' -Action $action -Trigger @($atLogon, $everyMinute) `
            -Principal $principal -Settings $settings -Force | Out-Null
        Write-Host "   Scheduled task ClubLauncherWatchdog: starts the lock screen watchdog of '$UserName' every minute" -ForegroundColor Gray
    } catch {
        Write-Warning "Could not register the scheduled task ClubLauncherWatchdog: $($_.Exception.Message). The shell watchdog still restarts the lock screen."
    }
}

# Keeps the automatic sign-in of the kiosk user at the start of the PC (Windows re-test 2026-11-27 late, defect 3).
# Windows writes the last user who signed in at the screen into DefaultUserName ("Configure Windows to automate logon",
# Microsoft Learn, KB 324737). After ClubAdmin signed in, the next start would try ClubAdmin with the password of ClubUser
# and stop at the Windows sign-in screen. This task of SYSTEM writes the values of ClubUser again at every start, at every
# sign-in and every 5 minutes. It runs only reg.exe of Windows with fixed arguments (no script file that somebody could
# change). A failure is a warning: the values are right until somebody else signs in at the screen.
function Register-AutoLogonTask([string]$UserName) {
    try {
        $reg = Join-Path $env:SystemRoot 'System32\reg.exe'
        $key = 'HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
        $actions = @(
            (New-ScheduledTaskAction -Execute $reg -Argument "add `"$key`" /v AutoAdminLogon /t REG_SZ /d 1 /f"),
            (New-ScheduledTaskAction -Execute $reg -Argument "add `"$key`" /v DefaultUserName /t REG_SZ /d `"$UserName`" /f"),
            (New-ScheduledTaskAction -Execute $reg -Argument "add `"$key`" /v DefaultDomainName /t REG_SZ /d `"$env:COMPUTERNAME`" /f")
        )
        $triggers = @(
            (New-ScheduledTaskTrigger -AtStartup),
            (New-ScheduledTaskTrigger -AtLogOn),
            (New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 5))
        )
        $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
            -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 1)
        Register-ScheduledTask -TaskName 'ClubKioskAutoLogon' -Action $actions -Trigger $triggers -Principal $principal `
            -Settings $settings -Force | Out-Null
        Write-Host "   Scheduled task ClubKioskAutoLogon (SYSTEM): keeps the automatic sign-in of '$UserName' after an administrator signed in" -ForegroundColor Gray
    } catch {
        Write-Warning ("Could not register the scheduled task ClubKioskAutoLogon: $($_.Exception.Message). After an administrator " +
            "signed in at the screen, run the installer again, else '$UserName' may not sign in automatically at the next start.")
    }
}

# Restart actions of a service: when it ends with an error, Windows starts it again after 5 s, 5 s, then 30 s (the
# count goes back to zero after one day). failureflag 1: also when the service stops itself with an error code.
function Set-ServiceRecovery([string]$Name) {
    sc.exe failure $Name reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the restart actions of the service $Name (sc.exe failure)" }
    sc.exe failureflag $Name 1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the failure flag of the service $Name (sc.exe failureflag)" }
}

# Removes a machine-wide value that an older installer wrote (it applied to every account, also ClubAdmin).
function Remove-MachineValue([string]$Path, [string]$Name, [string]$What) {
    if ($null -ne (Get-ItemProperty -Path $Path -Name $Name -ErrorAction SilentlyContinue)) {
        Remove-ItemProperty -Path $Path -Name $Name
        Write-Host "   Removed the machine-wide $What of an older install" -ForegroundColor Gray
    }
}

# --- Update helpers (Windows test 2026-11-27, defect 4: an update stopped the agent, then could not replace the
# --- lock screen of the signed-in ClubUser and left the PC out of service). The order is: prepare everything,
# --- stop the agent and the lock screen, copy, start; on a failure the old version is restored and started again.

# Copies a folder with robocopy, 3 tries 2 s apart for a file that is held for a moment (antivirus). A normal copy
# copies every file (also unchanged ones). -Mirror restores the old version: it copies only the files that differ and
# removes the files that the source does not have, so an old file that is still open does not stop the restore.
# /XJ: junctions and symbolic links are not followed or copied. True when every file was copied (exit code below 8).
function Copy-Folder([string]$From, [string]$To, [switch]$Mirror) {
    $ErrorActionPreference = 'Continue'
    if ($Mirror) {
        & robocopy.exe $From $To /MIR /XJ /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    } else {
        & robocopy.exe $From $To /E /IS /IT /XJ /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    }
    return ($LASTEXITCODE -lt 8)
}

# ---- BEGIN safe folders (the same text in install-client.ps1, install-server.ps1 and uninstall-kiosk.ps1) ----
# Security review of 3aa3619: every user may create folders in C:\ and C:\ProgramData, and the player owns the profile of
# ClubUser. A junction or a symbolic link there in place of a folder of the installer made the installer delete or change
# ANOTHER folder as SYSTEM: Windows PowerShell 5.1 follows a junction in Remove-Item -Recurse, and icacls changes the
# target of a link. So the installers never delete, copy into or change the permissions of a folder that is a reparse
# point (junction, symbolic link, mount point) or that belongs to somebody other than SYSTEM or an administrator, and a
# delete never enters a reparse point inside a folder: the link itself is removed, its target stays.

# The reason why an existing folder must not be used, or $null. Only the attributes and the owner SID: tested by the
# installer self-check.
function Get-UnsafeFolderReason([IO.FileAttributes]$Attributes, [string]$OwnerSid, [string[]]$TrustedOwners) {
    if (($Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return 'it is a junction or a symbolic link' }
    if ([string]::IsNullOrEmpty($OwnerSid)) { return 'its owner cannot be read' }
    if ($TrustedOwners -notcontains $OwnerSid) { return "its owner ($OwnerSid) is not SYSTEM or an administrator" }
    return $null
}

# SYSTEM, Administrators, TrustedInstaller, the account of this run, the members of the local Administrators group, and
# the extra SIDs (for example LocalService for the data folder of the agent).
function Get-TrustedOwners([string[]]$Extra = @()) {
    $list = New-Object 'System.Collections.Generic.List[string]'
    foreach ($sid in (@('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') + $Extra)) { $list.Add($sid) }
    $self = [Security.Principal.WindowsIdentity]::GetCurrent().User
    if ($self) { $list.Add($self.Value) }
    try {
        foreach ($member in @(Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction Stop)) { if ($member.SID) { $list.Add($member.SID.Value) } }
    } catch {
        # Get-LocalGroupMember fails on a group with an orphaned member (a deleted domain account): read it with ADSI
        try {
            $name = (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')).Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
            foreach ($member in @(([ADSI]"WinNT://./$name,group").psbase.Invoke('Members'))) {
                $bytes = $member.GetType().InvokeMember('objectSid', 'GetProperty', $null, $member, $null)
                if ($bytes) { $list.Add((New-Object Security.Principal.SecurityIdentifier($bytes, 0)).Value) }
            }
        } catch {
            # then only the accounts above count
        }
    }
    return ,$list.ToArray()
}

# The reason why this path must not be used, or $null (it may be used, or it does not exist).
function Get-FolderProblem([string]$Path, [string[]]$TrustedOwners) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if (-not $item) { return $null }
    $owner = $null
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
        try { $owner = (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Value } catch { $owner = $null }
    }
    return Get-UnsafeFolderReason $item.Attributes $owner $TrustedOwners
}

# The first reparse point inside a folder (the walk never enters one), or $null.
function Find-ReparsePoint([string]$Path) {
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($Path)) {
        $attributes = [IO.File]::GetAttributes($entry)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $entry }
        if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
            $inner = Find-ReparsePoint $entry
            if ($inner) { return $inner }
        }
    }
    return $null
}

# What to do with a link that must not be used: remove the link only. "rmdir" removes a folder link and "del" a file
# link; neither touches the target of the link.
function Get-LinkAdvice([string]$Path) {
    return ("$Path is a junction or a symbolic link. A player may have made it. Remove the link only with " +
        "cmd /c rmdir `"$Path`" (a link to a file: cmd /c del `"$Path`"): the folder or file that it points to stays.")
}

# The message for a folder that must not be used (Get-FolderProblem): what is wrong and what to do. Advice to change the
# owner applies only to a real folder: it cannot help for a link.
function Get-FolderAdvice([string]$Path, [string]$Problem) {
    if ($Problem -match 'junction') { return Get-LinkAdvice $Path }
    return ("$Path cannot be used: $Problem. A player may have made it: check its content and remove it by hand. If an " +
        "administrator made it, make Administrators its owner with icacls `"$Path`" /setowner *S-1-5-32-544 and run the installer again.")
}

# The attributes that a delete needs, or $null when nothing must change. Windows refuses to delete a read-only file or a
# read-only folder ("Access to the path ... is denied"), and every user profile has read-only folders (Desktop, Documents,
# Downloads, AppData\Local\Microsoft\Windows\WinX\Group1 ...): only ReadOnly is removed. Hidden and System do not block a
# delete, and Windows refuses to change the attributes of some files of a profile: SFAP\cache0.bin (Hidden, System) of
# AppData\Local\Microsoft\Windows may be deleted by Administrators, not changed (Windows re-test 2026-11-28 night,
# defect 2). A reparse point is never changed: the change could apply to the target of the link.
function Get-DeletableAttributes([IO.FileAttributes]$Attributes) {
    if (($Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $null }
    $readOnly = [int][IO.FileAttributes]::ReadOnly
    if (([int]$Attributes -band $readOnly) -eq 0) { return $null }
    $rest = [int]$Attributes -band (-bnot $readOnly)
    if ($rest -eq 0) { return [IO.FileAttributes]::Normal }
    return [IO.FileAttributes]$rest
}

# Changes the attributes of one folder or file (one call, so that the installer self-check can model a refusal).
function Set-ItemAttributes([string]$Path, [IO.FileAttributes]$Attributes) {
    [IO.File]::SetAttributes($Path, $Attributes)
}

# The short reason of a failed .NET call ("Access to the path ... is denied."), without "Exception calling ...".
function Get-ErrorReason($ErrorRecord) {
    $e = $ErrorRecord.Exception
    while ($e.InnerException) { $e = $e.InnerException }
    return $e.Message
}

# Deletes a folder and its content without entering a reparse point: a junction or a link inside is removed as a link.
# The ReadOnly attribute of the folders and files is removed first (Get-DeletableAttributes), never that of a link. When
# Windows refuses that change, the delete is tried anyway. An item that cannot be deleted does not stop the walk: it is
# added to $Failed ("<path>: <reason>"), and only the folders that contain it stay. Without $Failed the function throws at
# the end when an item stays.
function Remove-TreeNoFollow([string]$Path, $Failed = $null) {
    $throwAtEnd = $null -eq $Failed
    if ($throwAtEnd) { $Failed = New-Object 'System.Collections.Generic.List[string]' }
    $before = $Failed.Count
    try {
        $own = Get-DeletableAttributes ([IO.File]::GetAttributes($Path))
        if ($null -ne $own) { try { Set-ItemAttributes $Path $own } catch { } }
        foreach ($entry in [IO.Directory]::GetFileSystemEntries($Path)) {
            try {
                $attributes = [IO.File]::GetAttributes($entry)
                $isFolder = ($attributes -band [IO.FileAttributes]::Directory) -ne 0
                if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    if ($isFolder) { [IO.Directory]::Delete($entry, $false) } else { [IO.File]::Delete($entry) }
                } elseif ($isFolder) {
                    Remove-TreeNoFollow $entry $Failed
                } else {
                    $deletable = Get-DeletableAttributes $attributes
                    if ($null -ne $deletable) { try { Set-ItemAttributes $entry $deletable } catch { } }
                    [IO.File]::Delete($entry)
                }
            } catch {
                $Failed.Add("${entry}: $(Get-ErrorReason $_)")
            }
        }
        if ($Failed.Count -eq $before) { [IO.Directory]::Delete($Path, $false) }
    } catch {
        $Failed.Add("${Path}: $(Get-ErrorReason $_)")
    }
    if ($throwAtEnd -and $Failed.Count -gt 0) { throw "$($Failed.Count) item(s) could not be deleted, the first: $($Failed[0])" }
}

# The first account that may change the content of a folder (write, add, delete, change the permissions or the owner)
# and is not trusted, or $null. Rules: the access rules of the folder; inherit-only rules do not apply to the folder.
function Get-ForeignWriter($Rules, [string[]]$TrustedOwners) {
    # WriteData, AppendData, WriteExtendedAttributes, DeleteSubdirectoriesAndFiles, WriteAttributes, Delete,
    # ChangePermissions, TakeOwnership, GENERIC_ALL, GENERIC_WRITE
    $write = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    foreach ($rule in @($Rules)) {
        if ("$($rule.AccessControlType)" -ne 'Allow') { continue }
        if (("$($rule.PropagationFlags)" -split ',\s*') -contains 'InheritOnly') { continue }
        if (([long]$rule.FileSystemRights -band $write) -eq 0) { continue }
        $sid = "$($rule.IdentityReference)"
        if ($TrustedOwners -notcontains $sid) { return $sid }
    }
    return $null
}

# Removes a folder (a staged or backed-up version, a leftover of an earlier version, a profile). Refused with a warning
# when Get-FolderProblem finds a problem, or when an untrusted account may still change the folder (it could swap a
# folder inside for a junction during the delete). True when the folder is gone.
function Remove-FolderSafely([string]$Path, [string[]]$TrustedOwners) {
    $problem = Get-FolderProblem $Path $TrustedOwners
    if ($problem) {
        Write-Warning "Not removed: $Path ($problem). Check it and remove it by hand."
        return $false
    }
    if (-not (Test-Path -LiteralPath $Path)) { return $true }
    try {
        $writer = Get-ForeignWriter ((Get-Acl -LiteralPath $Path).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) $TrustedOwners
    } catch {
        $writer = 'unknown (the permissions cannot be read)'
    }
    if ($writer) {
        Write-Warning "Not removed: $Path (the account $writer may change it). Check it and remove it by hand."
        return $false
    }
    # Every item that can be deleted is deleted; the items that stay are listed once at the end
    $failed = New-Object 'System.Collections.Generic.List[string]'
    try {
        Remove-TreeNoFollow $Path $failed
    } catch {
        $failed.Add("${Path}: $(Get-ErrorReason $_)")
    }
    if ($failed.Count -eq 0) { return $true }
    Write-Warning "Could not remove ${Path}: $($failed.Count) item(s) stay:"
    foreach ($item in @($failed | Select-Object -First 10)) { Write-Warning "  $item" }
    if ($failed.Count -gt 10) { Write-Warning "  ... and $($failed.Count - 10) more" }
    return $false
}

# A protected DACL (no inherited entries) from icacls-style grants "*<SID>:(OI)(CI)F", "M" or "RX".
function New-FolderSecurity([string[]]$Grants) {
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true, $false)
    $rights = @{ 'F' = 'FullControl'; 'M' = 'Modify'; 'RX' = 'ReadAndExecute' }
    foreach ($grant in $Grants) {
        if ($grant -notmatch '^\*(S-[0-9-]+):\(OI\)\(CI\)(F|M|RX)$') { throw "Unknown permission: $grant" }
        $sid = New-Object System.Security.Principal.SecurityIdentifier($Matches[1])
        $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, $rights[$Matches[2]], 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    }
    return $security
}

# A folder of the installer. A missing one is created WITH its permissions in one call: a new folder in C:\ would inherit
# "Authenticated Users: Modify" for a moment, and a player could replace it with a junction or put a program into it. An
# existing one must be a plain folder of SYSTEM or an administrator (Get-FolderProblem). Throws otherwise.
function Initialize-ProtectedFolder([string]$Path, [string[]]$Grants, [string[]]$TrustedOwners) {
    $problem = Get-FolderProblem $Path $TrustedOwners
    if ($problem) { throw (Get-FolderAdvice $Path $problem) }
    if (-not (Test-Path -LiteralPath $Path)) {
        $security = New-FolderSecurity $Grants
        if ([IO.Directory].GetMethod('CreateDirectory', [Type[]]@([string], [System.Security.AccessControl.DirectorySecurity]))) {
            [IO.Directory]::CreateDirectory($Path, $security) | Out-Null                        # Windows PowerShell 5.1
        } else {
            [IO.FileSystemAclExtensions]::Create((New-Object IO.DirectoryInfo($Path)), $security) # PowerShell 7
        }
    }
    $problem = Get-FolderProblem $Path $TrustedOwners
    if ($problem) { throw (Get-FolderAdvice $Path $problem) }
}
# ---- END safe folders ----

# The folder of this run for the staged new version and the backup of the old one (security review of 3aa3619: they
# were C:\ClubAgent.new and .old, in C:\, where every user may create a folder or a junction). A new folder with a random
# name in the temp folder of this administrator or of SYSTEM, that only SYSTEM and Administrators may open.
function New-PrivateWorkFolder([string[]]$TrustedOwners) {
    $path = Join-Path ([IO.Path]::GetTempPath()) ('ccms-update-' + [Guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $path) { throw "$path exists already" }
    Initialize-ProtectedFolder $path @("*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F") $TrustedOwners
    if (Get-ChildItem -LiteralPath $path -Force) { throw "$path is not empty after it was created" }
    return $path
}

# The server URL of this run: -AutoDiscovery or an empty -ServerUrl = LAN discovery; -ServerUrl = that URL; neither = the URL of
# the earlier install (an update keeps it; Windows test 2026-11-30, LOW 5), else LAN discovery. Source: discovery, given, kept or
# default. Previous: the URL of the earlier install ("" = discovery or none).
function Resolve-ServerUrl([bool]$Given, [string]$Url, [bool]$Discovery, $PreviousConfig) {
    $previous = ''
    if ($PreviousConfig -and $PreviousConfig.Server -and $PreviousConfig.Server.BaseUrl) { $previous = ([string]$PreviousConfig.Server.BaseUrl).Trim() }
    if ($Discovery -or ($Given -and [string]::IsNullOrWhiteSpace($Url))) { return @{ Url = ''; Source = 'discovery'; Previous = $previous } }
    if ($Given) { return @{ Url = $Url.Trim(); Source = 'given'; Previous = $previous } }
    if ($previous) { return @{ Url = $previous; Source = 'kept'; Previous = $previous } }
    return @{ Url = ''; Source = 'default'; Previous = '' }
}

# True for a server URL that the agent ignores: it treats a URL with "localhost" or "127.0.0.1" in it as "no URL" and uses LAN
# discovery (Cms.Agent.Service/Worker.cs IsExplicitServerUrl), so an enrollment token is not used (Windows test 2026-12-01, LOW 2)
function Test-AgentIgnoresUrl([string]$Url) {
    return (-not [string]::IsNullOrWhiteSpace($Url)) -and ($Url.IndexOf('localhost', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $Url.Contains('127.0.0.1'))
}

# The agent settings: the shipped appsettings.json with every section of the earlier install on top of it, so an update keeps
# what an administrator may have changed on this PC (Logging, Teardown, AccountPool and any other section; Windows test
# 2026-11-30, LOW 5). Two values come from this run: Server:BaseUrl (Resolve-ServerUrl; empty = auto-discovery) and
# AccountPool:LauncherPath (the lock screen of this install). An old Server:EnrollmentToken is not kept: the token must not stay
# on the PCs (the agent reads the token file of the private folder).
function Set-AgentConfig([string]$Path, $PreviousConfig) {
    try {
        $config = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
    } catch {
        $config = [pscustomobject]@{ Logging = @{ LogLevel = @{ Default = "Information"; "Microsoft.Hosting.Lifetime" = "Information" } } }
    }
    $kept = @()
    if ($PreviousConfig) {
        foreach ($section in @($PreviousConfig.PSObject.Properties)) {
            if ($null -eq $section.Value) { continue }
            $config | Add-Member -NotePropertyName $section.Name -NotePropertyValue $section.Value -Force
            $kept += $section.Name
        }
    }
    if ($kept.Count -gt 0) { Write-Host "   Kept the settings of the earlier install: $($kept -join ', ')" -ForegroundColor Gray }
    $server = [pscustomobject]@{}
    if ($config.Server -is [System.Management.Automation.PSCustomObject]) {
        foreach ($p in @($config.Server.PSObject.Properties)) {
            if ($p.Name -notin @('BaseUrl', 'EnrollmentToken')) { $server | Add-Member -NotePropertyName $p.Name -NotePropertyValue $p.Value -Force }
        }
    }
    $server | Add-Member -NotePropertyName BaseUrl -NotePropertyValue $ServerUrl -Force  # Empty = auto-discovery
    $config | Add-Member -NotePropertyName Server -NotePropertyValue $server -Force
    # The agent trusts only this program on its pipe (club accounts, lock screen status): the lock screen of this install
    if (-not $config.AccountPool) {
        $config | Add-Member -NotePropertyName AccountPool -NotePropertyValue ([pscustomobject]@{ Platforms = [pscustomobject]@{} }) -Force
    }
    $config.AccountPool | Add-Member -NotePropertyName LauncherPath -NotePropertyValue (Join-Path $LauncherPath "Cms.Launcher.exe") -Force
    $config | ConvertTo-Json -Depth 8 | Set-Content -Path $Path -Encoding UTF8
}

# Stops the agent service. Its start type is "disabled" during the update, so its restart actions cannot start the old
# program again while its files are replaced. A service that does not stop within 30 s is ended.
function Stop-Agent([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (-not $service) { return }
    sc.exe config $Name start= disabled | Out-Null
    if ($service.Status -ne 'Stopped') {
        try { Stop-Service -Name $Name -Force -ErrorAction Stop } catch { Write-Warning "Stop-Service ${Name}: $($_.Exception.Message)" }
    }
    for ($i = 0; $i -lt 30; $i++) {
        if ((Get-Service -Name $Name).Status -eq 'Stopped') { return }
        Start-Sleep -Seconds 1
    }
    $processId = (Get-CimInstance Win32_Service -Filter "Name='$Name'").ProcessId
    if ($processId) {
        Write-Warning "The service $Name did not stop within 30 s; ending its process $processId"
        Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
}

# Ends every process of the lock screen program in the launcher folder (the lock screen and its watchdog, in all
# sessions), so its files can be replaced. Several rounds: a watchdog may start a lock screen again for a moment.
# Returns the sessions of the kiosk user that had a lock screen: they are signed out at the end, and the automatic
# sign-in of ClubUser starts the new lock screen.
function Stop-LockScreens([string]$Folder, [string]$KioskUser) {
    $sessions = @{}
    $prefix = ($Folder -replace '/', '\').TrimEnd('\') + '\'
    for ($round = 0; $round -lt 10; $round++) {
        $found = @(Get-CimInstance Win32_Process -Filter "Name='Cms.Launcher.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
        if ($found.Count -eq 0) { return @($sessions.Keys) }
        foreach ($p in $found) {
            try {
                $owner = Invoke-CimMethod -InputObject $p -MethodName GetOwner -ErrorAction Stop
                if ($owner.User -eq $KioskUser) { $sessions[[int]$p.SessionId] = $true }
            } catch { }
            Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Milliseconds 700
    }
    Write-Warning "A lock screen process of $Folder still runs; the copy may fail (then the old version is restored)"
    return @($sessions.Keys)
}

# Signs out the given Windows sessions (the kiosk user). Windows then signs ClubUser in again: the automatic sign-in works
# at the start of the PC and after a sign-out (Wait-KioskLockScreen checks it).
function Invoke-SessionLogoff([object[]]$Sessions) {
    foreach ($id in $Sessions) {
        $ErrorActionPreference = 'Continue'
        & logoff.exe $id 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "   Signed out the session $id of ClubUser: the automatic sign-in starts the lock screen" -ForegroundColor Gray
        } else {
            Write-Warning "Could not sign out the session $id (logoff.exe exit code $LASTEXITCODE). Restart the PC."
        }
    }
}

# True when a lock screen of the kiosk user runs again within the given seconds (its shell starts it after an automatic
# sign-in). Windows 11 does not sign ClubUser in again after a sign-out (Windows re-test 2026-11-28 night, defect 1).
function Wait-KioskLockScreen([string]$Folder, [string]$KioskUser, [int]$Seconds) {
    $prefix = ($Folder -replace '/', '\').TrimEnd('\') + '\'
    for ($i = 0; $i -lt $Seconds; $i++) {
        $found = @(Get-CimInstance Win32_Process -Filter "Name='Cms.Launcher.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
        foreach ($p in $found) {
            try {
                if ((Invoke-CimMethod -InputObject $p -MethodName GetOwner -ErrorAction Stop).User -eq $KioskUser) { return $true }
            } catch { }
        }
        Start-Sleep -Seconds 1
    }
    return $false
}

# Waits until the service runs. False after the given seconds.
function Wait-ServiceRunning([string]$Name, [int]$Seconds) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($service -and $service.Status -eq 'Running') { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

# The lock screens that this run stopped come back: the watchdog task is on again, and the sessions of the kiosk user
# are signed out. Runs once, at the end or on a failure. Windows 11 does not sign ClubUser in again after a sign-out
# (Windows re-test 2026-11-28 night, defect 1: 0 of 2, the PC stayed at the Windows sign-in screen); Windows signs it in at
# the start of the PC. The agent of this version restarts a kiosk PC about 2 minutes after the last user signed out
# (Cms.Client.KioskRestartPolicy). The installer never restarts the PC itself: an administrator may be signed in.
# -OldAgent: after a failure the old agent may run, and an older agent does not restart the PC.
# $script:kioskBack: ClubUser signed in again (the final text).
function Resume-LockScreens([switch]$OldAgent) {
    if ($script:watchTask) {
        $script:watchTask | Enable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
        $script:watchTask = $null
    }
    if ($script:stoppedSessions.Count -gt 0) {
        $sessions = $script:stoppedSessions
        $script:stoppedSessions = @()
        Invoke-SessionLogoff $sessions
        $script:kioskBack = Wait-KioskLockScreen $LauncherPath $kioskUserName 20
        if ($script:kioskBack) { return }
        if ($OldAgent) {
            Write-Warning ("$kioskUserName did not sign in again. Restart the PC: $kioskUserName signs in automatically at the start " +
                "(an older version of the agent does not restart the PC by itself).")
        } else {
            Write-Host ("   $kioskUserName did not sign in again: Windows signs $kioskUserName in only at the start of the PC. The agent " +
                "restarts this PC about 2 minutes after the last user signs out, then $kioskUserName signs in. If you are signed " +
                "in at this PC, sign out when you are done.") -ForegroundColor Cyan
        }
    }
}

# After a failed copy or start: the files of the old version back, the old agent started, and the lock screens back
# (Resume-LockScreens). The PC is never left without the agent. True when the old version runs again.
function Restore-OldVersion {
    Write-Host "   Restoring the old version..." -ForegroundColor Yellow
    $restored = $true
    if ($script:agentBackupReady) { if (-not (Copy-Folder $agentBackup $AgentPath -Mirror)) { $restored = $false } }
    if ($script:launcherBackupReady) { if (-not (Copy-Folder $launcherBackup $LauncherPath -Mirror)) { $restored = $false } }
    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        sc.exe config $serviceName start= auto | Out-Null
        sc.exe start $serviceName | Out-Null
        if (-not (Wait-ServiceRunning $serviceName 30)) { $restored = $false }
    }
    Resume-LockScreens -OldAgent
    if ($restored) { Write-Host "   The old version runs again" -ForegroundColor Yellow }
    return $restored
}

if (-not (Test-IsAdmin)) {
    Write-Error "Please run this script as Administrator."
    exit 1
}

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  Club Management System - Client Setup" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  Project by Volodymyr Shabat" -ForegroundColor DarkGray
Write-Host ""
# Last safety net: an unexpected error ends the install with exit code 1, and a lock screen that this run stopped comes
# back (Stop-Install). Steps 3 and 4 have their own handler that restores the old version first.
trap {
    Stop-Install "Unexpected error at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$agentFiles = Join-Path $scriptDir "agent"
$launcherFiles = Join-Path $scriptDir "launcher"
$serviceName = "ClubAgent"
$kioskUserName = "ClubUser"
$exePath = Join-Path $AgentPath "Cms.Agent.Service.exe"
$launcherExe = Join-Path $LauncherPath "Cms.Launcher.exe"
# Program folders: only SYSTEM and Administrators may change them; the agent (LocalService) and the players read and run them
$programGrants = @("*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-19:(OI)(CI)RX", "*S-1-5-32-545:(OI)(CI)RX")
$trustedOwners = Get-TrustedOwners
$script:workFolder = $null
$script:workDisposable = $true
$agentStage = $null
$launcherStage = $null
$agentBackup = $null
$launcherBackup = $null
$script:agentBackupReady = $false
$script:launcherBackupReady = $false
$script:watchTask = $null
$script:stoppedSessions = @()
$script:kioskBack = $false
$signedOut = 0
# Steps 1 and 2 stop before the old version is stopped. They may leave new, empty program folders (made with their
# permissions) or the stricter permissions of existing ones (Windows re-test 2026-11-27 late, LOW 8: "Nothing was changed").
$notChanged = "The old version (if any) runs as before. Only new, empty program folders or stricter permissions of $AgentPath and $LauncherPath can stay."

# Step 1: Check the package and prepare everything while the old version still runs: the new files are staged in a
# private folder of this run (New-PrivateWorkFolder; with the merged agent settings), and the old files are copied there.
# A failure here changes nothing on the PC (only new, empty program folders and their stricter permissions may stay).
$agentFirewallRule = "ClubAgent discovery answer"
Write-Host "[1/8] Checking the package and preparing the files..." -ForegroundColor Yellow
if ($AutoDiscovery -and -not [string]::IsNullOrWhiteSpace($ServerUrl)) {
    Stop-Install "Give -ServerUrl or -AutoDiscovery, not both. Nothing was changed."
}
if (!(Test-Path (Join-Path $agentFiles "Cms.Agent.Service.exe"))) {
    Stop-Install "Agent files not found at: $agentFiles. Extract the agent zip and the launcher zip into the same folder. Nothing was changed."
}
$haveLauncher = Test-Path (Join-Path $launcherFiles "Cms.Launcher.exe")
if (-not $haveLauncher) {
    Write-Warning "Launcher files not found at: $launcherFiles. The lock screen is not installed or updated."
}
$isUpdate = Test-Path $exePath
$previousConfig = $null
if (Test-Path (Join-Path $AgentPath "appsettings.json")) {
    try { $previousConfig = [IO.File]::ReadAllText((Join-Path $AgentPath "appsettings.json")) | ConvertFrom-Json } catch { }
}
# Without -ServerUrl an update keeps the server URL of the earlier install (Resolve-ServerUrl)
$serverChoice = Resolve-ServerUrl $PSBoundParameters.ContainsKey('ServerUrl') $ServerUrl $AutoDiscovery.IsPresent $previousConfig
$ServerUrl = $serverChoice.Url
if (Test-AgentIgnoresUrl $ServerUrl) {
    Write-Warning ("The server URL $ServerUrl is a local address: the agent ignores it and searches the club server on the network (LAN discovery), " +
        "so an enrollment token is not used. Give the network address of the server PC, for example -ServerUrl http://192.168.1.10:5081.")
}
try {
    # Never a junction, a symbolic link or a folder of a player (a new folder gets its permissions when it is created).
    # An older install may have left a program folder open to every user: no junction may be inside it, and it gets the
    # final permissions before the first copy, so nobody can add one later.
    foreach ($path in @($AgentPath, $LauncherPath)) {
        Initialize-ProtectedFolder $path $programGrants $trustedOwners
        foreach ($round in 1..2) {
            $inside = Find-ReparsePoint $path
            if ($inside) { throw (Get-LinkAdvice $inside) }
            if ($round -eq 1) {
                icacls $path /inheritance:r /grant:r @programGrants | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "Could not set the permissions of $path" }
            }
        }
    }
    $script:workFolder = New-PrivateWorkFolder $trustedOwners
    $agentStage = Join-Path $script:workFolder 'agent-new'
    $launcherStage = Join-Path $script:workFolder 'launcher-new'
    $agentBackup = Join-Path $script:workFolder 'agent-old'
    $launcherBackup = Join-Path $script:workFolder 'launcher-old'
    if (-not (Copy-Folder $agentFiles $agentStage)) { throw "Could not copy $agentFiles to $agentStage" }
    Set-AgentConfig -Path (Join-Path $agentStage "appsettings.json") -PreviousConfig $previousConfig
    if ($haveLauncher) {
        if (-not (Copy-Folder $launcherFiles $launcherStage)) { throw "Could not copy $launcherFiles to $launcherStage" }
    }
    if ($isUpdate) {
        if (-not (Copy-Folder $AgentPath $agentBackup)) { throw "Could not back up $AgentPath to $agentBackup" }
        $script:agentBackupReady = $true
    }
    if (Test-Path $launcherExe) {
        if (-not (Copy-Folder $LauncherPath $launcherBackup)) { throw "Could not back up $LauncherPath to $launcherBackup" }
        $script:launcherBackupReady = $true
    }
} catch {
    Stop-Install "The install did not start: $($_.Exception.Message.TrimEnd('.')). $notChanged"
}
if ($isUpdate) { Write-Host "   Update: the old version is backed up in $agentBackup and $launcherBackup" -ForegroundColor Gray }

# Step 2: The data folder of the agent (permissions, event source, server URL for the lock screen, enrollment token)
Write-Host "[2/8] Configuring the agent data folder..." -ForegroundColor Yellow
$programDataConfigDir = Join-Path $env:ProgramData "ClubAgent"
$privateDir = Join-Path $programDataConfigDir "private"
$inboxDir = Join-Path $programDataConfigDir "inbox"
$logsDir = Join-Path $programDataConfigDir "logs"
# Every user may create a folder in C:\ProgramData: the data folder of the agent must not be a junction or a folder of a
# player, and no junction may be inside it (the agent, LocalService, creates the folders below it, so it is trusted too).
# A new folder gets the permissions below when it is created.
$agentDataOwners = Get-TrustedOwners @('S-1-5-19')
try {
    Initialize-ProtectedFolder $programDataConfigDir @("*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-19:(OI)(CI)M", "*S-1-5-32-545:(OI)(CI)RX") $agentDataOwners
    $inside = Find-ReparsePoint $programDataConfigDir
    if ($inside) { throw (Get-LinkAdvice $inside) }
    foreach ($dir in @($privateDir, $inboxDir, $logsDir)) {
        $problem = Get-FolderProblem $dir $agentDataOwners
        if ($problem) { throw (Get-FolderAdvice $dir $problem) }
    }
} catch {
    Stop-Install "The agent data folder cannot be used. $($_.Exception.Message.TrimEnd('.')). $notChanged"
}
if (!(Test-Path $privateDir)) { New-Item -ItemType Directory -Path $privateDir -Force | Out-Null }

# Permissions (SIDs, so this works on every Windows language):
#   ClubAgent         SYSTEM, Administrators: full; agent (LocalService): modify; Users: read only.
#                     Players can read the lock state and the PIN hash, but cannot create or change
#                     files there (a planted state.json or staff-pin.json would unlock the PC).
#   ClubAgent\private SYSTEM, Administrators: full; agent: modify; no access for players (device key, token).
# The folder first (then no player can add anything), then /setowner: files left by older versions are owned by
# Administrators afterwards (the tree has no junction: checked above).
icacls $programDataConfigDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M" "*S-1-5-32-545:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the permissions of $programDataConfigDir" }
icacls $programDataConfigDir /setowner "*S-1-5-32-544" /T /C | Out-Null
icacls $privateDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the permissions of $privateDir" }
#   ClubAgent\inbox   the lock screen drops a note of each emergency PIN unlock here; the agent sends it
#                     to the server audit log. Users: create files only (WD = add file, this folder only);
#                     OWNER RIGHTS (S-1-3-4): read permissions only, so a player cannot read, change or
#                     delete the note afterwards.
if (!(Test-Path $inboxDir)) { New-Item -ItemType Directory -Path $inboxDir -Force | Out-Null }
icacls $inboxDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M" "*S-1-5-32-545:(WD,S)" "*S-1-3-4:(OI)(IO)(RC)" | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the permissions of $inboxDir" }
#   ClubAgent\logs    the text log of the agent (agent.log, at most 4 files of 1 MB): SYSTEM, Administrators: full;
#                     agent: modify; no access for players.
if (!(Test-Path $logsDir)) { New-Item -ItemType Directory -Path $logsDir -Force | Out-Null }
icacls $logsDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-19:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "Could not set the permissions of $logsDir" }

# The event source of the agent in the Application log. LocalService cannot create it; without it Windows drops the
# warnings and errors of the agent ("The source Cms.Agent.Service was not found").
try {
    if (-not [System.Diagnostics.EventLog]::SourceExists('Cms.Agent.Service')) {
        [System.Diagnostics.EventLog]::CreateEventSource('Cms.Agent.Service', 'Application')
        Write-Host "   Event source Cms.Agent.Service registered (Application log)" -ForegroundColor Gray
    }
} catch {
    Write-Warning "Could not register the event source Cms.Agent.Service: $($_.Exception.Message). The agent still writes $logsDir\agent.log"
}

# Earlier versions kept the device key in the readable folder; the agent moves it, remove a stale copy
$legacyDeviceFile = Join-Path $programDataConfigDir "device.json"
if ((Test-Path $legacyDeviceFile) -and !(Test-Path (Join-Path $privateDir "device.json"))) {
    Move-Item $legacyDeviceFile (Join-Path $privateDir "device.json") -Force
}

@{
    serverUrl = $ServerUrl
} | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $programDataConfigDir "config.json")

# The enrollment token is needed only for the first registration of the PC. A PC with a device registration
# (private\device.json, for example an update) gets no token file, and a token file of an earlier run is removed:
# the token must not stay on the PCs. If the server does not know the PC any more, approve it in the admin UI.
$deviceFile = Join-Path $privateDir "device.json"
$tokenFile = Join-Path $privateDir "enrollment-token.txt"
if (Test-Path $deviceFile) {
    if (Test-Path $tokenFile) {
        Remove-Item -Path $tokenFile -Force -ErrorAction SilentlyContinue
        Write-Host "   Removed the enrollment token file of an earlier install" -ForegroundColor Gray
    }
    if ($EnrollmentToken) {
        Write-Host "   This PC is registered already: the enrollment token is not stored (not needed)" -ForegroundColor Gray
    }
} elseif ($EnrollmentToken) {
    Set-Content -Path $tokenFile -Value $EnrollmentToken.Trim() -NoNewline
    if ([string]::IsNullOrWhiteSpace($ServerUrl)) {
        Write-Warning "The enrollment token is used only with -ServerUrl. With auto-discovery the PC waits for approval in the admin UI."
    } else {
        Write-Host "   Enrollment token stored (the agent deletes it after the registration)" -ForegroundColor Gray
    }
} else {
    Write-Host "   No enrollment token: approve this PC in the admin UI (Devices) after the first start" -ForegroundColor Gray
}

$wasUrl = if ($serverChoice.Previous -and $serverChoice.Previous -ne $ServerUrl) { $serverChoice.Previous } else { $null }
if ([string]::IsNullOrWhiteSpace($ServerUrl)) {
    Write-Host "   Server URL: Auto-discovery (LAN broadcast)$(if ($wasUrl) { "; was $wasUrl" })" -ForegroundColor Gray
} elseif ($serverChoice.Source -eq 'kept') {
    Write-Host "   Server URL: $ServerUrl (kept from the earlier install; -ServerUrl changes it, -AutoDiscovery switches to LAN discovery)" -ForegroundColor Gray
} else {
    Write-Host "   Server URL: $ServerUrl$(if ($wasUrl) { " (was $wasUrl)" })" -ForegroundColor Gray
}

# Steps 3 and 4 run with the agent stopped: any error there restores the old version and starts it again.
$copyError = $null
try {
    # Step 3: Stop the agent and the lock screen (its watchdog too: the scheduled task is off during the copy)
    Write-Host "[3/8] Stopping the agent and the lock screen..." -ForegroundColor Yellow
    $script:workDisposable = $false # from here the backup in the work folder may be needed
    $script:watchTask = Get-ScheduledTask -TaskName 'ClubLauncherWatchdog' -ErrorAction SilentlyContinue
    if ($script:watchTask) { $script:watchTask | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null }
    Stop-Agent $serviceName
    $script:stoppedSessions = @(Stop-LockScreens -Folder $LauncherPath -KioskUser $kioskUserName)
    $signedOut = $script:stoppedSessions.Count
    if ($signedOut -gt 0) {
        Write-Host "   Lock screen stopped in the session(s) $($script:stoppedSessions -join ', ') of $kioskUserName (signed out at the end)" -ForegroundColor Gray
    }

    # Step 4: Copy the new version
    Write-Host "[4/8] Copying the new version..." -ForegroundColor Yellow
    if (-not (Copy-Folder $agentStage $AgentPath)) {
        $copyError = "Could not copy the agent files to $AgentPath"
    } elseif ($haveLauncher -and -not (Copy-Folder $launcherStage $LauncherPath)) {
        $copyError = "Could not copy the lock screen files to $LauncherPath (a file is in use?)"
    }
} catch {
    $copyError = "Unexpected error: $($_.Exception.Message)"
}
if ($copyError) {
    $restored = Restore-OldVersion
    if ($restored -and $isUpdate) { Stop-Install "UPDATE FAILED: $copyError. The old version is restored and runs again; nothing else was changed." }
    Stop-Install "INSTALL FAILED: $copyError. Restore the old files from $agentBackup and $launcherBackup by hand, or run the installer again."
}

# Program folders: C:\ClubAgent and C:\ClubLauncher inherit "Authenticated Users: Modify" from C:\, so a
# player could replace the service program or its settings. Only SYSTEM and Administrators may change them;
# the agent (LocalService) and the players may read and run them (also for a folder of an older install).
foreach ($path in @($AgentPath, $LauncherPath)) {
    $problem = Get-FolderProblem $path $trustedOwners
    if ($problem) { Write-Warning "The permissions of $path were not changed: $problem"; continue }
    icacls $path /inheritance:r /grant:r @programGrants | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not restrict the permissions of $path" }
}

# Step 5: The agent service (LocalService), its restart actions, and its start. An existing service with the right
# account is changed in place (a deleted service can stay "marked for deletion" and block a new one).
# No restricted privilege list (sc.exe privs) and no service SID type: the service token has all privileges of
# LocalService, also SeShutdownPrivilege (disabled until the agent enables it). The agent needs it to restart a kiosk PC
# on which nobody is signed in (Windows re-test 2026-11-28 night, defect 1). A privilege list without it would stop that.
Write-Host "[5/8] Installing and starting the agent service..." -ForegroundColor Yellow
$binPath = "`"$exePath`""
$existing = Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue
if ($existing -and $existing.StartName -eq 'NT AUTHORITY\LocalService') {
    sc.exe config $serviceName binPath= $binPath start= auto type= own | Out-Null
} else {
    if ($existing) {
        sc.exe delete $serviceName | Out-Null   # another account (for example a test as LocalSystem): back to LocalService
        Start-Sleep -Seconds 2
    }
    sc.exe create $serviceName binPath= $binPath start= auto obj= "NT AUTHORITY\LocalService" type= own | Out-Null
}
if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe could not install the service $serviceName (exit code $LASTEXITCODE)" }
sc.exe description $serviceName "Club Agent Service - Gaming PC management agent" | Out-Null
Set-ServiceRecovery $serviceName
sc.exe start $serviceName | Out-Null
if (-not (Wait-ServiceRunning $serviceName 30)) {
    if ($isUpdate) {
        $restored = Restore-OldVersion
        if ($restored) { Stop-Install "UPDATE FAILED: the new agent did not start within 30 s. The old version is restored and runs again." }
        Stop-Install "UPDATE FAILED: the new agent did not start, and the old version could not be restored. Check $programDataConfigDir\logs\agent.log."
    }
    Stop-Install "The agent service did not start within 30 s. Check the Application event log and $programDataConfigDir\logs\agent.log."
}
$agentVersion = (Get-Item $exePath).VersionInfo.FileVersion
Write-Host "   Agent service running (version $agentVersion)" -ForegroundColor Gray
# Firewall: the answer of the server to the LAN search reaches the agent (UDP from port 5082 of the local subnet, to the
# agent program only). Windows lets a unicast answer to a broadcast in for 3 s by default, but a group policy or a strict
# profile can turn that off. The agent only connects out to the server, so it needs no other rule (operator 2026-11-30:
# the installer makes the firewall rules itself).
try {
    Remove-NetFirewallRule -DisplayName $agentFirewallRule -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName $agentFirewallRule -Direction Inbound -Protocol UDP -RemotePort 5082 `
        -RemoteAddress LocalSubnet -Program $exePath -Action Allow | Out-Null
    Write-Host "   Firewall: the answer of the server search (UDP 5082, local subnet) may reach the agent" -ForegroundColor Gray
} catch {
    Write-Warning "Could not add the firewall rule '$agentFirewallRule': $($_.Exception.Message). A fixed -ServerUrl still works."
}

# Step 6: Configure Launcher autostart. In kiosk mode the shell of ClubUser starts the lock screen (and the scheduled
# task ClubLauncherWatchdog of ClubUser). A shortcut in the common Startup folder starts it for EVERY account: it locked
# the desktop of ClubAdmin with the lock screen in kiosk mode (Windows re-test 2026-11-27 late, defect 3), so a kiosk PC
# has no such shortcut. Without kiosk mode the shortcut is the way the lock screen starts.
Write-Host "[6/8] Configuring Launcher autostart..." -ForegroundColor Yellow
$startupShortcut = Join-Path ([Environment]::GetFolderPath('CommonStartup')) "ClubLauncher.lnk"
if ($KioskMode -or (Test-Path (Join-Path $LauncherPath 'kiosk.json'))) {
    if (Test-Path -LiteralPath $startupShortcut) {
        Remove-Item -LiteralPath $startupShortcut -Force
        Write-Host "   Removed the common Startup shortcut: in kiosk mode only the shell of ClubUser starts the lock screen" -ForegroundColor Gray
    } else {
        Write-Host "   Kiosk mode: the shell of ClubUser starts the lock screen (no Startup shortcut for all accounts)" -ForegroundColor Gray
    }
} elseif (Test-Path $launcherExe) {
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($startupShortcut)
    $shortcut.TargetPath = $launcherExe
    $shortcut.WorkingDirectory = $LauncherPath
    $shortcut.Description = "Club Launcher"
    $shortcut.Save()
    Write-Host "   Launcher added to common startup" -ForegroundColor Gray
}

# Step 7: Kiosk Mode setup (if requested)
$adminUser = "ClubAdmin"
$adminReady = $false
if ($KioskMode) {
    Write-Host "[7/8] Setting up the kiosk account..." -ForegroundColor Yellow

    $kioskUser = "ClubUser"
    $winlogonPath = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"
    if (-not ('ClubInstall.KioskNative' -as [type])) {
        Add-Type -TypeDefinition $kioskNativeSource -IgnoreWarnings
    }

    # 7a: Recovery account ClubAdmin (Administrators). Groups by SID, so this works on every Windows language.
    if (Get-LocalUser -Name $adminUser -ErrorAction SilentlyContinue) {
        Write-Host "   Admin '$adminUser' already exists" -ForegroundColor Gray
        $adminReady = $true
    } else {
        $adminPass = $AdminPassword
        if ($null -eq $adminPass -and (Test-InteractiveSession)) {
            Write-Host "   Creating '$adminUser' recovery account..." -ForegroundColor Cyan
            $adminPass = Read-Host "   Enter password for $adminUser (staff recovery account)" -AsSecureString
        }
        if ($null -eq $adminPass -or $adminPass.Length -eq 0) {
            Write-Warning ("No '$adminUser' account was created: no -AdminPassword and no interactive console. " +
                "Run the installer again with -AdminPassword, or create a local administrator for the staff.")
        } else {
            try {
                New-LocalUser -Name $adminUser `
                    -Password $adminPass `
                    -FullName "Club Administrator" `
                    -Description "Staff recovery account for kiosk PCs" `
                    -PasswordNeverExpires | Out-Null
                Add-LocalGroupMember -SID 'S-1-5-32-544' -Member $adminUser
            } catch {
                Stop-Install "Could not create the account '$adminUser': $($_.Exception.Message)"
            }
            $adminReady = $true
            Write-Host "   Admin '$adminUser' created (Administrators group)" -ForegroundColor Green
        }
    }

    # 7b: The restricted account ClubUser with a new random password (a re-run rotates it)
    Write-Host "   Creating '$kioskUser' account..." -ForegroundColor Gray
    $kioskPassword = New-KioskPassword
    try {
        if (Get-LocalUser -Name $kioskUser -ErrorAction SilentlyContinue) {
            Write-Host "   User '$kioskUser' already exists, setting a new password..." -ForegroundColor Gray
            Set-LocalUser -Name $kioskUser -Password $kioskPassword -PasswordNeverExpires $true
        } else {
            New-LocalUser -Name $kioskUser `
                -Password $kioskPassword `
                -FullName "Club Gaming Station" `
                -Description "Restricted kiosk account for PC Club" `
                -PasswordNeverExpires `
                -UserMayNotChangePassword | Out-Null
        }
        $kioskSid = (Get-LocalUser -Name $kioskUser).SID.Value
    } catch {
        Stop-Install "Could not create the account '$kioskUser': $($_.Exception.Message)"
    }
    # Users (may sign in), never Administrators
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $kioskUser -ErrorAction SilentlyContinue
    Remove-LocalGroupMember -SID 'S-1-5-32-544' -Member $kioskUser -ErrorAction SilentlyContinue
    Write-Host "   Account '$kioskUser' ready (restricted, non-admin, random password)" -ForegroundColor Gray

    # 7c: The profile of ClubUser (C:\Users\ClubUser\NTUSER.DAT), also when the installer runs as SYSTEM
    $profilePath = New-KioskProfile -UserName $kioskUser -Sid $kioskSid -Password $kioskPassword
    if (-not $profilePath) {
        Stop-Install ("Windows has no profile with NTUSER.DAT for '$kioskUser'. Delete the profile of '$kioskUser' " +
            "(System Properties > Advanced > User Profiles), then run the installer again.")
    }

    # 7d: The lock screen as the shell of ClubUser, Task Manager and the Start context menus off: in the hive of
    # ClubUser only. Never machine-wide: that would also give ClubAdmin the lock screen as its shell.
    Write-Host "   Setting Launcher as the shell of '$kioskUser'..." -ForegroundColor Gray
    $hive = Mount-KioskHive -Sid $kioskSid -ProfilePath $profilePath
    if ($null -eq $hive) {
        Stop-Install ("Could not load the registry hive of '$kioskUser' ($profilePath\NTUSER.DAT). Sign out '$kioskUser' " +
            "or restart the PC, then run the installer again. The machine-wide shell was not changed.")
    }
    $policyError = $null
    try {
        Set-KioskUserPolicies -Root $hive.Root -LauncherExe $launcherExe
    } catch {
        $policyError = $_.Exception.Message
    } finally {
        Dismount-KioskHive $hive
    }
    if ($policyError) { Stop-Install "Could not write the shell and the policies of '$kioskUser': $policyError" }
    Write-Host "   Shell set to the lock screen watchdog ('$kioskUser' only)" -ForegroundColor Gray
    Register-LockScreenTask -UserName $kioskUser -LauncherExe $launcherExe
    Write-Host "   Task Manager and the Start context menus disabled ('$kioskUser' only)" -ForegroundColor Gray

    # 7e: Undo the machine-wide settings of older installers (they also locked out ClubAdmin)
    $machineShell = (Get-ItemProperty -Path $winlogonPath -Name 'Shell' -ErrorAction SilentlyContinue).Shell
    if ($machineShell -and $machineShell -match 'Cms\.Launcher') {
        Set-ItemProperty -Path $winlogonPath -Name 'Shell' -Value 'explorer.exe'
        Write-Host "   Machine-wide shell of an older install restored to explorer.exe" -ForegroundColor Gray
    }
    Remove-MachineValue -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System" -Name 'DisableTaskMgr' -What 'DisableTaskMgr'
    Remove-MachineValue -Path "HKLM:\SOFTWARE\Policies\Microsoft\Windows\Explorer" -Name 'DisableContextMenusInStart' -What 'DisableContextMenusInStart'

    # Step 8: Automatic sign-in of ClubUser. The password goes to the LSA secret "DefaultPassword" (only SYSTEM
    # can read it), never to the registry value DefaultPassword (local users can read the Winlogon key).
    # AutoAdminLogon signs ClubUser in at the start of the PC and after a sign-out of ClubUser (the staff "Log off", an
    # update). ForceAutoLogon is NOT set (Windows re-test 2026-11-27 late, defect 3): it also signed ClubUser in again on
    # "Ctrl+Alt+Del > Switch user", so ClubAdmin could never sign in at the screen. An older install set it: it is removed.
    # Register-AutoLogonTask keeps DefaultUserName = ClubUser after ClubAdmin signed in.
    Write-Host "[8/8] Configuring auto-login..." -ForegroundColor Yellow
    try {
        [ClubInstall.KioskNative]::SetAutoLogonPassword($kioskPassword)
    } catch {
        Stop-Install ("Could not store the auto-login password of '$kioskUser' as an LSA secret: $($_.Exception.Message). " +
            "Run the installer again.")
    } finally {
        $kioskPassword.Dispose()
    }
    Remove-ItemProperty -Path $winlogonPath -Name "DefaultPassword" -ErrorAction SilentlyContinue
    Set-ItemProperty -Path $winlogonPath -Name "DefaultUserName" -Value $kioskUser
    Set-ItemProperty -Path $winlogonPath -Name "DefaultDomainName" -Value $env:COMPUTERNAME
    Set-ItemProperty -Path $winlogonPath -Name "AutoAdminLogon" -Value "1"
    Remove-ItemProperty -Path $winlogonPath -Name "ForceAutoLogon" -ErrorAction SilentlyContinue
    Register-AutoLogonTask -UserName $kioskUser
    Write-Host "   Auto-login enabled for '$kioskUser' (password in LSA, not in the registry; no ForceAutoLogon)" -ForegroundColor Gray

    # Keyboard hooks (Alt+Tab, Alt+F4, Windows key) are managed by the Launcher.
    # Write kiosk config marker for Launcher to detect.
    # No PIN here: the staff PIN is set by the owner in the admin UI (Settings); the agent receives
    # only its hash from the server and the launcher verifies it locally (also offline).
    $kioskConfig = Join-Path $LauncherPath "kiosk.json"
    @{
        KioskMode = $true
        KioskUser = $kioskUser
        BlockAltTab = $true
        BlockAltF4 = $true
        BlockWinKey = $true
        InstalledUtc = (Get-Date).ToUniversalTime().ToString("o")
    } | ConvertTo-Json | Set-Content -Path $kioskConfig
    Write-Host "   Kiosk config written to $kioskConfig" -ForegroundColor Gray

} else {
    Write-Host "[7/8] Kiosk mode: Skipped (use -KioskMode to enable)" -ForegroundColor Gray
    Write-Host "[8/8] Auto-login: Skipped" -ForegroundColor Gray
}

# The lock screens that this run stopped come back with the new version (the sessions of ClubUser are signed out; the
# automatic sign-in starts the new lock screen), and the work folder (staged files, backup) is removed. The staging
# and backup folders of older versions in C:\ are removed too, but never a junction or a folder of a player.
Resume-LockScreens
Remove-FolderSafely $script:workFolder $trustedOwners | Out-Null
foreach ($old in @("$AgentPath.new", "$AgentPath.old", "$LauncherPath.new", "$LauncherPath.old")) {
    if (Test-Path -LiteralPath $old) {
        if (Remove-FolderSafely $old $trustedOwners) { Write-Host "   Removed $old (left by an older version)" -ForegroundColor Gray }
    }
}
$launcherVersion = $null
if (Test-Path $launcherExe) { $launcherVersion = (Get-Item $launcherExe).VersionInfo.FileVersion }
# The setup window (Cms.Setup sets CMS_SETUP_UI=1) reads "##cms-setup key=value" lines for its result page and keeps them
# out of its visible log.
function Write-SetupValue([string]$Key, [string]$Value) { if ($env:CMS_SETUP_UI -eq '1') { Write-Host "##cms-setup $Key=$Value" } }
if ($KioskMode -and -not $adminReady) { Write-SetupValue 'adminMissing' '1' }

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
if ($isUpdate) {
    Write-Host "  RESULT: OK - the club PC software is updated" -ForegroundColor Green
} else {
    Write-Host "  RESULT: OK - Client Installation Complete" -ForegroundColor Green
}
Write-Host "========================================" -ForegroundColor Green
Write-Host ""
Write-Host "Agent service: running (ClubAgent, version $agentVersion; log $programDataConfigDir\logs\agent.log)" -ForegroundColor Cyan
if ($launcherVersion) {
    Write-Host "Lock screen: $launcherExe (version $launcherVersion)" -ForegroundColor Cyan
} else {
    Write-Host "Lock screen: not installed (no launcher files in the package)" -ForegroundColor Yellow
}
if ($signedOut -gt 0 -and $script:kioskBack) {
    Write-Host "$kioskUserName was signed out and signed in again with the new lock screen." -ForegroundColor Cyan
} elseif ($signedOut -gt 0) {
    Write-Host ("$kioskUserName was signed out. The agent restarts this PC about 2 minutes after the last user signs out; then " +
        "$kioskUserName signs in with the new lock screen.") -ForegroundColor Cyan
}
Write-Host "The PC stays locked until a session starts or staff unlock it in the admin UI." -ForegroundColor Cyan

if ($KioskMode) {
    Write-Host ""
    Write-Host "KIOSK MODE ENABLED:" -ForegroundColor Magenta
    Write-Host "  - User: ClubUser (auto-login on boot; random password, new on every install run)" -ForegroundColor White
    Write-Host "  - Shell: Cms.Launcher.exe --watchdog (replaces explorer for ClubUser only; restarts the lock screen)" -ForegroundColor White
    Write-Host "  - Staff unlock: Ctrl+Shift+U + the staff PIN (set it in the admin UI, Settings)" -ForegroundColor White
    Write-Host "  - The lock screen stays locked when the agent stops (fail closed)" -ForegroundColor White
    Write-Host "  - Windows signs $kioskUser in only at the start of the PC. When nobody is signed in for 2 minutes, the agent" -ForegroundColor White
    Write-Host "    restarts the PC (a staff Log off: at once; at most 3 restarts in 60 minutes, then agent.log has an ERROR)" -ForegroundColor White
    if ($adminReady) {
        Write-Host "  - Admin access: Ctrl+Alt+Del > Switch user > $adminUser (the lock screen does not start for $adminUser)." -ForegroundColor White
        Write-Host "    When you are done, sign out of ${adminUser}: about 2 minutes later the agent restarts the PC and $kioskUser signs in." -ForegroundColor White
        Write-Host "    (During a running player session the agent does not restart: staff end the session or use Log off.)" -ForegroundColor White
    } else {
        Write-Host "  - No $adminUser account: create a local administrator before you need to leave the kiosk" -ForegroundColor Yellow
    }
    Write-Host ""
    Write-Host "To undo kiosk mode, run: uninstall-kiosk.ps1" -ForegroundColor Yellow
}

Write-Host ""
if ([string]::IsNullOrWhiteSpace($ServerUrl)) {
    Write-Host "The agent will auto-discover the server on your LAN." -ForegroundColor White
} else {
    Write-Host "Agent connects to: $ServerUrl" -ForegroundColor White
}
Write-Host ""
if ($isUpdate -and $signedOut -gt 0 -and -not $script:kioskBack) {
    Write-SetupValue 'restart' 'agent'
    Write-Host "You do not need to restart the PC: the agent restarts it about 2 minutes after the last user signs out." -ForegroundColor Yellow
} elseif ($isUpdate) {
    Write-SetupValue 'restart' 'no'
    Write-Host "No restart is needed for this update." -ForegroundColor Yellow
} else {
    Write-SetupValue 'restart' 'needed'
    Write-Host "Restart the PC for all changes to take effect." -ForegroundColor Yellow
}
Write-Host ""
# An explicit exit code: the setup program (Cms.Setup) and RMM tools read it
exit 0
