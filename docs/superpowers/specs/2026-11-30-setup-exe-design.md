# Setup programs (.exe) for the club PC and the club server

Date: 2026-11-30. Requested by the operator: "release -exe for easier install for people ... If needed serverurl or
some token, make in this UI installer a field. If serverurl, make it automatic (and nearby show if it found the server
...). If no then manual and type in server ... installer have to type in firewall rules instantly." Approval: the
operator's mandate of 2026-11-27 ("i accept all decisions within these projects"). The calls below are mine.

## Why

Today a gaming PC needs two zips, unpacked into one folder, and a command with parameters (`Install.cmd -ServerUrl ...
-EnrollmentToken ... -KioskMode`). The server needs a zip and a command too. Club staff are not administrators of
scripts. One window with clear fields and a clear result removes the most common install mistakes.

## Goals

- `ccms-pc-setup-<version>-win-x64.exe`: agent + lock screen for a gaming PC, in one file.
- `ccms-server-setup-<version>-win-x64.exe`: the club server, in one file.
- PC setup: searches the club server on the network at once and shows the result next to the address field
  (found / not found / the server answers / no answer). A typed address gets a Check button.
- Optional enrollment code field. Kiosk mode check box. The password of the staff account ClubAdmin when kiosk mode needs it.
- Firewall rules are made by the setup without a question: server TCP 5081 + UDP 5082 (exist), PC: the answer of the
  server to the search (new, UDP from port 5082 of the local subnet to the agent program only).
- A progress bar from the script steps, a clear result page, the log on request.
- Server setup: result page with the admin page address, the one-time setup code and the enrollment code (Copy buttons).
  It warns when another club server already answers on the network.
- An update keeps the settings: the setup reads the earlier install and fills the fields.

## Non-goals (after the MVP)

- Code signing (needs a paid certificate; the operator: no card). Windows shows "Unknown publisher".
- An entry in "Apps and features" with an uninstall. The scripts have no full uninstall today (only uninstall-kiosk.ps1).
- Download of the PC setup from the admin page.

## Approaches

1. **WPF on .NET Framework 4.8, the install scripts inside (chosen).** .NET Framework 4.8 is part of every Windows 10
   (1903+) and 11, so the setup carries no runtime: the file is the payload plus about 100 KB, and it starts at once. It
   runs the tested install scripts (`install-client.ps1`, `install-server.ps1`) and only collects the input. Builds on
   Linux (spike 2026-11-30: WPF net48 with Microsoft.NETFramework.ReferenceAssemblies, 8.7 KB exe).
2. WPF on .NET 8, self-contained single file: the same window, but about 60 MB more per file and a slower first start.
3. Inno Setup or WiX: standard wizard look, but the live server search needs a helper program, and both compilers need
   Windows (no local build, no local test).

## Design

- One project `Cms.Setup` (net48, WPF, `requireAdministrator`). The build property `SetupKind` (`Pc` or `Server`)
  embeds `payload.zip` and selects the window. build-release.ps1 builds it twice.
- `Cms.Setup/Core/*.cs`: logic without WPF (address check, health answer, script command, script output, earlier
  install, payload extraction). The test project `tests/Cms.Setup.Tests` (net8) compiles the same files.
- Server search: `Cms.Shared/Discovery/LanDiscovery.cs`, linked into the setup and used by the agent. It sends
  "CMS_DISCOVER" to 255.255.255.255 AND to the broadcast address of each network card (Windows sends 255.255.255.255
  on one card only; gaming PCs often have VPN or Hyper-V cards). The answer is checked with GET `/health`.
- Server address rule of the PC setup: found by the search, not changed, no enrollment code -> install in search mode
  (`-AutoDiscovery`: the agent follows the server when its address changes). A typed address or an enrollment code ->
  that fixed address (`-ServerUrl`; the agent sends the code only to a fixed address).
- The script runs as `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand <wrapper>`. A
  secret (ClubAdmin password, PostgreSQL connection) goes through standard input, never on the command line.
  `CMS_SETUP_UI=1` makes the scripts print `##cms-setup key=value` lines for the result page instead of the token and
  setup-code text; the setup keeps those lines out of the visible log.
- Exit codes: 0 OK, 1 failed, 2 cancelled before the install. `/quiet` runs without a window (RMM tools, tests).

## Tests

- Unit (Linux, CI): address normalisation, health parsing, broadcast targets, a local UDP round trip, script command
  quoting (a `'` in a value), script output parsing, earlier-install reading, payload path traversal.
- Windows (VMs 140 CLUB-PC1 and 143 CLUB-SRV): server setup on 143 (fresh data folder), PC setup on 140 (update of an
  installed PC; then the search; then a typed address), screenshots of each page. TestChecklist tests 32 and 33.
