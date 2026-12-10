# PC Club Management System — Architecture

Project authorship: created and maintained by Volodymyr Shabat.

## Overview

The PC Club Management System is a distributed application for managing gaming PCs in a cybersport club environment. It enables central control of Windows gaming stations including session management with time limits, device locking/unlocking, and remote commands.

```mermaid
graph TB
    subgraph Admin["Admin Layer"]
        AdminUI["Admin UI<br/>(Next.js)"]
    end

    subgraph Server["Server Layer"]
        API["Cms.Server<br/>(ASP.NET Core)"]
        DB[(PostgreSQL<br/>Database)]
    end

    subgraph Client["Client Machines"]
        Agent["Cms.Agent.Service<br/>(Windows Service)"]
        Launcher["Cms.Launcher<br/>(WPF Kiosk)"]
        State["state.json<br/>(Local File)"]
    end

    AdminUI -->|REST API| API
    API -->|EF Core| DB
    Agent -->|HTTP Polling| API
    Agent -->|Writes| State
    Launcher -->|Reads| State
```

---

## Solution Structure

| Project | Type | Description |
|---------|------|-------------|
| [Cms.Server](../Cms.Server) | ASP.NET Core Web API | Central management server with REST endpoints |
| [Cms.Agent.Service](../Cms.Agent.Service) | .NET Worker Service | Windows background service running on each PC |
| [Cms.Launcher](../Cms.Launcher) | WPF Application | Kiosk UI with lock screen overlay |
| [Cms.Shared](../Cms.Shared) | Class Library | Shared contracts: lock decision, staff PIN hash, agent files, client settings |
| [Cms.Client](../Cms.Client) | Class Library (net8.0) | Logic of the agent and the lock screen that is tested on Linux: launcher texts (UA / EN), game grid, game start plan, game tracker, process list interface |
| [admin-ui](../admin-ui) | Next.js | Web dashboard for administrators |

---

## Component Details

### 1. Cms.Server (Central API)

**Technology**: ASP.NET Core 8, Entity Framework Core, PostgreSQL

**Entry Point**: [Program.cs](../Cms.Server/Program.cs)

**Key Components**:

| File | Purpose |
|------|---------|
| [DevicesController.cs](../Cms.Server/Controllers/DevicesController.cs) | Device registration, heartbeats, command queue |
| [SessionsController.cs](../Cms.Server/Controllers/SessionsController.cs) | Sessions: start (tariff or package), end, extend, pause, resume, transfer |
| [Billing/SessionService.cs](../Cms.Server/Billing/SessionService.cs) | Session rules and money handling (used by the API and the demo simulator) |
| [Billing/TariffCalculator.cs](../Cms.Server/Billing/TariffCalculator.cs) | Prices of PC time per time-of-day rule, rounding, minimum charge |
| [Billing/PackageWindows.cs](../Cms.Server/Billing/PackageWindows.cs) | When a package is on sale and when it ends (cut-off) |
| [Billing/Wallet.cs](../Cms.Server/Billing/Wallet.cs) | Atomic balance, bonus and debt changes, append-only ledger, reconciliation |
| [Shifts/ShiftService.cs](../Cms.Server/Shifts/ShiftService.cs) | Open / close a shift, expected cash, cash payouts, the shift lock of ledger rows |
| [Shifts/ZReport.cs](../Cms.Server/Shifts/ZReport.cs) | Z-report of a shift from its ledger rows |
| [Shifts/LedgerTotals.cs](../Cms.Server/Shifts/LedgerTotals.cs) | Sums of ledger rows by section, shared by the Z-report and the analytics |
| [Analytics/AnalyticsService.cs](../Cms.Server/Analytics/AnalyticsService.cs) | Owner analytics of a period: revenue, payment methods, occupancy, heatmap, checks |
| [Analytics/AnalyticsCsv.cs](../Cms.Server/Analytics/AnalyticsCsv.cs) | CSV of the analytics period |
| [Billing/ClubCurrency.cs](../Cms.Server/Billing/ClubCurrency.cs) | Club currency (UAH, EUR, USD, PLN), display only |
| [Data/BulkInsert.cs](../Cms.Server/Data/BulkInsert.cs) | Bulk insert of complete rows from the EF model (demo reset) |
| [Demo/DemoSeeder.cs](../Cms.Server/Demo/DemoSeeder.cs) | Demo club: 30 days of history, anchored shifts, fast reset |
| [Shifts/CsvExport.cs](../Cms.Server/Shifts/CsvExport.cs) | CSV (UTF-8 with BOM) of the Z-report and of the ledger for a date range |
| [Pos/SaleService.cs](../Cms.Server/Pos/SaleService.cs) | Bar checkout and refunds of receipts |
| [Pos/Stock.cs](../Cms.Server/Pos/Stock.cs) | Atomic stock changes, the stock log, stock reconciliation |
| [Auth/AuditChain.cs](../Cms.Server/Auth/AuditChain.cs) | SHA-256 hash chain of the audit log, one-time seal of older rows, verify |
| [Auth/DeviceEvents.cs](../Cms.Server/Auth/DeviceEvents.cs) | Events reported by a PC afterwards (emergency staff PIN unlock) |
| [CmsDbContext.cs](../Cms.Server/Data/CmsDbContext.cs) | EF Core DbContext with entity definitions |
| [IDeviceRepository.cs](../Cms.Server/Repositories/IDeviceRepository.cs) | Device operations interface |
| [ISessionRepository.cs](../Cms.Server/Repositories/ISessionRepository.cs) | Session operations interface |

**REST API Endpoints** (who may call them in brackets; see the README security section):

