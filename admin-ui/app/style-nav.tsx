'use client';
// The chrome parts of the styles phase 1: the user menu of the top bar (the staff member's own style), the top navigation
// of the styles with a top bar (plan, keycaps, lan2004) and the bottom tab bar of every new style on a phone.
import { useEffect, useRef, useState } from 'react';
import { fmt, t } from './i18n';
import { Icon, IconName } from './icons';
import { DEFAULT_MODE, STYLES, StyleId } from './styles';
import { useClubTheme } from './theme';

/**
 * The Lanshift mark (/root/lanshift-design/logo/mark-on-dark.svg): a snap grid of five dots and one seat, lifted and
 * tilted by 10 degrees as when the owner drags a seat on the hall map. The colours come from app/themes.css.
 */
export function LanshiftMark({ size = 28 }: { size?: number }) {
  return (
    <svg className="ls-mark" width={size} height={size} viewBox="0 0 48 48" aria-hidden="true" focusable="false">
      {[[10, 10], [10, 24], [10, 38], [24, 38], [38, 38]].map(([x, y]) => <circle key={`${x}-${y}`} className="ls-mark-dot" cx={x} cy={y} r={3} />)}
      <rect className="ls-mark-seat" x={23} y={8} width={17} height={17} rx={3.5} transform="rotate(-10 31.5 16.5)" />
    </svg>
  );
}

export type NavTab = { id: string; label: string; icon: IconName; section?: string; badge?: number; alert?: boolean };

/** Closes a menu on a click outside it and on Esc (the Esc handler of the page closes dialogs first). */
function useDismiss(open: boolean, close: () => void) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!open) return;
    const onDown = (e: PointerEvent) => { if (!ref.current?.contains(e.target as Node)) close(); };
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') close(); };
    window.addEventListener('pointerdown', onDown);
    window.addEventListener('keydown', onKey);
    return () => { window.removeEventListener('pointerdown', onDown); window.removeEventListener('keydown', onKey); };
  }, [open, close]);
  return ref;
}

/**
 * The user menu of the top bar: who is signed in, the style of this staff member's panel (or the club style) and the
 * sign-out. The own style is kept in this browser only (ccms.style); the club style is the default of Settings.
 */
export function UserMenu({ name, role, onLogout }: { name: string; role: string; onLogout: () => void }) {
  const club = useClubTheme();
  const [open, setOpen] = useState(false);
  const ref = useDismiss(open, () => setOpen(false));
  const pick = (s: StyleId | null) => { club.setStaffStyle(s); setOpen(false); };
  const styleName = (s: string) => t.styles.names[s] ?? s;
  return (
    <div className="user-menu" ref={ref}>
      <button type="button" className="user-chip user-menu-button" aria-haspopup="menu" aria-expanded={open}
        aria-label={fmt(t.styles.menu, { name })} onClick={() => setOpen(o => !o)}>
        <Icon name="user" /> <span className="user-menu-name">{name}</span><span className="user-menu-role"> · {role}</span>
      </button>
      {open && (
        <div className="popover user-menu-list" role="menu">
          <div className="user-menu-head">{name}<span>{fmt(t.styles.signedIn, { role })}</span></div>
          <div className="user-menu-label">{t.styles.myStyle}<span>{t.styles.myStyleHint}</span></div>
          <button type="button" role="menuitemradio" aria-checked={club.staffStyle === null} className="popover-item" onClick={() => pick(null)}>
            <span className="user-menu-check">{club.staffStyle === null ? <Icon name="check" /> : null}</span>
            {fmt(t.styles.useClub, { name: styleName(club.clubTheme) })}
          </button>
          {STYLES.map(s => (
            <button key={s} type="button" role="menuitemradio" aria-checked={club.staffStyle === s} className="popover-item" onClick={() => pick(s)}>
              <span className="user-menu-check">{club.staffStyle === s ? <Icon name="check" /> : null}</span>
              <span className="user-menu-swatch" data-theme={s} data-mode={DEFAULT_MODE[s]} aria-hidden="true"><i /></span>
              {styleName(s)}
            </button>
          ))}
          <button type="button" role="menuitem" className="popover-item user-menu-logout" onClick={() => { setOpen(false); onLogout(); }}>
            <span className="user-menu-check"><Icon name="logoff" /></span>{t.nav.logout}
          </button>
        </div>
      )}
    </div>
  );
}

