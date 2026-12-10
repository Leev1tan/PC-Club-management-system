# Changelog

The version of a release is its git tag (`v1.2.3`): the release workflow builds the packages with it. The notes of
the versions before 1.0.1 are the messages of their tags (`git tag -n99 v1.0.0`).

## 1.0.1

v1.0.1: bug-fix release. Since v1.0.0: a faster agent path and five fixes from the code audit of v1.0.0.

- Speed: the agent requests (register, heartbeat, command poll, ack) are asynchronous, read the PC, its key and the
  empty command queues from memory, and the heartbeat of a PC in use needs one query; the database contexts come from
  a pool. Measured on 2 CPUs: the server collapsed at about 50 PCs before, now it serves 2000 PCs with 0 errors.
  New setting `Devices:HotPathCache` (default `true`): set it to `false` when more than one server process uses one
  database.
- A tariff that an active session uses (running or paused, also on an earlier PC of a moved session) cannot be
  deleted: 409 `tariff_in_use`. Before, the delete made the open time of that session free.
- `POST /api/users/login` (older launchers) has the limits of the player page: per client IP
  (`PlayerPortal:LoginsPerIpPerMinute`), 5 failures lock the name (also on the player page, never on the club PCs),
  and 30 failures a minute from anywhere pause it. Before, one IP could try a PIN on every name.
- Admin UI: Start and Check in wait for the new price before they can be pressed. Before, a fast click took the old
  price that the screen still showed.
- Admin UI: the dashboard reads only the active sessions every 5 s (`GET /api/sessions/active`). Before, it read
  every session ever, and an old active session could fall off the screen.
- Windows server installer: the firewall rules for TCP 5081 and UDP 5082 let in the local subnet only. An update
  replaces the open rules of v1.0.0. If staff or club PCs are in another subnet, add a rule for it
  (docs/ClubDeployment.md, Option A).