```
POST /api/auth/login | logout | setup | password, GET /api/auth/me | status   → staff login (cookie);
                                              login and me carry the club currency (ISO code)
GET/POST/PUT /api/staff                     → staff accounts                  [Owner]
GET/PUT/DELETE /api/settings[/staff-pin]    → lock-screen staff PIN; GET lists the currencies  [Owner]
PUT  /api/settings/currency                 → club currency UAH | EUR | USD | PLN, display only, audited  [Owner; allowed in the demo]
PUT  /api/settings/language                 → lock screen language uk | en, audited; sent to the PCs with the heartbeat  [Owner; allowed in the demo]
PUT  /api/settings/theme                    → club theme cyber | pro-dark | light | arcade and an accent #RRGGBB (3:1 on the
                                              surfaces of both modes, else 400 accent_low_contrast), audited; sent to the PCs
                                              with the heartbeat  [Owner; allowed in the demo]
PUT/DELETE /api/settings/logo               → club logo: the raw PNG or JPEG body, <= 512 KB, <= 1024 x 1024 px, judged by its
                                              bytes; audited without the bytes  [Owner; closed in the demo] (docs/Themes.md)
GET  /api/analytics?period=today|7d|30d (or from=&to=)  → owner analytics of club days  [Owner, Manager]
GET  /api/analytics/export.csv?period=&lang=&sep=       → the same period as CSV (UTF-8 BOM)  [Owner, Manager]
GET  /api/audit                             → audit log, read-only, with the hash of each row  [Owner, Manager]
GET  /api/audit/verify                      → recompute the hash chain, first broken row         [Owner]

POST /api/devices/register       → Register a PC: enrollment token, current key, or "pending"   [agent]
POST /api/devices/enroll-proof   → Proof that the server knows the enrollment token: nonce in, HMAC out (404 without
                                   a token or for an address that is not the server's; 10 a minute per IP)  [anonymous]
POST /api/devices/heartbeat      → Agent heartbeat; returns status, staff PIN hash, the club settings of the lock
                                   screen (client: language, currency, theme, accent, logo hash) and the active session (player, tariff,
                                   package, planned end, balances) for display                  [X-Device-Key]
GET  /api/devices/{id}/commands  → Poll pending commands                          [X-Device-Key, approved]
POST /api/devices/{id}/commands/{cmdId}/ack → Acknowledge command                 [X-Device-Key, approved]
GET  /api/devices                → List all devices                               [all staff]
POST /api/devices/{id}/commands  → Enqueue lock/unlock/restart/logoff/message     [all staff]
POST /api/devices/{id}/approve | reject | revoke, PUT .../zone                    [Owner, Manager, Tech]
GET  /api/player-lockouts, POST /api/player-lockouts/clear {username | id | deviceId}
                                 → player login lockouts (names that are no account: only an id), clear one, audited  [Owner, Manager]
POST /api/devices/{id}/power     → action shutdown | reboot (command queue) | wake (Wake-on-LAN to the MAC from
                                   the heartbeat, Power:WakeBroadcast / Power:WakePort; simulated in the demo),
                                   audited device.power ("simulated" in the demo); "restart" in /commands needs these roles too  [Owner, Manager, Tech]
POST /api/devices/{id}/events    → Agent: emergency staff PIN unlock noted by the lock screen; game_started /
                                   game_stopped of a catalog entry (current game, top games)     [X-Device-Key, approved]
GET  /api/devices/{id}/games     → Agent: active catalog entries of the PC's zone; ETag, 304 with If-None-Match  [X-Device-Key, approved]
GET  /api/games[/{id}]           → Game catalog with zones, initials, colour and the number of plays  [all staff]
POST/PUT/DELETE /api/games       → Catalog entries (delete only without plays), audited game.*  [Owner, Manager]

POST /api/sessions               → Start: tariff (prepaid minutes or open-ended) or packageId;   [Owner, Manager, Cashier]
                                   paymentMethod balance | cash | card, useBonus; free + reason [Owner, Manager];
                                   into a later reservation or event: 409 session_into_reservation /
                                   session_into_event, or
                                   overrideReservation + overrideReason [Owner, Manager; audited]
POST /api/sessions/quote         → The price of a start before the start (same rules; nothing changes)  [front desk]
POST /api/sessions/{id}/end      → End; open-ended: billed per segment, balances first, rest at the desk
                                   (deskMethod cash | card) or as the player's debt (deskMethod debt)
POST /api/sessions/{id}/extend   → Add minutes to a prepaid or package session (never past a cut-off,
                                   never into a later reservation without the override with a reason)
POST /api/sessions/{id}/pause | resume            → Stop / restart the time (PC locks / unlocks); resume: never into
                                   a later reservation without the override with a reason (optional body)
GET  /api/sessions/{id}/transfer-quote?targetDeviceId=[&overrideReservation=true] , POST /api/sessions/{id}/transfer → move to a free PC
                                   (never into a later reservation of that PC without the override with a reason;
                                   the quote with overrideReservation=true gives the price of an overridden move, no reason)
GET  /api/sessions               → The last 200 sessions (active open-ended: currentCost)
GET  /api/sessions/search?status=&player=&pc=&from=&to=&page=&pageSize= → Sessions tab: pages, total  [front desk]
GET  /api/sessions/revenue       → Revenue (PC time + bar net) of today, 7 and 30 club days, from the ledger  [Owner, Manager]
GET  /api/tariffs, POST /api/tariffs/quote        → Tariffs with rules, price of prepaid minutes   [front desk]
POST/PUT/DELETE /api/tariffs     → Tariff with its rule list; DELETE: 409 tariff_in_use while an active session uses it  [Owner, Manager]
GET  /api/packages[?zoneId|deviceId]              → Package catalog, "on sale now" and end time    [front desk]
POST/PUT/DELETE /api/packages    → Package catalog                                [Owner, Manager]
GET  /api/billing/settings, PUT  → Club time zone, cashback tiers (PUT: Owner, Manager)
GET/POST /api/promo-codes, PUT /api/promo-codes/{id}, GET .../{id}/uses → promo codes, audited promo.*  [Owner, Manager]
                                   (applied with promoCode in POST /api/sessions; docs/Promotions.md)
GET  /api/users/search?q=        → Player search of the dialogs: 2+ characters, 20 players at most  [front desk]
POST /api/users/{id}/topup       → Top-up in cash or by card, cashback            [front desk]
POST /api/users/{id}/refund | adjust              → Refund / correction of balance or bonus, reason  [Owner, Manager]
POST /api/users/{id}/debt/pay    → Debt paid in cash, by card or from the balance          [front desk]
POST /api/users/{id}/debt/writeoff → Debt written off with a reason                         [Owner, Manager]
GET  /api/users/{id}/ledger[/check]               → Player ledger, reconciliation with the balances  [front desk]
GET  /api/ledger, /api/ledger/reconcile           → Club ledger (read-only), reconciliation of all players  [Owner, Manager]
GET  /api/ledger/export.csv?from=&to=&lang=&sep=  → Ledger of a club-time date range as CSV (UTF-8 BOM)  [Owner, Manager]

GET  /api/shifts/current         → Open shift, expected cash (Owner, Manager only: blind close)  [front desk]
POST /api/shifts                 → Open a shift with an opening float (one open shift)          [front desk]
POST /api/shifts/{id}/close      → Close with the counted cash: expected cash and variance      [opener, Owner, Manager]
POST /api/shifts/{id}/payout     → Cash out of the drawer with a reason                         [Owner, Manager]
GET  /api/shifts[/{id}]          → Shifts (cashier: own shifts)                                 [front desk]
GET  /api/shifts/{id}/report[.csv] → Z-report (cashier: own shift after the close)              [front desk]
GET  /api/products[?includeInactive|lowStockOnly], /{id}, /movements → catalog, stock log      [front desk]
POST/PUT/DELETE /api/products    → Products and prices (delete only without history)            [Owner, Manager]
POST /api/products/{id}/restock  → Delivery: who, when, how many                                [front desk]
POST /api/products/{id}/correction → Stock count with a reason                                  [Owner, Manager]
GET  /api/products/stock/check   → Stock against the stock log                                  [Owner, Manager]
POST /api/sales, GET /api/sales[/{id}] → Bar checkout (cash | card | balance), receipt log      [front desk]
GET  /api/sales/search?number=&from=&to=&userId=&beforeId= → Receipts of any shift              [front desk]
POST /api/sales/{id}/refund      → Refund of a receipt with a reason; also of a closed shift (the  [Owner, Manager]
                                   money goes out of the open shift); older than pos.refunds days: [Owner]
PUT  /api/settings/refunds       → The age (days) from which a refund needs the owner (audited)   [Owner]
GET  /api/reservations?date=     → The club day: zones with their PCs, the reservations that touch the day, open requests  [front desk]
POST /api/reservations           → Book {deviceId | zoneId, date, time (club), durationMinutes, userId | guestName, deposit, note}  [front desk]
PUT  /api/reservations/{id}      → Move (PC or zone, date, time, duration, note)                         [front desk]
POST /api/reservations/{id}/confirm | decline | cancel | check-in  → requests; cancel returns a deposit;
                                   check-in starts the session (mode minutes | package | open | balance)  [front desk]
POST /api/reservations/{id}/check-in-quote → The price of the check-in: deposit applied, balance after  [front desk]
GET/PUT /api/reservations/settings → hold, grace period, deposit of a no-show (PUT: Owner, Manager; audited)
GET  /api/ledger/holds           → reservation deposits against their ledger rows                [Owner, Manager]
GET  /api/devices/{id}/bar-menu  → products in stock, limits, can the player pay from the balance   [X-Device-Key, own PC]
POST /api/devices/{id}/orders    → bar order {items, payment balance | desk} during a session    [X-Device-Key, own PC]
POST /api/devices/{id}/orders/cancel → the player cancels the new order                            [X-Device-Key, own PC]
GET  /api/orders                 → the queue: open orders, the last closed ones, the count of new ones  [front desk]
POST /api/orders/{id}/preparing | deliver {paymentMethod for desk orders} | cancel {reason}         [front desk]
GET/PUT /api/orders/settings     → on/off, the most per order (PUT: Owner, Manager; audited)
GET  /api/public/booking         → booking page: on/off, zones (PCs, price now), days, durations   [public, 120/min per IP]
GET  /api/public/theme           → club theme, accent, SHA-256 of the logo (admin UI and /book ask every 10 s)  [public]
GET  /api/public/theme/logo      → the logo bytes with the detected type, nosniff, 5-minute cache; 404 without a logo  [public]
GET  /api/public/booking/availability?date=&duration= → free capacity per zone and start, nothing else  [public]
POST /api/public/booking         → request (zone, date, time, duration, name, phone; honeypot "website")  [public, 5 per
                                   10 min per IP, 3 a day and 2 open per phone, body <= 2 KB]
POST /api/users/login            → Check a player password or PIN (older launchers; starts nothing)   [public; the limits of /api/player/login]
GET  /api/player/status, POST /api/player/login | logout → the player page /player (off by default)   [public; login 10/min per IP]
GET  /api/player/me              → own balances, sessions, last 50 ledger rows, reservations   [player cookie ccms_player]
GET  /api/devices/{id}/login-offers → Zone tariff now (with its happy hour), 1 / 2 / 3 h prices, packages on sale  [X-Device-Key, approved, own PC]
POST /api/devices/{id}/player-login → Player login on the lock screen + session start, paid from the balance:
                                   offer balance (until used up) | minutes | package; lockout  [X-Device-Key, approved, own PC]
POST /api/devices/{id}/player-logout → The player ends the session of a registered player     [X-Device-Key, approved, own PC]

GET  /health, /api/health        → Health check                                   [public]
GET  /api/demo                   → Demo mode status (banner in the admin UI)      [public]
```