/** The top navigation (plan, keycaps, lan2004 on a wide screen): the main tabs in a row, the others under "More". */
export function TopNav({ brand, tabs, active, onPick, right }: {
  brand: React.ReactNode; tabs: NavTab[]; active: string; onPick: (id: string) => void; right: React.ReactNode;
}) {
  // The tabs of the first two sections (main, desk) stay in the row; the rest go to the More menu
  // (at most 8, so the row fits a 1280 px screen next to the clock and the user menu)
  const found = tabs.findIndex((x, i) => i > 0 && x.section && tabs.slice(0, i).filter(y => y.section).length >= 2);
  const cut = Math.min(found > 0 ? found : tabs.length, 8);
  const row = tabs.slice(0, cut);
  const rest = tabs.slice(cut);
  const [open, setOpen] = useState(false);
  const ref = useDismiss(open, () => setOpen(false));
  const restActive = rest.some(x => x.id === active);
  return (
    <header className="topnav">
      <div className="topnav-brand">{brand}</div>
      <nav className="topnav-tabs" aria-label={t.styles.hallTab}>
        {row.map(x => (
          <button key={x.id} type="button" className={`topnav-tab ${active === x.id ? 'active' : ''}`} aria-current={active === x.id ? 'page' : undefined} onClick={() => onPick(x.id)}>
            {x.label}{x.badge ? <span className={`nav-badge ${x.alert ? 'nav-badge-alert' : ''}`}>{x.badge}</span> : null}
          </button>
        ))}
        {rest.length > 0 && (
          <div className="topnav-more" ref={ref}>
            <button type="button" className={`topnav-tab ${restActive ? 'active' : ''}`} aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(o => !o)}>
              {restActive ? rest.find(x => x.id === active)?.label : t.more}
            </button>
            {open && (
              <div className="popover topnav-more-list" role="menu">
                {rest.map(x => (
                  <button key={x.id} type="button" role="menuitem" className="popover-item" onClick={() => { setOpen(false); onPick(x.id); }}>
                    <Icon name={x.icon} /> {x.label}
                  </button>
                ))}
              </div>
            )}
          </div>
        )}
      </nav>
      <div className="topnav-right">{right}</div>
    </header>
  );
}

/** The bottom tab bar of a new style on a phone: four main tabs and "More" with every tab. */
export function TabBar({ tabs, active, onPick }: { tabs: NavTab[]; active: string; onPick: (id: string) => void }) {
  const order = ['map', 'sessions', 'pos', 'orders', 'shift', 'dashboard', 'devices'];
  const main = order.map(id => tabs.find(x => x.id === id)).filter((x): x is NavTab => !!x).slice(0, 4);
  const [open, setOpen] = useState(false);
  const ref = useDismiss(open, () => setOpen(false));
  const moreActive = !main.some(x => x.id === active);
  return (
    <div className="tabbar" ref={ref}>
      {open && (
        <div className="tabbar-sheet" role="menu">
          {tabs.map(x => (
            <button key={x.id} type="button" role="menuitem" className={`popover-item ${active === x.id ? 'active' : ''}`} onClick={() => { setOpen(false); onPick(x.id); }}>
              <Icon name={x.icon} /> {x.label}{x.badge ? <span className="nav-badge">{x.badge}</span> : null}
            </button>
          ))}
        </div>
      )}
      <nav className="tabbar-row" aria-label={t.styles.hallTab}>
        {main.map(x => (
          <button key={x.id} type="button" className={`tabbar-tab ${active === x.id ? 'active' : ''}`} aria-current={active === x.id ? 'page' : undefined} onClick={() => { setOpen(false); onPick(x.id); }}>
            <Icon name={x.icon} size={18} />
            <span>{x.label}</span>
            {x.badge ? <span className={`tabbar-badge ${x.alert ? 'alert' : ''}`}>{x.badge}</span> : null}
          </button>
        ))}
        <button type="button" className={`tabbar-tab ${moreActive ? 'active' : ''}`} aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(o => !o)}>
          <Icon name="more" size={18} />
          <span>{t.more}</span>
        </button>
      </nav>
    </div>
  );
}
