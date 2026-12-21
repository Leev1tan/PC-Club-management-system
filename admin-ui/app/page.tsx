'use client';
import { Fragment, useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { AuthStatus, Me, api, apiError, errorText, getJson, isOffline, permissions, postJson, setUnauthorizedHandler } from './api';
import { LangSwitch, LoginScreen, SetupScreen, roleLabel } from './auth';
import { AnalyticsTab } from './analytics-tab';
import { AuditTab, SettingsTab, StaffTab } from './admin-tabs';
import { ApiError, Tariff, isOverrun } from './billing';
import { cash, clock, dateOnly, dateTime, fmt as fmtText, lang, locale, methodLabel, money, setClubZone, setCurrency, t } from './i18n';
import { PlayerCard } from './player-card';
import { PosTab } from './pos-tab';
import { EndSessionDialog, ExtendConflictDialog, ResumeConflictDialog, StartSessionDialog, TransferDialog } from './session-dialogs';
import { ZONE_COLORS } from './palettes';
import { pressable } from './pressable';
import { ClubLogo, ClubThemeProvider, ModeToggle, useClubTheme } from './theme';
import { isNewStyle, navOf } from './styles';
import { LanshiftMark, NavTab, TabBar, TopNav, UserMenu } from './style-nav';
import { HallView, StyleDashboard } from './halls';
import { Seat, buildHall } from './halls/model';
import { GamesTab } from './games-tab';
import { LoginLockouts } from './lockouts';
import { CheckInDialog, ReservationsTab } from './reservations-tab';
import { EventsTab, PcEvent } from './events-tab';
import { AccountsTab } from './accounts-tab';
import { PcReservation } from './reservations';
import { BarOrder, OrderQueue, OrdersTab, orderChime } from './orders-tab';
import { PowerAction, PowerDialog, PowerTarget } from './power-dialog';
import { ProcessesDialog, ProcessTarget } from './processes-dialog';
import { SessionsTab } from './sessions-tab';
import { ShiftTab } from './shift-tab';
import { StockTab } from './stock-tab';
import { TariffsTab } from './tariffs-tab';
import { HappyHourStrip } from './happy-hour';
import { Icon, IconName } from './icons';

// ===== Types =====
type Zone = { id: string; name: string; color: string; sortOrder: number };
type User = { id: string; username: string; displayName: string; balance: number; bonusPoints: number; createdUtc: string; debt?: number; tier?: string | null };
type Device = {
  id: string; hostname: string; osVersion: string; agentVersion: string;
  lastSeenUtc: string | null; lastIp: string | null; status: string;
  zoneId: string | null; zoneName: string | null; zoneColor: string | null;
  positionX: number | null; positionY: number | null;
  occupancyStatus: string; activeSessionId: string | null; activeUserId: string | null; sessionEndUtc: string | null;
  isLocked?: boolean | null; pendingCommands?: number;
  lockScreen?: string | null; // ok, staff_unlock, silent, unknown, kiosk_signin_failed (from the heartbeat of the agent)
  enrollment?: string; // pending (waits for approval), approved, revoked
  sessionPausedUtc?: string | null; sessionCutoffUtc?: string | null; sessionLabel?: string | null; sessionIsPackage?: boolean;
  currentGame?: string | null; currentGameColor?: string | null; currentGameStartedUtc?: string | null;
  macAddress?: string | null;
  reservation?: PcReservation | null;
  event?: PcEvent | null;
};
type Session = {
  id: string; deviceId: string; deviceHostname: string | null;
  tariffId: string | null; tariffName: string | null; pricePerHour: number | null;
  userId: string | null; username: string | null;
  startUtc: string; endUtc: string | null; status: string;
  totalCost: number; isPrepaid: boolean;
  packageId?: string | null; packageName?: string | null; pausedUtc?: string | null; cutoffUtc?: string | null;
  paymentMethod?: string | null; paidMinutes?: number | null; currentCost?: number | null;
  limitToBalance?: boolean; balanceEndUtc?: string | null;
};
type Revenue = { today: number; week: number; month: number; currency: string };
type Transaction = { id: string; userId: string; amount: number; type: string; description: string | null; createdUtc: string };
type Toast = { id: number; message: string; type: 'success' | 'error' | 'info' };
type DemoInfo = { enabled: boolean; resetIntervalHours: number | null; lastResetUtc: string | null; nextResetUtc: string | null };

// ===== Tab IDs =====
type Tab = 'dashboard' | 'map' | 'devices' | 'sessions' | 'reservations' | 'events' | 'accounts' | 'orders' | 'pos' | 'shift' | 'stock' | 'users' | 'tariffs' | 'games' | 'analytics' | 'audit' | 'staff' | 'settings';
type Need = 'any' | 'frontDesk' | 'management' | 'owner';

// Each tab is shown only to the roles that may use it (the server checks every request again)
const allTabs: { id: Tab; label: string; icon: IconName; section?: string; need: Need }[] = [
  { id: 'dashboard', label: t.nav.dashboard, icon: 'dashboard', section: t.nav.sectionMain, need: 'frontDesk' },
  { id: 'map', label: t.nav.map, icon: 'map', need: 'any' },
  { id: 'sessions', label: t.nav.sessions, icon: 'sessions', need: 'frontDesk' },
  { id: 'reservations', label: t.nav.reservations, icon: 'reservations', need: 'frontDesk' },
  { id: 'events', label: t.nav.events, icon: 'events', need: 'frontDesk' },
  { id: 'pos', label: t.nav.pos, icon: 'pos', section: t.nav.sectionDesk, need: 'frontDesk' },
  { id: 'orders', label: t.nav.orders, icon: 'orders', need: 'frontDesk' },
  { id: 'shift', label: t.nav.shift, icon: 'shift', need: 'frontDesk' },
  { id: 'stock', label: t.nav.stock, icon: 'stock', need: 'frontDesk' },
  { id: 'devices', label: t.nav.devices, icon: 'devices', section: t.nav.sectionManage, need: 'any' },
  { id: 'users', label: t.nav.users, icon: 'users', need: 'frontDesk' },
  { id: 'tariffs', label: t.nav.tariffs, icon: 'tariffs', need: 'frontDesk' },
  { id: 'games', label: t.nav.games, icon: 'games', need: 'management' },
  { id: 'accounts', label: t.nav.accounts, icon: 'accounts', need: 'frontDesk' },
  { id: 'analytics', label: t.analytics.title, icon: 'analytics', section: t.nav.sectionAnalytics, need: 'management' },
  { id: 'audit', label: t.nav.audit, icon: 'audit', need: 'management' },
  { id: 'staff', label: t.nav.staff, icon: 'staff', section: t.nav.sectionAdmin, need: 'owner' },
  { id: 'settings', label: t.nav.settings, icon: 'settings', need: 'management' },
];

// ===== Helpers =====
// Times in the tables: club time, one shared formatter (i18n.ts: dateTime, clock, dateOnly)
const fmtTime = clock;
const fmtDate = dateOnly;
const fmtDateTime = (iso: string) => dateTime(iso);

/** Remaining time; a paused session keeps the time it had at the pause. */
function timeRemaining(endUtc: string | null, pausedUtc?: string | null): string {
  if (!endUtc) return t.ago.open;
  const diff = new Date(endUtc).getTime() - (pausedUtc ? new Date(pausedUtc).getTime() : Date.now());
  if (diff <= 0) return t.ago.over;
  const m = Math.floor(diff / 60000);
  const h = Math.floor(m / 60);
  return h > 0 ? fmtText(t.ago.hm, { h, m: m % 60 }) : fmtText(t.ago.m, { m });
}

function timeAgo(iso: string | null): string {
  if (!iso) return t.ago.never;
  const diff = Date.now() - new Date(iso).getTime();
  const m = Math.floor(diff / 60000);
  if (m < 1) return t.ago.now;
  if (m < 60) return fmtText(t.ago.minutes, { n: m });
  const h = Math.floor(m / 60);
  if (h < 24) return fmtText(t.ago.hours, { n: h });
  return fmtText(t.ago.days, { n: Math.floor(h / 24) });
}

/** The PC menu opens to the left when it does not fit on the right of the screen (right column, phones). */
function keepPopoverOnScreen(el: HTMLDivElement | null) {
  if (!el) return;
  el.style.left = '';
  el.style.right = '';
  if (el.getBoundingClientRect().right > document.documentElement.clientWidth - 8) {
    el.style.left = 'auto';
    el.style.right = '0';
  }
}

// ===== Auth gate: setup screen, login page or the admin UI, all in the club theme =====
export default function Page() {
  return <ClubThemeProvider staff><Gate /></ClubThemeProvider>;
}

function Gate() {
  const [status, setStatus] = useState<AuthStatus | null>(null);
  const [me, setMe] = useState<Me | null | undefined>(undefined); // undefined = still loading

  // The club currency comes with the signed-in staff member; set it before the admin page renders
  const accept = useCallback((who: Me | null) => {
    if (who) { setCurrency(who.currency); setClubZone(who.timeZone); }
    setMe(who);
  }, []);

  const refresh = useCallback(async () => {
    const [st, who] = await Promise.all([getJson<AuthStatus>('/api/auth/status'), getJson<Me>('/api/auth/me')]);
    setStatus(st);
    accept(who);
  }, [accept]);

  useEffect(() => { refresh(); }, [refresh]);
  useEffect(() => { document.documentElement.lang = lang; }, []);
  useEffect(() => {
    // The cookie expired or the account changed: back to the login page
    setUnauthorizedHandler(() => setMe(null));
    return () => setUnauthorizedHandler(null);
  }, []);

  const logout = async () => {
    await postJson('/api/auth/logout').catch(() => undefined);
    setMe(null);
    refresh();
  };

  if (me === undefined) {
    // No text: the static page is rendered in Ukrainian, the browser may show English (no mismatch)
    return (
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100vh', color: 'var(--text-muted)' }}>
        <div style={{ fontSize: 40, animation: 'pulse 1.5s infinite' }} aria-busy="true"><Icon name="games" /></div>
      </div>
    );
  }
  if (!me && status?.setupRequired) return <SetupScreen onDone={accept} />;
  if (!me) return <LoginScreen status={status} onLogin={accept} />;
  return <AdminPage key={me.id + me.role} me={me} onLogout={logout} />;
}

// ===== Main =====
function AdminPage({ me, onLogout }: { me: Me; onLogout: () => void }) {
  const can = permissions(me.role);
  const tabs = allTabs.filter(t => t.need === 'any' || can[t.need]);
  const [activeTab, setActiveTab] = useState<Tab>(can.frontDesk ? 'dashboard' : 'map');
  const [devices, setDevices] = useState<Device[]>([]);
  const [zones, setZones] = useState<Zone[]>([]);
  const [tariffs, setTariffs] = useState<Tariff[]>([]);
  const [users, setUsers] = useState<User[]>([]);
  const [sessions, setSessions] = useState<Session[]>([]);
  const [revenue, setRevenue] = useState<Revenue | null>(null);
  const [toasts, setToasts] = useState<Toast[]>([]);
  const [loading, setLoading] = useState(true);
  const [demo, setDemo] = useState<DemoInfo | null>(null);
  const [offline, setOffline] = useState(false); // the last refresh did not reach the server
  const [zoneFilter, setZoneFilter] = useState<string | null>(null);
  const [, setCurrencyRev] = useState(0); // a new club currency renders every screen again

  // Modal state
  const [zoneModal, setZoneModal] = useState(false);
  const [playerModal, setPlayerModal] = useState(false);
  // Billing dialogs (top-level components: background refreshes do not reset them)
  const [startDialog, setStartDialog] = useState<{ id: string; hostname: string; zoneId: string | null; reservation?: PcReservation | null } | null>(null);
  const [checkInId, setCheckInId] = useState<number | null>(null);
  // New bar orders from the PCs: a badge on the tab and a short tone when one more arrives
  const [newOrders, setNewOrders] = useState(0);
  const [openOrders, setOpenOrders] = useState<BarOrder[]>([]);
  // Styles phase 1: a new style has its own navigation, hall view and dashboard (app/halls/)
  const { theme } = useClubTheme();
  const styled = isNewStyle(theme);
  const nav = navOf(theme);
  const lastNewOrders = useRef<number | null>(null);
  const [transferTarget, setTransferTarget] = useState<Session | null>(null);
  const [endTarget, setEndTarget] = useState<Session | null>(null);
  const [playerCard, setPlayerCard] = useState<{ user: User; form?: 'topup' } | null>(null);
  const [pcPopover, setPcPopover] = useState<string | null>(null);
  const [power, setPower] = useState<{ target: PowerTarget; action: PowerAction } | null>(null);
  const [processesOf, setProcessesOf] = useState<ProcessTarget | null>(null);

  const toastSeq = useRef(0);
  const toast = useCallback((message: string, type: Toast['type'] = 'info') => {
    const id = ++toastSeq.current;
    setToasts(t => [...t.slice(-3), { id, message, type }]); // at most 4 on the screen
    // An error stays longer: it usually needs to be read to the end
    setTimeout(() => setToasts(t => t.filter(x => x.id !== id)), type === 'error' ? 6000 : 3500);
  }, []);

  // Only what the role may read (Tech: PCs and zones; Cashier: no revenue)
  const fetchAll = useCallback(async () => {
    if (can.frontDesk) {
      getJson<OrderQueue>('/api/orders').then(q => {
        if (!q) return;
        if (lastNewOrders.current !== null && q.newCount > lastNewOrders.current) orderChime();
        lastNewOrders.current = q.newCount;
        setNewOrders(q.newCount);
        setOpenOrders(q.open);
      });
    }
    const [d, z, t, u, s, r, meRes] = await Promise.all([
      getJson<Device[]>('/api/devices'),
      getJson<Zone[]>('/api/zones'),
      can.frontDesk ? getJson<Tariff[]>('/api/tariffs') : Promise.resolve(null),
      can.frontDesk ? getJson<User[]>('/api/users') : Promise.resolve(null),
      // Active sessions only: the screen needs no other (the sessions tab pages all of them with /api/sessions/search)
      can.frontDesk ? getJson<Session[]>('/api/sessions/active') : Promise.resolve(null),
      can.management ? getJson<Revenue>('/api/sessions/revenue') : Promise.resolve(null),
      api('/api/auth/me'),
    ]);
    // Without the server the screen keeps the old data: the banner says so
    setOffline(isOffline(meRes));
    const who = meRes.ok ? (await meRes.json().catch(() => null)) as Me | null : null;
    // The owner may change the club currency at any time: every screen follows within one refresh
    if (who && setCurrency(who.currency)) setCurrencyRev(v => v + 1);
    if (d) setDevices(d);
    if (z) setZones(z);
    if (t) setTariffs(t);
    if (u) setUsers(u);
    if (s) setSessions(s);
    if (r) setRevenue(r);
    setLoading(false);
  }, [can.frontDesk, can.management]);

  useEffect(() => {
    fetchAll();
    const iv = setInterval(fetchAll, 5000);
    return () => clearInterval(iv);
  }, [fetchAll]);

  // Esc closes the PC menu, else the top dialog (the same as a click on its background).
  // The process list has its own Esc handling (it waits while a process ends).
  // A click outside the PC cards closes the PC menu.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented) return;
      const overlays = document.querySelectorAll<HTMLElement>('.app-layout .modal-overlay');
      const top = overlays[overlays.length - 1];
      if (top) { if (!top.querySelector('.proc-modal, .proc-confirm')) top.click(); return; }
      setPcPopover(null);
    };
    const onDown = (e: PointerEvent) => { if (!(e.target as Element | null)?.closest?.('.pc-card, [data-pc]')) setPcPopover(null); };
    window.addEventListener('keydown', onKey);
    window.addEventListener('pointerdown', onDown);
    return () => { window.removeEventListener('keydown', onKey); window.removeEventListener('pointerdown', onDown); };
  }, []);

  useEffect(() => {
    getJson<DemoInfo>('/api/demo').then(setDemo);
  }, []);

  // ===== API Actions =====
  const sendCommand = async (deviceId: string, type: string, payload?: object) => {
    const host = devices.find(d => d.id === deviceId)?.hostname ?? '';
    // A log-off closes the games of the player without saving: ask first
    if (type === 'logoff' && !window.confirm(fmtText(t.map.confirmLogoff, { host }))) return;
    const res = await postJson(`/api/devices/${deviceId}/commands`, { type, payload: payload || null });
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    // The command in the words of the menu (not the API code "lock")
    const label = ({ lock: t.map.lock, unlock: t.map.unlock, logoff: t.map.logoff, message: t.map.message } as Record<string, string>)[type];
    toast(fmtText(t.map.commandSent, { type: label ?? type, host }), 'success');
    fetchAll();
    setTimeout(fetchAll, 2500); // the agent usually confirms within 1-2 s
  };

  // Shutdown, reboot, Wake-on-LAN (Owner, Manager, Tech) after a confirmation
  const openPower = (d: Device, action: PowerAction) => {
    const player = d.activeUserId ? users.find(u => u.id === d.activeUserId) : null;
    setPower({
      action,
      target: {
        id: d.id, hostname: d.hostname, macAddress: d.macAddress, online: d.status === 'online',
        sessionOf: d.activeSessionId ? (player ? `@${player.username}` : d.activeUserId ? t.power.player : t.power.guest) : null,
      },
    });
  };

  // The process list of a PC with the end of a process (Owner, Manager, Tech; the server asks the PC)
  const openProcesses = (d: Device) => {
    const player = d.activeUserId ? users.find(u => u.id === d.activeUserId) : null;
    setProcessesOf({
      id: d.id, hostname: d.hostname,
      sessionOf: d.activeSessionId ? (player ? `@${player.username}` : d.activeUserId ? t.power.player : t.power.guest) : null,
    });
  };

  const sendMessage = (deviceId: string, hostname: string) => {
    const text = window.prompt(fmtText(t.map.messagePrompt, { host: hostname }));
    if (text && text.trim()) sendCommand(deviceId, 'message', { text: text.trim() });
  };

  // +30 min: a later reservation of the PC refuses it (server); the dialog then offers the minutes that are left
  const [extendConflict, setExtendConflict] = useState<{ sessionId: string; host: string; minutes: number; error: ApiError } | null>(null);
  const extendSession = async (sessionId: string, minutes: number, host = '') => {
    const res = await postJson(`/api/sessions/${sessionId}/extend`, { minutes });
    if (res.ok) { toast(fmtText(t.session.extended, { minutes }), 'success'); fetchAll(); return; }
    const error = await apiError(res);
    if (isOverrun(error)) { setExtendConflict({ sessionId, host, minutes, error }); return; }
    toast(`${t.common.errorPrefix}: ${error.text}`, 'error');
  };

  // Resume: a later reservation of the PC refuses it when the moved end runs into its hold (server); the dialog then
  // offers the override with a reason to a manager
  const [resumeConflict, setResumeConflict] = useState<{ sessionId: string; host: string; error: ApiError } | null>(null);
  const pauseOrResume = async (sessionId: string, paused: boolean, host = '') => {
    const res = await postJson(`/api/sessions/${sessionId}/${paused ? 'resume' : 'pause'}`);
    if (res.ok) { toast(paused ? t.session.resumedToast : t.session.pausedToast, 'success'); fetchAll(); return; }
    const error = await apiError(res);
    if (paused && isOverrun(error)) { setResumeConflict({ sessionId, host, error }); return; }
    toast(`${t.common.errorPrefix}: ${error.text}`, 'error');
  };

  // The end dialog asks how an open-ended session is paid; it needs the session row
  const endSession = async (sessionId: string) => {
    const session = sessions.find(x => x.id === sessionId)
      ?? (await getJson<Session[]>('/api/sessions/active'))?.find(x => x.id === sessionId);
    if (session) { setEndTarget(session); return; }
    toast(t.errors.session_not_found, 'error');
  };

  const transferSession = async (sessionId: string) => {
    const session = sessions.find(x => x.id === sessionId)
      ?? (await getJson<Session[]>('/api/sessions/active'))?.find(x => x.id === sessionId);
    if (session) setTransferTarget(session);
  };

  const createZone = async (name: string, color: string) => {
    const res = await postJson('/api/zones', { name, color, sortOrder: zones.length });
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return false; }
    toast(fmtText(t.zones.created, { name }), 'success');
    fetchAll();
    return true;
  };

  const deleteZone = async (id: string) => {
    const res = await api(`/api/zones/${id}`, { method: 'DELETE' });
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(t.zones.deleted, 'info');
    fetchAll();
  };

  const assignZone = async (deviceId: string, zoneId: string | null) => {
    const res = await postJson(`/api/devices/${deviceId}/zone`, { zoneId }, 'PUT');
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(t.devices.zoneAssigned, 'success');
    fetchAll();
  };

  // Approval of PCs that registered without the enrollment token
  const deviceAction = async (deviceId: string, action: 'approve' | 'reject' | 'revoke', hostname: string) => {
    if (action !== 'approve' && !window.confirm(fmtText(action === 'revoke' ? t.devices.confirmRevoke : t.devices.confirmReject, { host: hostname }))) return;
    const res = await postJson(`/api/devices/${deviceId}/${action}`);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(fmtText(action === 'approve' ? t.devices.approvedToast : action === 'reject' ? t.devices.rejectedToast : t.devices.revokedToast, { host: hostname }), 'success');
    fetchAll();
  };

  const createPlayer = async (username: string, displayName: string, password: string) => {
    const res = await postJson('/api/users/register', { username, displayName, password });
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return false; }
    toast(fmtText(t.players.created, { username }), 'success');
    fetchAll();
    return true;
  };

  // A dialog with a hidden field typed twice (window.prompt showed the PIN in plain text at the desk)
  const [pinFor, setPinFor] = useState<{ id: string; username: string } | null>(null);
  const setPlayerPin = (userId: string, username: string) => setPinFor({ id: userId, username });
  const savePlayerPin = async (password: string) => {
    if (!pinFor) return false;
    const res = await postJson(`/api/users/${pinFor.id}/password`, { password });
    toast(res.ok ? t.players.pinChanged : `${t.common.errorPrefix}: ${await errorText(res)}`, res.ok ? 'success' : 'error');
    return res.ok;
  };


  // ===== Computed =====
  // The player lists of the dialogs, the checkout and the reservations by name (the server sends the newest first)
  const playersByName = useMemo(() => [...users].sort((a, b) => a.displayName.localeCompare(b.displayName, locale, { sensitivity: 'base' })), [users]);
  const activeSessions = sessions.filter(s => s.status === 'active');
  const onlineDevices = devices.filter(d => d.status === 'online');
  const freeDevices = devices.filter(d => d.occupancyStatus === 'free');
  const occupiedDevices = devices.filter(d => d.occupancyStatus === 'occupied');

  // The start dialog of a free PC; a held event of the PC is passed like a reservation (the dialog warns about it)
  const startOn = (d: Device) => setStartDialog({ id: d.id, hostname: d.hostname, zoneId: d.zoneId,
    reservation: d.event?.held ? { id: d.event.id, name: d.event.name, startUtc: d.event.startUtc, startLocal: d.event.startLocal, endLocal: d.event.endLocal, held: true, isEvent: true } : d.reservation });

  // The PC menu with every action of a PC (the map and the hall views of the new styles share it)
  const pcMenu = (d: Device) => (
      <div className="popover" role="menu" ref={keepPopoverOnScreen} onClick={e => e.stopPropagation()}>
        {can.frontDesk && !d.activeSessionId && d.reservation?.held && (
          <button className="popover-item" onClick={() => { setPcPopover(null); setCheckInId(d.reservation!.id); }}><Icon name="reservations" /> {t.resv.checkIn}</button>
        )}
        {can.frontDesk && d.occupancyStatus === 'free' && d.enrollment !== 'pending' && (
          <button className="popover-item" onClick={() => { setPcPopover(null); startOn(d); }}>
            {t.map.start}
          </button>
        )}
        {can.frontDesk && d.activeSessionId && d.sessionEndUtc && !d.sessionPausedUtc && (
          <button className="popover-item" onClick={() => { setPcPopover(null); extendSession(d.activeSessionId!, 30, d.hostname); }}>
            {t.session.extend30}
          </button>
        )}
        {can.frontDesk && d.activeSessionId && (
          <button className="popover-item" onClick={() => { setPcPopover(null); pauseOrResume(d.activeSessionId!, !!d.sessionPausedUtc, d.hostname); }}>
            {d.sessionPausedUtc ? t.session.resume : t.session.pause}
          </button>
        )}
        {can.frontDesk && d.activeSessionId && (
          <button className="popover-item" onClick={() => { setPcPopover(null); transferSession(d.activeSessionId!); }}>
            {t.session.transfer}
          </button>
        )}
        {can.frontDesk && d.activeSessionId && (
          <button className="popover-item" onClick={() => { setPcPopover(null); endSession(d.activeSessionId!); }}>
            {t.map.end}
          </button>
        )}
        <button className="popover-item" onClick={() => { setPcPopover(null); sendCommand(d.id, 'lock'); }}>{t.map.lock}</button>
        <button className="popover-item" onClick={() => { setPcPopover(null); sendCommand(d.id, 'unlock'); }}>{t.map.unlock}</button>
        {can.deviceAdmin && d.status === 'online' && (
          <button className="popover-item" onClick={() => { setPcPopover(null); openPower(d, 'reboot'); }}>{t.power.reboot.menu}</button>
        )}
        {can.deviceAdmin && d.status === 'online' && (
          <button className="popover-item" onClick={() => { setPcPopover(null); openPower(d, 'shutdown'); }}>{t.power.shutdown.menu}</button>
        )}
        {can.deviceAdmin && d.status !== 'online' && d.macAddress && (
          <button className="popover-item" onClick={() => { setPcPopover(null); openPower(d, 'wake'); }}>{t.power.wake.menu}</button>
        )}
        {can.deviceAdmin && d.status === 'online' && d.enrollment === 'approved' && (
          <button className="popover-item" onClick={() => { setPcPopover(null); openProcesses(d); }}>{t.processes.menu}</button>
        )}
        <button className="popover-item" onClick={() => { setPcPopover(null); sendMessage(d.id, d.hostname); }}>{t.map.message}</button>
        <button className="popover-item" onClick={() => { setPcPopover(null); sendCommand(d.id, 'logoff'); }}>{t.map.logoff}</button>
      </div>
  );

  // ===== Hall views of the new styles (styles phase 1): the same data and the same actions as the PC map =====
  const now = Date.now();
  const hall = styled ? buildHall(devices, zones, sessions, tariffs, now) : null;
  const deviceOf = (s: Seat) => devices.find(d => d.id === s.id);
  const hallProps = hall ? {
    hall, can, now, revenue, orders: openOrders, menuFor: pcPopover,
    toggleMenu: (id: string) => setPcPopover(p => (p === id ? null : id)),
    menu: (s: Seat) => { const d = pcPopover === s.id ? deviceOf(s) : undefined; return d ? pcMenu(d) : null; },
    start: (s: Seat) => { const d = deviceOf(s); setPcPopover(null); if (d) startOn(d); },
    extend: (s: Seat, minutes: number) => { if (s.d.activeSessionId) extendSession(s.d.activeSessionId, minutes, s.host); },
    end: (s: Seat) => { if (s.d.activeSessionId) endSession(s.d.activeSessionId); },
    pause: (s: Seat) => { if (s.d.activeSessionId) pauseOrResume(s.d.activeSessionId, !!s.d.sessionPausedUtc, s.host); },
    // The Lanshift hall map layout: one PUT per changed seat (the server has no batch call), then one refresh
    savePositions: can.deviceAdmin ? async (moves: { id: string; x: number; y: number }[]) => {
      const failed: string[] = [];
      for (const m of moves) {
        const res = await postJson(`/api/devices/${m.id}/position`, { x: m.x, y: m.y }, 'PUT');
        if (!res.ok) failed.push(m.id);
      }
      await fetchAll();
      if (failed.length) toast(fmtText(t.styles.lanshift.failed, { n: failed.length }), 'error');
      else toast(fmtText(t.styles.lanshift.saved, { n: moves.length }), 'success');
      return failed;
    } : undefined,
  } : null;

  // ===== Render Helpers =====
  const sessionLabel = (s: Session) => s.packageName
    ? <><span className="badge badge-amber">{t.session.packageBadge}</span> {s.packageName}</>
    : <span className="badge badge-blue">{s.tariffName || '—'}</span>;
  // A session from the balance (player login) ends when the balance is used up: its planned end
  const sessionLeft = (s: Session) => s.pausedUtc
    ? <span style={{ color: 'var(--warn)' }}><Icon name="pause" /> {t.session.paused} · {timeRemaining(s.endUtc ?? s.balanceEndUtc ?? null, s.pausedUtc)}</span>
    : <span style={{ color: 'var(--info)' }}>{timeRemaining(s.endUtc ?? s.balanceEndUtc ?? null)}
        {s.limitToBalance && <span className="badge badge-green" style={{ marginLeft: 6 }} title={t.session.fromBalanceHint}>{t.session.fromBalance}</span>}</span>;
  const sessionCost = (s: Session) => s.status === 'active' && !s.isPrepaid
    ? <span title={t.session.current}>{cash(s.currentCost ?? 0)} …</span>
    : <>{cash(s.totalCost)}</>;
  const sessionActions = (s: Session) => (
    <div style={{ display: 'flex', gap: 4 }}>
      <button className="btn btn-sm" title={s.pausedUtc ? t.session.resume : t.session.pause} aria-label={s.pausedUtc ? t.session.resume : t.session.pause}
        onClick={() => pauseOrResume(s.id, !!s.pausedUtc, s.deviceHostname ?? '')}><Icon name={s.pausedUtc ? 'play' : 'pause'} /></button>
      <button className="btn btn-sm" title={t.session.transfer} aria-label={t.session.transfer} onClick={() => transferSession(s.id)}><Icon name="transfer" /></button>
      <button className="btn btn-danger btn-sm" onClick={() => endSession(s.id)}>{t.session.end}</button>
    </div>
  );

  // The five tabs below are render functions of this component (no hooks), called as functions: as
  // <MapTab /> every refresh would be a new component type, and React would rebuild the whole tab every
  // 5 s (lost focus, a closed select, a flicker).
  const renderTabContent = () => {
    switch (activeTab) {
      case 'dashboard': return DashboardTab();
      case 'map': return MapTab();
      case 'devices': return DevicesTab();
      case 'sessions': return <SessionsTab<Session> tick={sessions} label={sessionLabel} left={sessionLeft} cost={sessionCost} actions={sessionActions} />;
      case 'reservations': return <ReservationsTab toast={toast} management={can.management} onChanged={fetchAll} />;
      case 'events': return <EventsTab zones={zones} devices={devices} toast={toast} management={can.management} onChanged={fetchAll} />;
      case 'orders': return <OrdersTab toast={toast} management={can.management} onChanged={fetchAll} />;
      case 'users': return <>{can.management && <LoginLockouts toast={toast} />}{UsersTab()}</>;
      case 'tariffs': return <TariffsTab can={can} zones={zones} devices={devices} tariffs={tariffs} toast={toast}
        onChanged={fetchAll} onAddZone={() => setZoneModal(true)} onDeleteZone={deleteZone} />;
      case 'pos': return <PosTab can={can} toast={toast} onChanged={fetchAll} />;
      case 'shift': return <ShiftTab can={can} toast={toast} onChanged={fetchAll} />;
      case 'stock': return <StockTab can={can} toast={toast} />;
      case 'games': return <GamesTab zones={zones} toast={toast} />;
      case 'accounts': return <AccountsTab toast={toast} management={can.management} />;
      case 'analytics': return <AnalyticsTab />;
      case 'audit': return <AuditTab owner={can.owner} />;
      case 'staff': return <StaffTab me={me} toast={toast} />;
      case 'settings': return <SettingsTab toast={toast} owner={can.owner} onCurrency={code => { if (setCurrency(code)) setCurrencyRev(v => v + 1); }} />;
    }
  };

  // ===== Dashboard Tab =====
  function DashboardTab() {
    if (hallProps) return <StyleDashboard style={theme} p={hallProps} sessions={ActiveSessionsCard()} zones={ZonesCard()} />;
    return (
      <>
        <div className="stats-grid">
          <div className="stat-card">
            <div className="stat-card-header">
              <div className="stat-card-icon" style={{ background: 'var(--accent-soft)' }}><Icon name="devices" /></div>
              <span className="stat-card-label">{t.dashboard.totalPcs}</span>
            </div>
            <div className="stat-card-value">{devices.length}</div>
            <div className="stat-card-sub">{fmtText(t.dashboard.online, { n: onlineDevices.length })}</div>
          </div>
          <div className="stat-card">
            <div className="stat-card-header">
              <div className="stat-card-icon" style={{ background: 'var(--ok-soft)' }}><Icon name="free" /></div>
              <span className="stat-card-label">{t.dashboard.free}</span>
            </div>
            <div className="stat-card-value">{freeDevices.length}</div>
            <div className="stat-card-sub">{t.dashboard.ready}</div>
          </div>
          <div className="stat-card">
            <div className="stat-card-header">
              <div className="stat-card-icon" style={{ background: 'var(--info-soft)' }}><Icon name="games" /></div>
              <span className="stat-card-label">{t.dashboard.active}</span>
            </div>
            <div className="stat-card-value">{activeSessions.length}</div>
            <div className="stat-card-sub">{t.dashboard.playing}</div>
          </div>
          <div className="stat-card">
            <div className="stat-card-header">
              <div className="stat-card-icon" style={{ background: 'var(--warn-soft)' }}><Icon name="price" /></div>
              <span className="stat-card-label">{t.dashboard.revenueToday}</span>
            </div>
            <div className="stat-card-value">{revenue ? cash(revenue.today) : t.none}</div>
            <div className="stat-card-sub">{fmtText(t.dashboard.week, { amount: revenue ? cash(revenue.week) : t.none })}</div>
          </div>
        </div>

        {ActiveSessionsCard()}
        {ZonesCard()}
      </>
    );
  }

  function ActiveSessionsCard() {
    return (
      <div className="section-card">
        <div className="section-card-header">
          <span className="section-card-title">{t.dashboard.activeTitle}</span>
        </div>
        {activeSessions.length === 0 ? (
          <div className="empty-state">
            <div className="empty-state-icon"><Icon name="sleep" /></div>
            <div className="empty-state-title">{t.dashboard.noActive}</div>
            <div className="empty-state-sub">{t.dashboard.noActiveHint}</div>
          </div>
        ) : (
          <div className="table-wrapper">
            <table className="data-table">
              <thead><tr>
                <th>{t.sessions.col.pc}</th><th>{t.sessions.col.player}</th><th>{t.sessions.col.tariff}</th><th>{t.sessions.col.left}</th><th>{t.sessions.col.cost}</th><th></th>
              </tr></thead>
              <tbody>
                {activeSessions.map(s => (
                  <tr key={s.id}>
                    <td style={{ fontWeight: 600, color: 'var(--text-primary)' }}>{s.deviceHostname || '—'}</td>
                    <td>{s.username || t.guest}</td>
                    <td>{sessionLabel(s)}</td>
                    <td>{sessionLeft(s)}</td>
                    <td>{sessionCost(s)}</td>
                    <td>{sessionActions(s)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    );
  }

  function ZonesCard() {
    if (zones.length === 0) return null;
    return (
      <div className="section-card">
          <div className="section-card-header">
            <span className="section-card-title">{t.dashboard.zones}</span>
          </div>
          <div style={{ display: 'flex', gap: 12, flexWrap: 'wrap' }}>
            {zones.map(z => {
              const zoneDevices = devices.filter(d => d.zoneId === z.id);
              const zoneFree = zoneDevices.filter(d => d.occupancyStatus === 'free').length;
              return (
                <div key={z.id} className="stat-card" style={{ minWidth: 150, flex: '1 1 150px', borderLeftColor: z.color, borderLeftWidth: 3 }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: 8, marginBottom: 8 }}>
                    <span className="zone-dot" style={{ background: z.color }} />
                    <span style={{ fontWeight: 600, fontSize: 14 }}>{z.name}</span>
                  </div>
                  <div style={{ fontSize: 13, color: 'var(--text-secondary)' }}>
                    {fmtText(t.dashboard.zoneSummary, { pcs: zoneDevices.length, free: zoneFree })}
                  </div>
                </div>
              );
            })}
          </div>
        </div>
    );
  }

  // ===== PC Map Tab =====
  function MapTab() {
    if (hallProps) return <HallView style={theme} p={hallProps} banner={<HappyHourStrip zones={zones} tariffs={tariffs} />} />;
    // By zone (in the zone order), then by name: STD-01 ... STD-12, VIP-01 ...
    const zoneOrder = (id: string | null) => { const z = zones.find(x => x.id === id); return z ? z.sortOrder : Number.MAX_SAFE_INTEGER; };
    const filtered = (zoneFilter ? devices.filter(d => d.zoneId === zoneFilter) : devices).slice()
      .sort((a, b) => zoneOrder(a.zoneId) - zoneOrder(b.zoneId) || a.hostname.localeCompare(b.hostname, undefined, { numeric: true }));

    return (
      <>
        <div className="page-header">
          <span className="page-title">{t.map.title}</span>
          <span style={{ fontSize: 13, color: 'var(--text-muted)' }}>
            {fmtText(t.map.summary, { free: freeDevices.length, busy: occupiedDevices.length })}
          </span>
        </div>

        {zones.length > 0 && (
          <div className="filter-bar">
            <button className={`filter-chip ${!zoneFilter ? 'active' : ''}`} onClick={() => setZoneFilter(null)}>{t.common.all}</button>
            {zones.map(z => (
              <button key={z.id} className={`filter-chip ${zoneFilter === z.id ? 'active' : ''}`}
                onClick={() => setZoneFilter(zoneFilter === z.id ? null : z.id)}
                style={zoneFilter === z.id ? { borderColor: z.color, color: z.color } : {}}>
                <span className="zone-dot" style={{ background: z.color, marginRight: 4 }} />
                {z.name}
              </button>
            ))}
          </div>
        )}

        <HappyHourStrip zones={zones} tariffs={tariffs} />

        {filtered.length === 0 ? (
          <div className="empty-state">
            <div className="empty-state-icon"><Icon name="devices" /></div>
            <div className="empty-state-title">{t.map.empty}</div>
            <div className="empty-state-sub">{t.map.emptyHint}</div>
          </div>
        ) : (
          <div className="pc-map">
            {filtered.map(d => (
              <div key={d.id} className={`pc-card status-${d.occupancyStatus} ${d.sessionPausedUtc ? 'paused' : ''}`}
                style={{ borderLeftColor: d.zoneColor || undefined }} aria-expanded={pcPopover === d.id} aria-haspopup="menu"
                {...pressable(() => setPcPopover(pcPopover === d.id ? null : d.id))}>
                <div className="pc-card-name">{d.hostname}</div>
                <div className="pc-card-status">
                  <span className={`dot ${d.sessionPausedUtc ? 'amber' : d.occupancyStatus === 'free' ? 'green' : d.occupancyStatus === 'occupied' ? 'blue' : 'red'}`} />
                  {d.sessionPausedUtc ? t.session.paused : d.occupancyStatus === 'free' ? t.map.free : d.occupancyStatus === 'occupied' ? t.map.busy : t.map.offline}
                </div>
                {d.sessionEndUtc && <div className="pc-card-timer">{d.sessionPausedUtc ? <><Icon name="pause" /> </> : ''}{timeRemaining(d.sessionEndUtc, d.sessionPausedUtc)}</div>}
                {d.sessionLabel && <div className="pc-card-zone" title={d.sessionLabel}>{d.sessionIsPackage ? <><Icon name="ticket" /> </> : ''}{d.sessionLabel}</div>}
                {d.reservation && (
                  <div className={`pc-card-resv ${d.reservation.held ? 'held' : ''}`} title={fmtText(t.resv.reservedFor, { name: d.reservation.name, time: d.reservation.startLocal })}>
                    {fmtText(t.resv.reservedAt, { time: d.reservation.startLocal })}{d.reservation.held ? ` · ${d.reservation.name}` : ''}
                  </div>
                )}
                {d.event && (
                  <div className={`pc-card-event ${d.event.held ? 'held' : ''}`} title={fmtText(t.events.eventOn, { name: d.event.name, start: d.event.startLocal, end: d.event.endLocal })}>
                    {fmtText(t.events.eventAt, { start: d.event.startLocal, end: d.event.endLocal })}
                  </div>
                )}
                {d.currentGame && (
                  <div className="pc-card-game" title={`${t.map.currentGame}: ${d.currentGame}`}>
                    <span className="game-dot" style={{ background: d.currentGameColor || 'var(--accent)' }} aria-hidden="true" />
                    <span><Icon name="games" /> {d.currentGame}</span>
                  </div>
                )}
                {d.zoneName && <div className="pc-card-zone">{d.zoneName}</div>}
                <div className="pc-card-flags">
                  {d.isLocked === true && <span title={t.map.locked} role="img" aria-label={t.map.locked}><Icon name="lock" /></span>}
                  {d.isLocked === false && <span title={d.lockScreen === 'staff_unlock' ? t.map.staffUnlocked : t.map.unlocked} role="img" aria-label={d.lockScreen === 'staff_unlock' ? t.map.staffUnlocked : t.map.unlocked}><Icon name="unlock" />{d.lockScreen === 'staff_unlock' ? ' PIN' : ''}</span>}
                  {d.status === 'online' && d.lockScreen === 'silent' && <span title={t.map.lockScreenSilent} role="img" aria-label={t.map.lockScreenSilent}><Icon name="warning" /></span>}
                  {d.status === 'online' && d.lockScreen === 'kiosk_signin_failed' && <span title={t.map.kioskSignInFailed} role="img" aria-label={t.map.kioskSignInFailed}><Icon name="warning" /> <Icon name="key" /></span>}
                  {(d.pendingCommands ?? 0) > 0 && <span title={t.map.pendingCommands}><Icon name="pending" /> {d.pendingCommands}</span>}
                </div>

                {pcPopover === d.id && pcMenu(d)}
              </div>
            ))}
          </div>
        )}
      </>
    );
  }

  // ===== Devices Tab =====
  function DevicesTab() {
    return (
      <>
        <div className="page-header">
          <span className="page-title">{t.devices.title}</span>
          <span className="badge badge-green">{fmtText(t.devices.online, { n: onlineDevices.length })}</span>
        </div>

        {devices.length === 0 ? (
          <div className="empty-state">
            <div className="empty-state-icon"><Icon name="devices" /></div>
            <div className="empty-state-title">{t.devices.empty}</div>
            <div className="empty-state-sub">{t.devices.emptyHint}</div>
          </div>
        ) : (
          <div className="table-wrapper">
            <table className="data-table">
              <thead><tr>
                <th>{t.devices.col.name}</th><th>{t.devices.col.status}</th><th>{t.devices.col.enrollment}</th><th>{t.devices.col.zone}</th><th>{t.devices.col.ip}</th><th>{t.devices.col.mac}</th><th>{t.devices.col.os}</th><th>{t.devices.col.lastSeen}</th><th>{t.devices.col.actions}</th>
              </tr></thead>
              <tbody>
                {devices.map(d => (
                  <tr key={d.id}>
                    <td style={{ fontWeight: 600, color: 'var(--text-primary)' }}>{d.hostname}</td>
                    <td>
                      <span className={`badge ${d.status === 'online' ? 'badge-green' : 'badge-red'}`}>
                        {d.status === 'online' ? t.devices.statusOnline : t.devices.statusOffline}
                      </span>
                    </td>
                    <td>
                      <span className={`badge ${d.enrollment === 'pending' ? 'badge-amber' : d.enrollment === 'revoked' ? 'badge-red' : 'badge-green'}`}>
                        {d.enrollment === 'pending' ? t.devices.pending : d.enrollment === 'revoked' ? t.devices.revoked : t.devices.approved}
                      </span>
                    </td>
                    <td>
                      <select className="form-select" style={{ width: 140, padding: '4px 8px', fontSize: 12 }} disabled={!can.deviceAdmin}
                        value={d.zoneId || ''} onChange={e => assignZone(d.id, e.target.value || null)}>
                        <option value="">{t.devices.noZone}</option>
                        {zones.map(z => <option key={z.id} value={z.id}>{z.name}</option>)}
                      </select>
                    </td>
                    <td style={{ fontFamily: 'var(--font-mono)', fontSize: 12 }}>{d.lastIp || '—'}</td>
                    <td style={{ fontFamily: 'var(--font-mono)', fontSize: 12 }}>{d.macAddress || '—'}</td>
                    <td style={{ fontSize: 12 }}>{d.osVersion || '—'}</td>
                    <td>{timeAgo(d.lastSeenUtc)}</td>
                    <td>
                      <div style={{ display: 'flex', gap: 4 }}>
                        {d.enrollment === 'pending' ? (can.deviceAdmin && <>
                          <button className="btn btn-success btn-sm" onClick={() => deviceAction(d.id, 'approve', d.hostname)}>{t.devices.approve}</button>
                          <button className="btn btn-danger btn-sm" onClick={() => deviceAction(d.id, 'reject', d.hostname)}>{t.devices.reject}</button>
                        </>) : d.enrollment === 'revoked' ? null : <>
                          {can.deviceAdmin && <button className="btn btn-sm" onClick={() => openPower(d, 'reboot')} title={t.power.reboot.menu} aria-label={t.power.reboot.menu}><Icon name="reboot" /></button>}
                          {can.deviceAdmin && <button className="btn btn-sm" onClick={() => openPower(d, 'shutdown')} title={t.power.shutdown.menu} aria-label={t.power.shutdown.menu}><Icon name="power" /></button>}
                          {can.deviceAdmin && d.macAddress && <button className="btn btn-sm" onClick={() => openPower(d, 'wake')} title={t.power.wake.menu} aria-label={t.power.wake.menu}><Icon name="wake" /></button>}
                          {can.deviceAdmin && <button className="btn btn-sm" onClick={() => openProcesses(d)} title={t.processes.open} aria-label={t.processes.open}><Icon name="processes" /></button>}
                          <button className="btn btn-sm" onClick={() => sendCommand(d.id, 'lock')} title={t.devices.lock} aria-label={t.devices.lock}><Icon name="lock" /></button>
                          <button className="btn btn-sm" onClick={() => sendCommand(d.id, 'logoff')} title={t.devices.logoff} aria-label={t.devices.logoff}><Icon name="logoff" /></button>
                          {can.deviceAdmin && <button className="btn btn-danger btn-sm" onClick={() => deviceAction(d.id, 'revoke', d.hostname)} title={t.devices.revoke} aria-label={t.devices.revoke}><Icon name="revoke" /></button>}
                        </>}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </>
    );
  }

  // ===== Users Tab =====
  function UsersTab() {
    return (
      <>
        <div className="page-header">
          <span className="page-title">{t.players.title}</span>
          <span style={{ display: 'flex', gap: 12, alignItems: 'center' }}>
            <span style={{ fontSize: 13, color: 'var(--text-muted)' }}>{fmtText(t.players.count, { n: users.length })}</span>
            <button className="btn btn-primary btn-sm" onClick={() => setPlayerModal(true)}>{t.players.add}</button>
          </span>
        </div>

        {users.length === 0 ? (
          <div className="empty-state">
            <div className="empty-state-icon"><Icon name="users" /></div>
            <div className="empty-state-title">{t.players.empty}</div>
            <div className="empty-state-sub">{t.players.emptyHint}</div>
          </div>
        ) : (
          <div className="table-wrapper">
            <table className="data-table">
              <thead><tr>
                <th>{t.players.col.login}</th><th>{t.players.col.name}</th><th>{t.players.col.balance}</th><th>{t.players.col.bonus}</th><th>{t.players.col.tier}</th><th>{t.players.col.created}</th><th>{t.players.col.actions}</th>
              </tr></thead>
              <tbody>
                {users.map(u => (
                  <tr key={u.id}>
                    <td style={{ fontWeight: 600, color: 'var(--text-primary)' }}>@{u.username}</td>
                    <td>{u.displayName}</td>
                    <td style={{ fontWeight: 600, color: u.balance > 0 ? 'var(--ok)' : 'var(--text-muted)' }}>{cash(u.balance)}</td>
                    <td style={{ color: u.bonusPoints > 0 ? 'var(--warn)' : 'var(--text-muted)' }}>
                      {cash(u.bonusPoints)} <Icon name="gift" />
                      {(u.debt ?? 0) > 0 && <div><span className="badge badge-red">{t.player.debt}: {cash(u.debt)}</span></div>}
                    </td>
                    <td>{u.tier ? <span className="badge badge-purple data">{u.tier}</span> : <span className="user-chip">—</span>}</td>
                    <td>{fmtDate(u.createdUtc)}</td>
                    <td>
                      <div style={{ display: 'flex', gap: 4 }}>
                        <button className="btn btn-sm" onClick={() => setPlayerCard({ user: u })}>{t.player.card}</button>
                        <button className="btn btn-success btn-sm" onClick={() => setPlayerCard({ user: u, form: 'topup' })}>
                          {t.player.topUp}
                        </button>
                        <button className="btn btn-sm" onClick={() => setPlayerPin(u.id, u.username)} title={t.players.pin} aria-label={t.players.pin}><Icon name="key" /></button>
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </>
    );
  }

  // ===== Main Layout =====
  if (loading) {
    return (
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100vh', color: 'var(--text-muted)' }}>
        <div style={{ textAlign: 'center' }}>
          <div style={{ fontSize: 48, marginBottom: 12, animation: 'pulse 1.5s infinite' }}><Icon name="games" /></div>
          <div style={{ fontSize: 14 }}>{t.loading}</div>
        </div>
      </div>
    );
  }

  // Navigation: the sidebar (club themes and the side styles), the top navigation (plan, keycaps, lan2004) and on a
  // phone the bottom tab bar of every new style. All of them show the same tabs of the role.
  const navTabs: NavTab[] = tabs.map(x => ({
    id: x.id, label: styled && x.id === 'map' ? t.styles.hallTab : x.label, icon: x.icon, section: x.section,
    badge: x.id === 'sessions' && activeSessions.length > 0 ? activeSessions.length : x.id === 'orders' && newOrders > 0 ? newOrders : undefined,
    alert: x.id === 'orders',
  }));
  const pickTab = (id: string) => { setActiveTab(id as Tab); setPcPopover(null); };
  // Lanshift shows its own mark and wordmark; the other styles show the club logo and "PC Club"
  const brand = theme === 'lanshift' ? (
    <div className="sidebar-logo ls-brand"><LanshiftMark /><span className="sidebar-logo-text">Lanshift</span></div>
  ) : (
    <div className="sidebar-logo">
      <div className="sidebar-logo-icon"><ClubLogo alt={t.theme.logoAlt} /></div>
      <div>
        <div className="sidebar-logo-text">PC Club</div>
        <div className="sidebar-logo-sub">Management</div>
      </div>
    </div>
  );
  const topActions = (
    <>
      <span className="top-online">{fmtText(t.top.pcsOnline, { online: onlineDevices.length, total: devices.length })}</span>
      {styled && <span className="top-clock" aria-label={t.time}>{fmtTime(new Date(now).toISOString())}</span>}
      <ModeToggle />
      <LangSwitch />
      <UserMenu name={me.displayName} role={roleLabel(me.role)} onLogout={onLogout} />
      <button className="btn btn-sm top-logout" onClick={onLogout}>{t.nav.logout}</button>
    </>
  );

  return (
    <div className={`app-layout ${styled ? `styled nav-${nav} tab-${activeTab}` : ''}`}>
      {/* Sidebar */}
      {(!styled || nav === 'side') && (
      <aside className="sidebar">
        <div className="sidebar-header">{brand}</div>
        <nav className="sidebar-nav">
          {navTabs.map(tab => (
            <div key={tab.id}>
              {tab.section && <div className="sidebar-section">{tab.section}</div>}
              <button className={`nav-item ${activeTab === tab.id ? 'active' : ''}`} onClick={() => pickTab(tab.id)}>
                <span className="icon"><Icon name={tab.icon} /></span>
                <span>{tab.label}</span>
                {tab.id === 'sessions' && activeSessions.length > 0 && (
                  <span className="nav-badge">{activeSessions.length}</span>
                )}
                {tab.id === 'orders' && newOrders > 0 && (
                  <span className="nav-badge nav-badge-alert" aria-label={fmtText(t.orders.newCount, { n: newOrders })}>{newOrders}</span>
                )}
              </button>
            </div>
          ))}
        </nav>
        {styled && <div className="sidebar-foot"><strong>{me.displayName}</strong><span>{roleLabel(me.role)}</span></div>}
      </aside>
      )}

      {/* Main */}
      <main className="main-content">
        {styled && nav === 'top' && <TopNav brand={brand} tabs={navTabs} active={activeTab} onPick={pickTab} right={topActions} />}
        {demo?.enabled && (
          <div className="demo-banner">
            <strong>LIVE DEMO</strong> · {demo.resetIntervalHours
              ? fmtText(t.banner.resetsEvery, { hours: demo.resetIntervalHours })
              : t.banner.resetsOnRestart}
            {demo.nextResetUtc && ` · ${fmtText(t.banner.next, { time: fmtTime(demo.nextResetUtc) })}`}
            {` · ${t.banner.simulated}`}
          </div>
        )}
        {offline && <div className="auth-error offline-banner" role="alert">{t.common.offline}</div>}
        {!(styled && nav === 'top') && (
        <div className="top-bar">
          <span className="top-bar-title">
            {(() => { const tab = navTabs.find(x => x.id === activeTab); return tab ? <><Icon name={tab.icon} /> {tab.label}</> : null; })()}
          </span>
          <div className="top-bar-actions">{topActions}</div>
        </div>
        )}
        <div className="content-area">
          <Fragment key={activeTab}>{renderTabContent()}</Fragment>
        </div>
      </main>
      {styled && <TabBar tabs={navTabs} active={activeTab} onPick={pickTab} />}

      {/* Modals */}
      {zoneModal && <ZoneModal onClose={() => setZoneModal(false)} onCreate={createZone} />}
      {playerModal && <PlayerModal onClose={() => setPlayerModal(false)} onCreate={createPlayer} />}
      {pinFor && <PinDialog username={pinFor.username} onClose={() => setPinFor(null)} onSave={savePlayerPin} />}
      {startDialog && (
        <StartSessionDialog device={startDialog} tariffs={tariffs} toast={toast} canGiveFree={can.management}
          reservation={startDialog.reservation} canOverride={can.management}
          onClose={() => setStartDialog(null)} onDone={() => { setStartDialog(null); fetchAll(); }} />
      )}
      {transferTarget && (
        <TransferDialog session={transferTarget} devices={devices} players={playersByName} toast={toast} canOverride={can.management}
          onClose={() => setTransferTarget(null)} onDone={() => { setTransferTarget(null); fetchAll(); }} />
      )}
      {resumeConflict && (
        <ResumeConflictDialog {...resumeConflict} toast={toast} canOverride={can.management}
          onClose={() => setResumeConflict(null)} onDone={() => { setResumeConflict(null); fetchAll(); }} />
      )}
      {endTarget && (
        <EndSessionDialog session={endTarget} players={playersByName} toast={toast}
          onClose={() => setEndTarget(null)} onDone={() => { setEndTarget(null); fetchAll(); }} />
      )}
      {extendConflict && (
        <ExtendConflictDialog {...extendConflict} toast={toast} canOverride={can.management}
          onClose={() => setExtendConflict(null)} onDone={() => { setExtendConflict(null); fetchAll(); }} />
      )}
      {checkInId !== null && (
        <CheckInDialog reservationId={checkInId} toast={toast} canOverride={can.management}
          onClose={() => setCheckInId(null)} onDone={() => { setCheckInId(null); fetchAll(); }} />
      )}
      {processesOf && (
        <ProcessesDialog key={processesOf.id} target={processesOf} toast={toast} onClose={() => setProcessesOf(null)} />
      )}
      {power && (
        <PowerDialog target={power.target} action={power.action} toast={toast}
          onClose={() => setPower(null)} onDone={() => { setPower(null); fetchAll(); setTimeout(fetchAll, 2500); }} />
      )}
      {playerCard && (
        <PlayerCard key={playerCard.user.id} player={playerCard.user} can={can} toast={toast} initialForm={playerCard.form ?? null}
          onClose={() => setPlayerCard(null)} onChanged={fetchAll} />
      )}

      {/* Toasts */}
      <div className="toast-container" role="status" aria-live="polite">
        {toasts.map(t => (
          <div key={t.id} className={`toast toast-${t.type}`} role={t.type === 'error' ? 'alert' : undefined}
            onClick={() => setToasts(list => list.filter(x => x.id !== t.id))}>{t.message}</div>
        ))}
      </div>
    </div>
  );
}

// ===== Modals (top level: a refresh or a toast of the page does not reset what was typed) =====
function ZoneModal({ onClose, onCreate }: { onClose: () => void; onCreate: (name: string, color: string) => Promise<boolean> }) {
  const [name, setName] = useState('');
  const [color, setColor] = useState(ZONE_COLORS[0]);
  const [busy, setBusy] = useState(false);
  const create = async () => {
    setBusy(true);
    const ok = await onCreate(name.trim(), color);
    setBusy(false);
    if (ok) onClose(); // on an error the dialog stays open with the input
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" role="dialog" aria-modal="true" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{t.zones.newTitle}</div>
        <div className="form-group">
          <label className="form-label" htmlFor="zone-name">{t.zones.name}</label>
          <input id="zone-name" className="form-input" placeholder={t.zones.namePlaceholder} value={name} onChange={e => setName(e.target.value)} autoFocus />
        </div>
        <div className="form-group">
          <label className="form-label">{t.zones.color}</label>
          <div style={{ display: 'flex', gap: 8 }}>
            {ZONE_COLORS.map(c => (
              <button key={c} type="button" onClick={() => setColor(c)} aria-label={c} aria-pressed={color === c}
                style={{
                  width: 32, height: 32, padding: 0, borderRadius: 8, background: c, cursor: 'pointer',
                  border: color === c ? '2px solid var(--text-primary)' : '2px solid transparent', transition: 'border 0.15s'
                }} />
            ))}
          </div>
        </div>
        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          <button className="btn btn-primary" disabled={busy || !name.trim()} onClick={create}>{t.common.create}</button>
        </div>
      </div>
    </div>
  );
}

function PlayerModal({ onClose, onCreate }: { onClose: () => void; onCreate: (username: string, displayName: string, password: string) => Promise<boolean> }) {
  const [username, setUsername] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [password, setPassword] = useState('');
  const [busy, setBusy] = useState(false);
  const create = async () => {
    setBusy(true);
    const ok = await onCreate(username.trim(), displayName.trim(), password);
    setBusy(false);
    if (ok) onClose(); // on an error (the login is taken) the dialog stays open with the input
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <form className="modal" role="dialog" aria-modal="true" onClick={e => e.stopPropagation()}
        onSubmit={e => { e.preventDefault(); if (!busy && username.trim() && password.length >= 4) create(); }}>
        <div className="modal-title">{t.players.newTitle}</div>
        <div className="form-group">
          <label className="form-label" htmlFor="player-login">{t.players.login}</label>
          <input id="player-login" className="form-input" autoComplete="off" value={username} onChange={e => setUsername(e.target.value)} autoFocus />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="player-name">{t.players.name}</label>
          <input id="player-name" className="form-input" autoComplete="off" value={displayName} onChange={e => setDisplayName(e.target.value)} />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="player-password">{t.players.password}</label>
          <input id="player-password" className="form-input" type="password" autoComplete="new-password" value={password} onChange={e => setPassword(e.target.value)} />
        </div>
        <div className="modal-actions">
          <button type="button" className="btn" onClick={onClose}>{t.cancel}</button>
          <button type="submit" className="btn btn-primary" disabled={busy || !username.trim() || password.length < 4}>{t.common.create}</button>
        </div>
      </form>
    </div>
  );
}

function PinDialog({ username, onClose, onSave }: { username: string; onClose: () => void; onSave: (pin: string) => Promise<boolean> }) {
  const [pin, setPin] = useState('');
  const [pin2, setPin2] = useState('');
  const [busy, setBusy] = useState(false);
  const ready = pin.length >= 4 && pin === pin2;
  const save = async () => {
    setBusy(true);
    const ok = await onSave(pin);
    setBusy(false);
    if (ok) onClose();
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <form className="modal" role="dialog" aria-modal="true" aria-labelledby="pin-title" onClick={e => e.stopPropagation()}
        onSubmit={e => { e.preventDefault(); if (!busy && ready) save(); }}>
        <div className="modal-title" id="pin-title"><Icon name="key" /> {t.players.pin} · @{username}</div>
        <div className="auth-sub">{fmtText(t.players.pinPrompt, { username })}</div>
        <div className="form-group">
          <label className="form-label" htmlFor="pin-new">{t.players.pin}</label>
          <input id="pin-new" className="form-input" type="password" autoComplete="new-password" value={pin} onChange={e => setPin(e.target.value)} autoFocus />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="pin-repeat">{t.settings.repeatPin}</label>
          <input id="pin-repeat" className="form-input" type="password" autoComplete="new-password" value={pin2} onChange={e => setPin2(e.target.value)} />
          {pin2.length >= pin.length && pin2 !== pin && <div className="auth-error" role="alert">{t.settings.pinMismatch}</div>}
        </div>
        <div className="modal-actions">
          <button type="button" className="btn" onClick={onClose}>{t.cancel}</button>
          <button type="submit" className="btn btn-primary" disabled={busy || !ready}>{t.save}</button>
        </div>
      </form>
    </div>
  );
}