---

### 2. Cms.Agent.Service (Windows Service)

**Technology**: .NET 8 Worker Service, runs as Windows Service

**Entry Point**: [Worker.cs](../Cms.Agent.Service/Worker.cs)

**Responsibilities**:
1. **Registration**: with the enrollment token from the installer (approved at once) or without it
   (the PC waits for staff approval); stores `deviceId` and `deviceKey` in `ClubAgent\private`. The token goes only to
   an explicit server URL, and only after the server proves that it knows the token (`/api/devices/enroll-proof`)
2. **Heartbeat Loop**: Sends a heartbeat every 5 seconds; receives its status and the staff PIN hash
3. **Command Polling**: Fetches and executes pending commands from server
4. **Session Enforcement**: Tracks session end time, manages lock state
5. **State File Management**: Writes `state.json` for Launcher to read

**Lock rule** ([AgentLock.cs](../Cms.Client/AgentLock.cs), tested in `Cms.Client.Tests`): a club PC is locked unless a
session runs on it or staff unlocked it.

| Case | Result |
|------|--------|
| New agent, no `state.json` | Locked (`no_session`) |
| Agent start, the saved state has no active session (also after a staff unlock) | Locked (`no_session` or `manual`) |
| Agent start during a session | Unlocked until the saved end time |
| `session_set` + `unlock` (session start, resume, move) | Unlocked; locks at the end time, also offline (`session_expired`) |
| `unlock` with `{"reason":"staff"}` (staff, no active session) | Unlocked, no time limit, until `lock` or the next agent start |
| Heartbeat: no active session, PC unlocked for a session | Locked (`no_session`); a staff unlock stays |
| `lock` (session end, pause, staff) | Locked (`manual`) |

The server also sends `lock` when a PC registers with the enrollment token or staff approve it, and no session runs on it.

**Supported Commands**:

| Command | Action |
|---------|--------|
| `lock` | Lock the PC (write lock state to file) |
| `unlock` | Unlock the PC. No payload: for a session (its end time applies). `{"reason":"staff"}`: staff unlock of a PC without a session (set by the server) |
| `restart` | Reboot in 5 seconds (`shutdown /r /t 5`; Owner, Manager, Tech) |
| `shutdown` | Shut down in 5 seconds (`shutdown /s /t 5`; Owner, Manager, Tech; only through `/power`) |
| `logoff` | Log off the player's Windows session. The agent is a service in session 0 (LocalService) and cannot do it; it puts a request into `state.json` for one minute, and the lock screen (in the player's session) logs the session off once (`ExitWindowsEx`, forced; `Cms.Client.LogoffTrigger`: only a fresh request made after this lock screen started). On a kiosk PC the agent then restarts Windows when the session has ended: Windows 11 signs ClubUser in only at the start (`Cms.Client.KioskRestartPolicy`; the agent also restarts a kiosk PC after 120 s without a signed-in user, at most 3 times in 60 min) |
| `message` | Show a staff message on the screen of the PC. Payload `{"text"}`. The agent (LocalService, session 0) cannot show a window: it hands the text to the lock screen as a job in `state.json` (like `processes`), and the lock screen shows it once on top, locked or in a session. Acknowledged `done` / `shown`, or `failed` / `lock_screen_unavailable` after 8 s without an answer (see [Staff message](#staff-message)) |
| `session_set` | Set the session end time; `{"endUtc": null}` = no end (open-ended or paused session). It does not unlock |
| `processes` | The process list of the PC. The agent hands it to the lock screen and acknowledges the command with the list (see [Remote process list and kill](#remote-process-list-and-kill)); only through `POST /api/devices/{id}/processes` |
| `kill` | End a process with its child processes. Payload `{"pid", "name", "startedUtc"}`; the lock screen checks them again (PID reuse) and never ends a protected process; only through `POST /api/devices/{id}/processes/kill` |

**Local State Communication** (written every second, also while the server is unreachable):
```
%ProgramData%\ClubAgent\          # players: read only (installer ACL)
├── state.json           # Lock state and reason, why unlocked (unlock: session, staff, none), remaining seconds, time of the last lock change, agent PID, active session, log off request
├── agent_heartbeat.txt  # Agent liveness marker (the launcher locks when it is older than 15 s)
├── staff-pin.json       # PBKDF2 hash of the staff PIN (from the server)
├── client-settings.json # club settings for the lock screen: language, currency, theme, accent, logo hash (from the heartbeat)
├── club-logo.img        # the club logo (PNG or JPEG), only trusted when its SHA-256 is the hash in client-settings.json
├── games.json           # game catalog of this PC's zone with its ETag (fetched every 30 s with If-None-Match)
├── teardown.json        # session teardown settings from the agent's appsettings.json (never from the server)
├── inbox\               # players: create files only (no read, change, delete)
│   └── event-*.json     # note of an emergency PIN unlock (launcher); the agent sends it, then deletes it
└── private\             # SYSTEM, Administrators, agent only
    ├── device.json            # device id + key
    ├── enrollment-token.txt   # from the installer; deleted after the first registration
    └── kiosk-restarts.json    # kiosk PC: the times of the agent's sign-in restarts (at most 3 in 60 min)
```

---

### 3. Cms.Launcher (Kiosk UI)

**Technology**: WPF (.NET 8), runs in full-screen kiosk mode

**Entry Point**: [MainWindow.xaml.cs](../Cms.Launcher/MainWindow.xaml.cs)

**Features**:
- Full-screen overlay when PC is locked
- Session countdown timer display
- Keyboard blocking when locked (via [KeyboardBlocker.cs](../Cms.Launcher/KeyboardBlocker.cs))
- Staff unlock with the staff PIN (`Ctrl+Shift+U`); the owner sets the PIN in the admin UI, the
  launcher verifies it locally against `staff-pin.json`, so it also works offline. No default PIN.
- Fail closed: stays locked when the agent heartbeat is older than 15 s or `state.json` is missing
- Every successful staff PIN unlock leaves a note in `ClubAgent\inbox`; the agent sends it to
  `POST /api/devices/{id}/events` (audit `device.emergency_unlock`), also later when it was down

**Languages**: every text is in `Cms.Client/LauncherTexts.cs` (Ukrainian and English, each text a required
member, so a text missing in one language does not compile). The language and the currency come from
`client-settings.json`; without it the lock screen is Ukrainian with ₴. The UA / EN button on the lock screen
switches the language until the PC locks again.

**Themes** (`Themes/*.xaml`, `ThemeManager.cs`, `MainWindow.Theme.cs`; logic in `Cms.Client.LockScreenTheme`): the window
uses `{DynamicResource}` keys only. When `client-settings.json` has another theme or accent, `ThemeManager` puts the
dictionary of the theme at `Application.Resources.MergedDictionaries[0]`, so the lock screen changes without a restart.
The fonts are embedded (SIL OFL). The logo replaces the "PC CLUB" text when `Cms.Shared.LogoLoader` accepts
`club-logo.img` and Windows decodes it ([Themes.md](Themes.md)).

**Game grid** (`MainWindow.Games.cs`, logic in `Cms.Client`): during a session the session screen shows the
catalog of the PC's zone from `games.json` with search and category chips; a tile is the initials on the entry
colour (no logos). A tile starts the entry only when it passes `Cms.Shared.GameLaunchRules` again: an `.exe`
with an absolute Windows path (no `..`, quotes, wildcards or stream names; `%VARIABLES%` expanded in the
player's session), `steam://rungameid/<AppID>`, or a link with an allowed launcher scheme (steam,
com.epicgames.launcher, uplay, battlenet, origin2, eadesktop, goggalaxy, riotclient, roblox-player; never
http, file or Windows shell schemes). `GameTracker` follows the started process or the configured process name
in the player's session and writes `game_started` / `game_stopped` notes into the agent inbox; the server keeps
one open play per PC (table `GamePlays`), closes it when the session ends, and the PC map and the analytics
("top games": hours inside the period per game) read it.

**Player login** (`MainWindow.Login.cs`, pipe protocol in `Cms.Client/AgentPipe.cs`): a locked PC without a
session shows the login form in the lock screen: user name, PIN or password, and how to pay (from the balance
while it lasts, 1 / 2 / 3 h, or a package of the zone that is on sale now, with prices from
`GET /api/devices/{id}/login-offers`). The lock screen sends the request through the named pipe
`ClubAgent.Launcher` (one JSON line each way, at most 16 KB, 5 s to read; Users: read and write, no
create-instance right; the lock screen checks the pipe server PID against `state.json`). The agent adds its
device key and calls the server. On success the server queues `session_set` and `unlock`; the agent sends a
heartbeat at once, so the session screen shows the player, the balances, the tariff and the time.

**Time from the balance** (`Sessions.LimitToBalance`, `BalanceEndUtc`): an open-ended session billed per minute
at the end like any post-paid session. The server computes when the played time would cost the balances
(bonus + real; the exact post-paid price with rules, step rounding and minimum charge, by binary search over
minutes) and sends that time as the session end, so the agent locks the PC on time also without the server.
A player who starts without the bonus (`useBonus` false, stored as `Sessions.KeepBonus`) gets the end, the automatic
end and the final charge from the real balance only; the bonus stays untouched, also when staff end the session.
Every 5 s the expiry service re-computes it: a top-up moves the end (sent when it moved by 30 s or more), and when
the money is used up the session ends, paid from the balances (a rest after a bar purchase from the balance
becomes debt), audited "balance used up". Pause keeps the end; resume and transfer send the new one. The end
never goes past the hold of a later reservation or event of the PC (phase 23, v1.0.1): a top-up, a resume or a move
cannot take it into the hold, and at the hold the session ends, audited "the hold of reservation #N begins" (or
"event #N"). A reservation or event whose hold or overrun the Owner or a Manager allowed for this session (audited)
does not stop it.

**Warnings**: at 10, 5 and 1 minute left the lock screen plays a sound and shows a small window on top of other
windows (also over a game in borderless mode) for 10 s; the banner on the session screen stays in the last 10
minutes. When the end moves (extension, top-up), warnings that lie behind are not repeated.

**Session teardown** (`MainWindow.Teardown.cs`, logic in `Cms.Client/SessionTeardown.cs`): `TeardownTrigger`
decides that the session of the PC is over (the agent locks the PC and the session seen while unlocked is gone,
or the agent reports `session_expired`; never on a pause, a staff lock during the session or a silent agent).
`ProcessTeardown.Plan` takes the processes of the player's Windows session only: the processes the lock screen
started (same id and name, so a reused id is not killed), the process names of the games it started and the
configured names; never this program, the shell or Windows processes. They are killed with their child
processes (`IProcessTable.Kill(entireTree)`). `DataCleanup` (off by default) deletes the configured paths only
inside the allowed roots: every directory from the root to the target must be a real directory, links inside
the tree are skipped, read-only files are deleted, files in use are errors. Both work behind interfaces
(`IProcessTable`, `IFileSystem`) and are tested with a fake process list, a fake Windows file system and real
symbolic links on Linux. The note goes to the inbox; the server audits `device.session_teardown`.

**State Polling**:
- Reads `state.json` every 2 seconds
- Shows/hides lock overlay based on `isLocked` field
- Displays remaining time from `remainingSeconds` field

---

### 4. Admin UI (Next.js)

**Technology**: Next.js 15 (static export), React 19, Tailwind CSS

**Entry Point**: [page.tsx](../admin-ui/app/page.tsx)

**Features**:
- Real-time device list (polls every 5 seconds)
- Device status indicators (online/offline)
- Quick action buttons: Lock, Unlock, Restart, Start Session
- Session duration prompt
- Desk: bar checkout (touch tiles, cash / card / balance), shift (open, blind close, payouts, ledger CSV),
  stock (deliveries, stock counts, stock log); printable Z-report page `zreport.html?id=N`
- Owner analytics (`app/analytics-tab.tsx`): tiles, revenue per day or hour, payment methods, occupancy per
  zone, heatmap weekday × hour, top products, cash variance, reconciliation line; plain SVG / HTML charts
- Ukrainian and English on every screen (`app/i18n.ts`, switch in the top bar and on the login page; a switch
  reloads the page)
- Club currency: `t` replaces the hryvnia sign in every text with the club symbol (`setCurrency`, from
  `/api/auth/me`, which the UI polls every 5 s); amounts keep two decimals

---

## Data Model

```mermaid
erDiagram
    DeviceEntity {
        Guid Id PK
        string Hostname
        string OsVersion
        string AgentVersion
        string DeviceKey UK
        DateTimeOffset LastSeenUtc
        string LastIp
    }

    SessionEntity {
        Guid Id PK
        Guid DeviceId FK
        DateTimeOffset StartUtc
        DateTimeOffset EndUtc
    }

    HeartbeatEntity {
        Guid Id PK
        Guid DeviceId FK
        DateTimeOffset CreatedUtc
        double CpuPercent
        double MemPercent
        string ActiveUser
        string Ip
    }

    DeviceEntity ||--o{ SessionEntity : "has"
    DeviceEntity ||--o{ HeartbeatEntity : "has"
```

---

## Billing (sessions, tariffs, packages, money)

```mermaid
erDiagram
    TariffEntity ||--o{ TariffRuleEntity : "time-of-day rules"
    ZoneEntity ||--o{ TariffEntity : "zone tariffs"
    ZoneEntity ||--o{ PackageEntity : "packages"
    SessionEntity ||--o{ SessionSegmentEntity : "play time per PC / tariff"
    UserEntity ||--o{ LedgerEntryEntity : "money movements (append-only)"
    SessionEntity }o--|| PackageEntity : "bought package"
```

- **Club time.** Rules and package windows use the club time zone (`Club:TimeZone`, default
  Europe/Kyiv); the server may run in UTC. Prices are looked up per club-local minute, so rule
  boundaries, midnight and DST changes split a session into slices with their own price.
- **Rules.** A tariff has a base price and an ordered rule list (days of the week the window starts
  on, start, end — end ≤ start runs past midnight, price). The first matching rule wins.
- **Prepaid vs. post-paid.** Prepaid minutes are priced when the session starts (exact minutes, the
  minimum charge applies). Open-ended time is priced at the end from its segments: each segment with
  its tariff and rules; the total time is rounded up to the tariff step (the first 10 s of a started
  step are free); the minimum charge applies when anything was played.
- **Segments.** Start opens a segment; pause closes it; resume opens a new one; a transfer closes the
  segment on the old PC and opens one on the new PC with the new zone's tariff.
- **Packages.** Fixed price per zone: duration, time window with a cut-off, or both. A session with a
  cut-off never runs past it (pause, transfer, extend). A move to another zone uses the package of the
  same kind there and pays the pro-rated price difference; a move to a cheaper zone refunds nothing.
- **Ledger.** `LedgerEntries` is append-only (trigger + `SaveChanges` guard). Columns: balance delta,
  bonus delta, desk amount (cash/card in or out), balances after the row, method, session, package,
  reason, staff member. Players' `Balance` / `BonusPoints` are cached sums changed only together with a
  row (single conditional `UPDATE`, never below zero). `GET /api/ledger/reconcile` and the player check
  compare them with the sums and the chain of "balance after" values. The table `Transactions` of
  earlier versions is copied once (`LedgerBackfill`) and not written any more.
- **Bonus.** Cashback tiers on top-ups (`billing.bonus_topup_rules`). Bonus pays only for PC time
  (sessions, packages, extensions, transfer differences), bonus first unless `useBonus = false`; it is
  never refunded; a refund takes back the cashback of the refunded amount.

## Bar, stock, shifts, debt and the audit chain

```mermaid
erDiagram
    ShiftEntity ||--o{ LedgerEntryEntity : "ShiftId (rows of the shift)"
    ShiftEntity ||--o{ SaleEntity : "receipts of the shift"
    SaleEntity ||--o{ SaleItemEntity : "lines"
    SaleEntity |o--o| SaleEntity : "refund receipt -> sale (unique)"
    ProductEntity ||--o{ StockMovementEntity : "stock log (append-only)"
    SaleEntity ||--o{ LedgerEntryEntity : "SaleId (bar_sale / bar_refund)"
    UserEntity ||--o{ LedgerEntryEntity : "Balance, BonusPoints, Debt = sums"
    AuditLogEntity ||--|| AuditLogEntity : "PrevHash -> Hash"
```

- **Shift rule.** While a shift is open, `Ledger.AppendAsync` stamps every ledger row with its id.
  Cash and card rows need an open shift (`Shifts:RequireOpenShift`, default true): `CmsDbContext`
  refuses such a row without a shift (`ShiftRequiredException` → 409 `shift_required`, the transaction
  rolls back). Balance and bonus rows do not need a shift. One open shift at a time (partial unique
  index). PostgreSQL: a payment share-locks the open shift row (`FOR SHARE`), the close locks it
  (`FOR UPDATE`), so a payment either belongs to the shift and is counted or is refused.
- **Expected cash** = opening float + the sum of `DeskAmount` of the cash rows of the shift (cash
  sales and top-ups, cash debt payments, minus cash refunds and payouts). Variance = counted − expected.
  A cashier closes blind (the expected cash is not shown before the count). A closed shift is final
  (no API, `SaveChanges` guard, trigger).
- **Z-report** (`Shifts/ZReport.cs`): built only from the ledger rows of the shift, every desk amount in
  exactly one section, so it always reconciles with the ledger (`ledger.reconciled`).
- **Bar.** A receipt (`Sales` + `SaleItems`) and one ledger row (`bar_sale`). Stock: a conditional
  `UPDATE ... WHERE StockQuantity >= n` per tracked product (never below zero) and a `StockMovements`
  row; `Products.StockQuantity` is the cached sum of the stock log. A refund is a receipt of kind
  `refund` that points to the sale (unique index: one refund per sale) and a `bar_refund` ledger row.
  Lock order on PostgreSQL: player row, product rows by id, open shift, audit chain.
- **Refund of a receipt of another shift** (phase 20). The receipt search (`GET /api/sales/search`) finds receipts
  of every shift. Only the owner or a manager refunds a receipt. The refund receipt and its `bar_refund` row belong
  to the open shift. The row names the receipt and its shift (message key `l.bar_refund+l.p.of_shift`). The closed
  shift, its ledger rows and its Z-report do not change. A receipt older than `pos.refunds` days (default 30) needs
  the owner. The audit row `sale.refunded` names both shifts and the age of the receipt.
- **Debt.** `Users.Debt` changes only with a ledger row (`DebtDelta`, `DebtAfter`), like the balances.
- **Audit chain.** `Hash = SHA-256(PrevHash + "\n" + JSON ["v1", time (UTC, µs), actor id, actor,
  role, action, target type, target id, summary, details, IP])`, hex. A row with a message key (phase 20) uses
  `"v2"` and adds the key and its arguments at the end, so the hash covers what the UI shows. Rows without a key
  keep v1: no old row changes. Appends run one at a time
  (PostgreSQL `pg_advisory_xact_lock`; SQLite has one writer). A closed shift stores the head
  (`AuditHeadId`, `AuditHeadHash`). `AuditChain.VerifyAsync` reports the first broken row: hash,
  link, missing, anchor. Rows of an older version are hashed once at start (`audit.chain_sealed`).

- **Message keys** (phase 20). New ledger and audit rows store `MessageKey` ("base+part+part") and `MessageArgs`
  (JSON) next to the stored text (`Auth/TextMessage.cs`, `Auth/Messages.cs`). The admin UI and `/player` translate
  them (`msg` in `admin-ui/app/i18n.ts`). A new audit row without an explicit text gets the key `a.` + action, and the
  UI takes its arguments from the details. Rows of older versions and keys without a UI text show the stored text.

## Owner analytics, currency and the demo seed (phase 5)

- **One set of sums.** `LedgerTotals` adds up ledger rows by section (PC time by payment method, bar sales and
  refunds, top-ups, balance refunds, bonus, debt, payouts, corrections, cash and card at the desk). The Z-report
  uses it for the rows of a shift, the analytics for the rows of a period, so both follow the same rules.
- **Period.** Club days in the club time zone: today, 7 days (today and 6 before), 30 days, or `from`/`to`
  (at most 366 days, not in the future). The period ends at the end of its last day or now. SQLite cannot compare
  `DateTimeOffset` in SQL, so rows are filtered in memory there (PostgreSQL filters in SQL).
- **Revenue** = PC time (`session_charge`, `package_purchase`: the value sold, whatever paid it: cash, card,
  balance, bonus, debt) + bar (`bar_sale` − `bar_refund`). By method: cash, card, balance (time and bar), bonus and
  debt (time only); the methods add up to the revenue. Top-ups are deposits and are shown apart. Average ticket:
  PC time / paid sessions (sessions with a time row in the period), bar sales / receipts.
- **Occupancy** from `SessionSegments` joined with `Sessions` (a pause closes a segment; an open segment ends now
  or at the planned end of a prepaid session). Segments are clipped to the period, merged per PC and split at the
  club hour boundaries (DST: the skipped hour has no time, the repeated hour has two hours). Busy minutes ÷ (approved
  PCs × minutes of the period up to now): overall, per zone (PCs without a zone in "no zone"), per chart bar
  (day, or hour for a one-day period) and per heatmap cell (weekday × hour; `null` = not in the period).
- **Checks.** `reconciled`: every desk amount is in exactly one section and the methods add up. `zReports`: the
  sums of ALL ledger rows of the shifts that lie fully in the period (as their Z-reports count them);
  `outsideShifts`: the other rows of the period; `shiftsAddUp`: the two give the period totals. Tests compare the
  analytics with `ZReport.BuildAsync` and with sums made directly from the ledger rows.
- **Index.** Migration `AnalyticsIndexes`: `IX_SessionSegments_EndUtc` (SQLite: added by the schema upgrader).
- **Currency.** `ClubSettings["club.currency"]` = UAH (default), EUR, USD or PLN; `CmsDbContext.CurrencyAsync()`
  reads it once per request. New ledger descriptions and audit summaries take its symbol; CSV money headers name it
  ("Сума, €" / "Amount, EUR"). Amounts are never converted.
- **Demo seed.** The whole club is planned in memory (30 days of play per PC from an hourly occupancy profile,
  players never on two PCs at once, the bar, the shifts, the audit log) with ids in date order. The audit chain is
  computed with `AuditChain.Compute`; each shift is closed with `ShiftService.ApplyClose` at its place in the chain,
  so its anchor is the last row before its `shift.closed` row, exactly as a real close stores it. The rows are
  written with `BulkInsert` (PostgreSQL: one TRUNCATE of the big tables, binary COPY, the foreign keys of the bulk
  tables dropped and added back with their saved definitions inside the reset transaction, sequences set after the
  seeded ids; SQLite: prepared single-row inserts). Then about 15 reservations and two booking requests go through
  `ReservationService` (deposits in the ledger, audit rows at the head of the chain). A reset takes about 1.1 s on
  PostgreSQL and 0.7 s on SQLite (phase 7 measurement; the first one after a start 2 to 4 s).

## Reservations (phase 7)

- **Model.** `Reservations`: status (requested, confirmed, checked_in, cancelled, declined, no_show, expired), the PC
  (`DeviceId`) or the zone (`ZoneId`, any PC; `AssignedDeviceId` = the PC held at the hold or used at check-in), start,
  end, `StartDay` (club date as a day number: SQLite cannot compare `DateTimeOffset` in SQL), the player or a name
  (personal data), deposit and its state, the session after check-in, a concurrency stamp.
- **No double booking.** Every change takes the reservation lock (PostgreSQL `pg_advisory_xact_lock`; SQLite: one
  writer) and checks the PC and the zone plan (`Reservations/ReservationPlan`): reservations on one PC never overlap,
  and every any-PC reservation keeps one PC of its zone for its whole time (greedy, best fit; it may refuse a rare
  set, it never over-books). A checked-in reservation occupies the PC of its session until the session ended.
- **Hold.** `ReservationHolds.ActiveAsync`: a confirmed reservation of the PC from `HoldMinutes` before the start
  until `GraceMinutes` after it. `SessionService.StartAsync` and `TransferAsync` refuse another session there
  (`pc_reserved`) unless the Owner or a Manager overrides it; the check-in of the reservation passes
  (`CheckInReservationId`). The heartbeat carries the hold (`ClientReservationInfo`: id, nickname or first name, club
  time) for the lock screen; the player login of the reserved player checks in, others get `pc_reserved`.
- **A later reservation** (phase 20). `ReservationHolds.NextAsync` finds the next confirmed reservation of the PC. A
  start, a package, open-ended time (12 hours ahead), time from the balance, an extension (also +30 min), a resume
  (phase 23) and a move to another PC (phase 23; checked on the target PC, also by the transfer quote) must end before
  its hold begins. Else the server answers 409 `session_into_reservation` with the name, the start, the latest
  end and the most minutes. The check-in of a reservation must also end before the hold of the next reservation: its
  own booked end does not win over that hold (phase 23). The Owner or a Manager
  overrides it with `overrideReservation` and `overrideReason` (audited `reservation.overrun_overridden`). Any-PC
  reservations without an assigned PC are not part of this check. An event limits its PCs the same way (v1.0.1,
  `EventHolds.NextAsync`, hold from the hold time before the start until the end): 409 `session_into_event` with
  the same arguments, the same override (audited `event.overrun_overridden`); the earlier hold of a reservation and
  an event counts, and the own event of a session of a player of the event does not limit it. The admin UI has the override for a
  start, a check-in, an extension, a resume and a move (phase 25), for the Owner and a Manager only. A move also
  shows the override of a held target PC (`pc_reserved`, `pc_event`), and its quote asks with
  `overrideReservation=true`, so the price shows before the move.
- **Check-in** runs in the reservation transaction; `SessionService.StartAsync` joins it (`Data/JoinedTransaction`),
  so a failed start leaves the reservation and the deposit unchanged.
- **Price before the start** (phase 20). `SessionService.PlanStartAsync` decides a start once: tariff or package, happy
  hour, tier or promo discount, payment method, holds. `StartAsync` executes the plan. `QuoteStartAsync` shows it with
  the split into bonus, balance and desk and the balances after (`POST /api/sessions/quote`). The check-in quote
  (`POST /api/reservations/{id}/check-in-quote`) runs the same checks and puts the held deposit onto the balance first.
- **Jobs** (`ReservationJobService`, every 15 s): no-show after the grace period, expired requests, a PC for an
  any-PC reservation when its hold begins.
- **Deposit in the ledger.** `deposit_hold` (−balance), `deposit_release` (+balance: applied at check-in or returned),
  `deposit_kept` (no balance change; PC time revenue paid from the balance). `LedgerTotals` has the three sums (the
  Z-report, the analytics and both CSVs show them); the average session leaves kept deposits out. `Billing/Holds`
  checks every reservation: hold − release − kept = the deposit while held, else 0.

### Bar orders from the lock screen (phase 7)

- `BarOrders` + `BarOrderItems` (name and price copied when ordered): status new, preparing, delivered, cancelled;
  payment balance (prepaid) or desk; one open order per PC (partial unique index `IX_BarOrders_DeviceId_Open`).
- `Pos/BarOrderService`: a prepaid order takes the money from the real balance at once (`Wallet.TryChargeAsync`,
  purpose bar) and writes `order_hold`; the delivery claims the order (concurrency stamp), releases the hold
  (`order_release`) and calls `SaleService.SellAsync` with the order prices inside the same transaction (it joins it),
  so a sale that fails (sold out, no shift for a desk order) leaves the order and the hold as they were. `LedgerTotals`
  counts the held and released orders (not revenue; the bar sale is the revenue); `Billing/Holds` checks each order.
- The heartbeat brings the order of the session (`ClientSessionInfo.Order`) to `state.json`; the lock screen shows
  its state (`Cms.Client.OrderNotice`). The cart and its limits are `Cms.Client.BarCart`; the WPF panel
  (`MainWindow.Orders.cs`) only draws them. The admin UI polls `GET /api/orders` with the other data (badge, a Web Audio
  tone when the number of new orders grows).

### Public booking page (phase 7)

- `admin-ui/app/book/page.tsx` → static `book.html` (nginx: `/book`; the Windows server rewrites `/book` itself).
  No text before the first render (the static HTML is Ukrainian; an English browser would else get a hydration error).
- `PublicBookingController` ([AllowAnonymous]): availability from `ReservationService.FreeCapacityAsync` (per slot the
  zone plan of the confirmed and checked-in reservations that overlap it, plus the running sessions until their
  planned end or one hour); requests through `ReservationService.RequestAsync` under the reservation lock (the open
  requests of the phone, the free capacity again). Limits: rate limiter policies `booking-write` and `booking-read`
  (per IP), `BookingPhoneLimiter` (per phone, in memory), a middleware that refuses a body over 2 KB (also chunked).
- Personal data: `GuestName` and `Phone` only; staff see them in `GET /api/reservations`. The audit row of a request is
  written without the HTTP context (no IP) and without the data. `ReservationService.ErasePersonalDataAsync` (in the
  15-second job) clears them `EraseAfterDays` after the end of the slot and writes the ids to the audit log.

## Events and tournaments (phase 8)

- `Events`, `EventDevices`, `EventTeams`, `EventPlayers`, `EventMatches` (migration `Events`); `LedgerEntries.EventId` for the
  entry fee rows. `Events/EventService` does every change; `Events/EventJobService` starts and finishes events every 15 s.
- Booking: create, move, register, withdraw and cancel run under the reservation lock (PostgreSQL advisory lock, SQLite one
  writer). The open events are fixed items of the reservation plan (`EventHolds.PlanItemsAsync`), so reservations, the
  public page and events see each other.
- Hold: `EventHolds.ActiveAsync` (from the hold time before the start until the end) blocks session starts
  (`SessionService.CheckHoldAsync`) and player logins; the heartbeat sends it as `reservation` with `isEvent = true`.
- Start: one prepaid session per seated player with `SessionService.Event` (common end, free or fixed price, no loyalty
  discount, no hold check); each seat in its own transaction with the player row; errors stay on the seat.
- Money: `event_fee_hold` / `event_fee_release` / `event_fee_kept`; `Billing/Holds.EventFeesAsync`; `LedgerTotals` counts a
  kept fee like a kept deposit.
- Bracket: `Events/Bracket` (pure: standard seeding, byes for the best seeds, results move the winner on).
- Lock screen: `ClientSessionInfo.Event` and `ClientReservationInfo.IsEvent/EndUtc`; texts and logic in
  `Cms.Client/EventNotice`.

## Loyalty tiers (phase 8)

- Setting `loyalty.tiers` (JSON: period in days, tiers with name, from spend, bonus on top-ups %, discount on PC time %);
  `Billing/Loyalty` loads, validates and saves it; `PUT /api/loyalty` is Owner only.
- Spend = real money of the ledger rows of the period (`Loyalty.Spend`: PC time, packages, bar minus bar refunds paid
  from the real balance or at the desk, debt paid, kept deposits and entry fees). PostgreSQL filters the dates in SQL,
  SQLite in memory.
- Top-up: a second `bonus_accrual` row with the tier bonus; a refund reverses cashback + tier bonus of the amount.
- Discount: `SessionEntity.DiscountPercent` (migration `LoyaltyTiers`) is set at the start from the tier of the player
  and applies to the start price, extensions, the post-paid quote at the end, the transfer surcharge and the projection
  of a session from the balance (`Loyalty.Apply`). The ledger rows hold the discounted price.

## Club game-account pool (phase 8)

- `GameAccounts` (encrypted login and secret, masked login) and `GameAccountLeases` (migration `GameAccountPool`);
  `Games.AccountPlatform`. Partial unique indexes: one open lease per account, one per PC and platform.
- `Accounts/GameAccountVault`: Data Protection with the purpose `Cms.GameAccounts.Credentials.v1` (the key ring of the
  data directory). `Accounts/GameAccountService`: add, rotate, on/off, remove (wipes the ciphertext), free, lease (a free
  account of the platform, least recently used first; a unique index violation retries the next one), deliver (once:
  a conditional update of `DeliveredUtc`), and the end of leases (with the session in `SessionService`, every 5 s in
  `SessionExpiryService`, at the start in `Program.cs`).
- PC side: pipe operation `account` (Cms.Client); the agent checks the program of the pipe client
  (`GetNamedPipeClientProcessId`, `AccountPool:LauncherPath`), calls the lease and the credential endpoints and answers
  with `AccountLease`; it writes `account-pool.json` from `AccountPool:Platforms`; the lock screen builds the client start
  with `AccountLogin.Plan` (argument list) and starts the game after it.

## Promo codes, happy hours and the player page (phase 15)

- **Promo codes** (`PromoCodes`, `PromoRedemptions`; migration `PromoCodes`; `Billing/PromoCodes`). `SessionService.StartAsync`
  checks the code before the transaction (`CheckAsync`) and uses it inside (`RedeemAsync`): a conditional `UPDATE` of `UsedCount`
  (enabled, below `MaxUses`; on PostgreSQL it locks the code row), the one use per account (a check after the lock and the unique
  index `(PromoCodeId, UserId)`), the bonus credit, the ledger row `promo_use`, the redemption row, the audit row `promo.redeemed`.
  A percent code becomes `SessionEntity.DiscountPercent` when it is above the tier discount. `PromoCodes.ZoneId` is a plain id
  (no foreign key): a deleted zone leaves a code that matches no PC. `LedgerTotals`: `PromoUses`, `PromoBonus` (also in `BonusIssued`).
- **Happy hours** (migration `HappyHour`). `TariffRuleEntity.IsHappyHour` flows into `PriceRule` and `PriceSlice.HappyHour`;
  `Billing/HappyHours.Find` gives the happy hour of now or the next one within 24 h (tariffs API, login offers);
  `HappyHours.Part` gives the happy-hour part of a charge (amount × list price of the happy slices / list price of all slices),
  stored in `LedgerEntryEntity.HappyHourAmount` of the PC time rows; `LedgerTotals.HappyHourTime`; `AnalyticsReport.HappyHour`.
- **Player page** (`Auth/PlayerAuth`, `Controllers/PlayerPortalController`, `admin-ui/app/player`). A second cookie scheme
  `Player` (cookie `ccms_player`, path `/api/player`, fixed lifetime, the stamp of the PIN hash checked per request) and the policy
  `Player` that reads only this scheme; the staff policies and the fallback policy read only the staff scheme. The account lockout
  is `PlayerLoginLimiter` (the account counters of the lock screens); the rate limiter policy `player-login` limits per IP; the
  CSRF middleware covers `/api/player`. Config `PlayerPortal:*`, on by default only in demo mode. `/player` is the static
  `player.html` (the server rewrites it; nginx `try_files $uri.html`).

## Remote process list and kill

Staff open a PC (the map or the Devices table), see its processes and end a frozen or forbidden program. Owner, Manager and
Tech only: window titles can show private data of the player (a cashier gets 403 `processes_forbidden`).

- **Why the lock screen does the work.** The agent runs as LocalService in session 0. Windows gives it no window titles of the
  player's session and no right to end the player's processes. So the agent puts a job into `state.json` (like `logoff`). The
  lock screen runs as the player in that session: it reads the processes (`Cms.Client.ProcessProbe`: two samples 1 s apart for
  the CPU use, the main window titles of its session) or ends one, and sends the result to the agent through the pipe
  (`process_result`, only from the installed lock screen). The agent acknowledges the command with it. If the lock screen does
  not answer in 8 s, the agent answers `{"error":"lock_screen_unavailable"}`. A job never holds up a lock or an unlock.
- **Rules** (`Cms.Shared.RemoteProcesses`, tested on Linux). Protected: session 0, another Windows session, the Windows and shell
  names (System, csrss, winlogon, lsass, svchost, dwm, explorer and similar; also the shell of Windows 11 that runs in the
  player's session, such as sihost, ShellHost, CrossDeviceResume, StartMenuExperienceHost, SearchHost, TextInputHost) and the club
  programs (`Cms.Agent.Service`, `Cms.Launcher`). The check is by name: a new Windows shell process needs an entry in
  `RemoteProcesses.WindowsNames`. A kill needs the same pid, name and start time as in the list (PID reuse); a start time that Windows did not
  give (a process of another user) must be unknown in both. The list has at most 400 rows (the player's programs stay), names
  64 and titles 120 characters. Start time and CPU are empty for processes of other users (access denied).
- **Server** (`DeviceProcessesController`). Each request queues `processes` or `kill` and waits up to
  `RemoteProcesses:WaitSeconds` (12 s) for the acknowledgement, in memory (`Devices/CommandWaits`). Codes for the admin UI:
  `pc_offline` (no heartbeat for 20 s; answered at once), `pc_timeout`, `agent_outdated` (an older agent answers "ignored":
  update the club PC software), `lock_screen_unavailable`, `processes_busy` (one list per PC at a time), `process_protected`,
  `bad_kill_request`, `pc_error`. The server refuses protected names itself and marks them protected in the list.
- **Storage and audit.** A process list is never stored: the repository does not write its Result, the request deletes the
  command row, and the clean-up deletes `processes` rows older than 10 minutes. A kill that got no answer and was never
  delivered is expired, so it never runs later. A kill request is audited as `device.process_kill` (who, the PC, the process,
  the session of which player, the result) when it names a known PC and a valid target: every request that goes to the PC (all
  its outcomes, also no answer and an old agent), and two refusals of the server: a protected name (outcome `refused`) and a
  signed-in staff member without the right, for example a cashier (403, outcome `forbidden`). Not audited, because nothing
  goes to the PC and nobody tried to go past a rule: a target that is not valid (400 `bad_kill_request`), an unknown PC
  (404), a PC that is not approved or offline (409; the map shows that state). The list views are not audited (they change
  nothing).
- **Demo.** `Demo/DemoProcesses` answers both commands for the simulated PCs through the same queue (about 1-3 s): a realistic
  list per PC, and a kill removes the process and its children from that list until the session changes (the end of the game
  stops its play on the map). The audit text ends with "(simulated: demo mode)".
- **Limits.** One server process (the waits are in memory, like `DeviceRuntimeState`). The list needs a signed-in Windows user
  with the lock screen running. A program that runs elevated or as another user cannot be ended by the lock screen ("failed",
  with the text of Windows). A kill result that comes after the 12 s wait is stored in the command row only; its audit entry
  says that the PC did not answer in time.

## Staff message

Staff send a message to the screen of a PC (map → Message; `POST /api/devices/{id}/commands` with type `message`, all staff;
audited as `device.command` with the first 200 characters). Windows test 2026-11-30 (MEDIUM 1): before, the agent only wrote
it to agent.log.

- **Path.** The same as the process jobs: the agent puts a job `{"kind":"message","text"}` into `state.json`
  (`Cms.Shared.ProcessJob`), the lock screen takes it once (`Cms.Client.ProcessJobTrigger`, fresh for 15 s) and answers
  `shown` through the pipe (`process_result`, only from the installed lock screen). The agent acknowledges the command `done` /
  `shown`, or `failed` / `lock_screen_unavailable` when the lock screen does not answer in 8 s (nobody signed in to Windows, or
  no lock screen runs), `bad_request` for a message without a text, `busy` with 4 open jobs (`Cms.Client.ProcessJobAnswers`).
  agent.log gets the length of the text, never the text.
- **Text** (`Cms.Shared.StaffMessages`, tested on Linux). Plain text: no control characters (a tab is a space), no direction
  overrides or isolates, at most 8 lines and 500 characters ("…" at a cut). The lock screen puts it into `TextBlock.Text`, which
  never parses markup.
- **Notice** (`Cms.Launcher/StaffMessageNotice`). A top-most window at the top of the screen, in the club language and theme,
  with an OK button; it closes by itself after 60 s. It never takes the focus, so a game keeps the keyboard. The lock guard puts
  it above the lock screen every second while locked, and above a top-most game in a session. A new message replaces the open
  one. Limit: a game in exclusive full-screen mode can hide it until the player leaves the game (Alt+Tab).

## Communication Flow

### Device Registration
```mermaid
sequenceDiagram
    participant Agent as Agent Service
    participant Server as Cms.Server
    participant DB as PostgreSQL

    Agent->>Server: POST /api/devices/register<br/>{hostname, os, version}
    Server->>DB: Create DeviceEntity
    Server-->>Agent: {deviceId, deviceKey}
    Note over Agent: Store deviceKey for auth
```

### Session Lifecycle
```mermaid
sequenceDiagram
    participant Admin as Admin UI
    participant Server as Cms.Server
    participant Agent as Agent Service
    participant Launcher as Launcher

    Admin->>Server: POST /api/sessions<br/>{deviceId, durationMinutes}
    Server->>Server: Create Session
    Server->>Server: Enqueue session_set + unlock
    Server-->>Admin: SessionView

    loop Every 1s
        Agent->>Server: GET /api/devices/{id}/commands
        Server-->>Agent: [{type: session_set, endUtc}]
        Agent->>Agent: Set _sessionEndUtc
        Agent->>Agent: Write state.json
    end

    loop Every 2s
        Launcher->>Launcher: Read state.json
        Launcher->>Launcher: Update countdown
    end

    Note over Agent,Launcher: When time expires
    Agent->>Agent: Set isLocked=true
    Launcher->>Launcher: Show lock overlay
```

---

## Deployment Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                     Admin Workstation                        │
│  ┌─────────────────┐                                        │
│  │   Admin UI      │◄────────────── HTTP :3000              │
│  │   (Next.js)     │                                        │
│  └────────┬────────┘                                        │
│           │                                                  │
└───────────┼──────────────────────────────────────────────────┘
            │ REST API
            ▼
┌─────────────────────────────────────────────────────────────┐
│                      Server (On-Prem)                        │
│  ┌─────────────────┐     ┌─────────────────┐                │
│  │   Cms.Server    │────►│   PostgreSQL    │                │
│  │   (Kestrel)     │     │   :5432         │                │
│  │   :5081         │     └─────────────────┘                │
│  └─────────────────┘                                        │
└───────────┬──────────────────────────────────────────────────┘
            │ HTTP Polling
            ▼
┌─────────────────────────────────────────────────────────────┐
│                    Gaming PC (Windows 11)                    │
│  ┌─────────────────┐     ┌─────────────────┐                │
│  │ Cms.Agent       │────►│ state.json      │                │
│  │ (Windows Svc)   │     └────────┬────────┘                │
│  └─────────────────┘              │                         │
│                                   ▼                         │
│                      ┌─────────────────┐                    │
│                      │  Cms.Launcher   │                    │
│                      │  (WPF Kiosk)    │                    │
│                      └─────────────────┘                    │
└─────────────────────────────────────────────────────────────┘
```

---

### Server deployment options

The club PCs always run Windows (agent + launcher). The server has two equal options:

| | Windows PC (installer) | Docker compose |
|---|---|---|
| Server process | `ClubServer` Windows service (`Cms.Server.exe`) | `ccms-server` container (Linux, ASP.NET Core 8) |
| Admin UI | static files in the server `wwwroot` | `ccms-admin-ui` container (nginx), proxies `/api` to the server |
| Database | SQLite (default) or PostgreSQL | PostgreSQL 16 container |
| Club URL | `http://<server>:5081` | `http://<server>:5081` |
| Schema | SQLite: created on start; PostgreSQL: EF Core migrations on start | EF Core migrations on start |

In both cases the admin UI calls the API on its own origin (`/api/...`). For a public demo behind an
ingress, route `/` to the admin UI and `/api` to the server. See the [README](../README.md) for
commands and [ClubDeployment.md](ClubDeployment.md) for the club network.

---

## Security Considerations

| Aspect | Implementation |
|--------|----------------|
| **Staff login** | Cookie (HTTP-only, SameSite=Strict), roles Owner / Manager / Cashier / Tech, CSRF header + Origin check |
| **Passwords** | ASP.NET Core Identity PasswordHasher (salted PBKDF2) for staff and players |
| **Agent Authentication** | `X-Device-Key` header; the server stores only its SHA-256 hash |
| **PC enrollment** | Enrollment token from the installer, or staff approval of a pending PC. The setup and the agent send the token only after the server proves that it knows it (nonce, HMAC-SHA256 with a PBKDF2 key, bound to the server address) |
| **CORS** | Same origin only; `Cors:AllowedOrigins` for exceptions |
| **Staff Unlock** | Staff PIN set by the owner, PBKDF2 hash verified locally by the launcher |
| **Fail-Closed** | Launcher stays locked when the agent is silent (>15 s) |
| **Audit log** | Append-only table (database trigger), SHA-256 hash chain with a verify endpoint (Owner), shift anchors; read-only page for Owner and Manager |
| **Money ledger** | Append-only table (database trigger); balances and debt change only with a ledger row; reconciliation endpoint; cash and card rows need an open shift |
| **Receipts, stock, shifts** | Receipts and the stock log are append-only (triggers); a closed shift cannot be changed; blind close for cashiers |

---

## Technology Stack

| Layer | Technology |
|-------|------------|
| **Server** | .NET 8, ASP.NET Core, EF Core, PostgreSQL |
| **Agent** | .NET 8 Worker Service, Windows Service |
| **Launcher** | .NET 8, WPF, Windows Low-Level Keyboard Hook |
| **Admin UI** | Next.js 15 (static export), React 19, Tailwind CSS |
| **Build** | Visual Studio 2022, dotnet CLI, npm |

---

## Related Documentation

- [ProjectPlan.md](ProjectPlan.md) — Strategy, milestones, and detailed planning
- [TestChecklist.md](TestChecklist.md) — Manual testing procedures
