'use client';
import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import { API } from './api';
import { t } from './i18n';
import { Icon } from './icons';
import { DEFAULT_MODE, Mode, STYLES, StyleId, fixedMode, isStyle } from './styles';

// The club style (Owner or Manager setting, GET /api/public/theme) on this page: <html data-theme data-mode> select a token
// block of app/themes.css. The provider asks the server on start, every 10 s and when the window gets the focus, so a
// change reaches every open page without a reload. Staff may switch only their own admin panel: between dark and light
// (ccms.mode, club themes only) and to another style (ccms.style, styles phase 1; the club accent applies only to the club
// style). The public booking page always shows the club style in its default mode. A copy of the last answer
// (ccms.theme) lets the <head> script (app/theme-script.ts) set the style before the first paint.

export const THEMES = STYLES;
export type ThemeId = StyleId;
export { DEFAULT_MODE };
export type { Mode };
export type ThemeView = { theme: string; accent: string | null; logoSha256: string | null };

const THEME_KEY = 'ccms.theme';
const MODE_KEY = 'ccms.mode';
const STYLE_KEY = 'ccms.style';
const ACCENT_VARS = ['--accent', '--accent-contrast', '--accent-text'] as const;

export const normalizeTheme = (t: unknown): ThemeId => (isStyle(t) ? t : 'cyber');
export const isHex = (s: unknown): s is string => typeof s === 'string' && /^#[0-9A-Fa-f]{6}$/.test(s);
const clean = (v: Partial<ThemeView> | null | undefined): ThemeView => ({
  theme: normalizeTheme(v?.theme),
  accent: isHex(v?.accent) ? v!.accent!.toUpperCase() : null,
  logoSha256: typeof v?.logoSha256 === 'string' && /^[0-9a-f]{64}$/.test(v.logoSha256) ? v.logoSha256 : null,
});

// ── WCAG 2.x contrast (the same formula as Cms.Shared.ColorContrast) ──
const channel = (c: number) => { const s = c / 255; return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4; };
const channels = (hex: string) => [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16));
const luminance = (hex: string) => { const [r, g, b] = channels(hex).map(channel); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
export const contrast = (a: string, b: string) => { const [x, y] = [luminance(a), luminance(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
const mix = (a: string, b: string, w: number) =>
  '#' + channels(a).map((c, i) => Math.round(c * (1 - w) + channels(b)[i] * w).toString(16).padStart(2, '0')).join('').toUpperCase();

/**
 * The shades of an owner accent in the current mode: the text colour on accent fills (black or white, whichever reads
 * better), and the accent for text, moved towards the text colour until it reaches 4.5:1 on every surface. The server
 * accepted the accent at 3:1 against both surfaces (a colour for borders, fills and icons); text needs more.
 */
function accentVars(accent: string): Record<string, string> {
  const cs = getComputedStyle(document.documentElement);
  const surfaces = ['--bg-abyss', '--bg-dark', '--bg-panel', '--bg-card', '--bg-elevated'].map(v => cs.getPropertyValue(v).trim()).filter(isHex);
  const text = cs.getPropertyValue('--text-primary').trim();
  // Black or white for text on accent fills (--ink and --paper of app/themes.css)
  const ink = cs.getPropertyValue('--ink').trim(), paper = cs.getPropertyValue('--paper').trim();
  const onAccent = isHex(ink) && isHex(paper) && contrast(paper, accent) > contrast(ink, accent) ? paper : ink;
  // Text in the accent colour stands on the surfaces and on soft fills of the accent (selected chips, buttons: up to 20 %)
  const worst = (c: string) => Math.min(...surfaces.flatMap(s => [contrast(c, s), contrast(c, mix(s, c, 0.2))]));
  let forText = accent.toUpperCase();
  for (let i = 1; i <= 50 && isHex(text) && surfaces.length && worst(forText) < 4.5; i++)
    forText = mix(accent, text, i / 50);
  return { '--accent': accent.toUpperCase(), '--accent-contrast': onAccent, '--accent-text': forText };
}

function readCache(): ThemeView & { vars?: Record<string, Record<string, string>> } {
  try {
    const raw = JSON.parse(localStorage.getItem(THEME_KEY) || 'null');
    return { ...clean(raw), vars: raw && typeof raw.vars === 'object' ? raw.vars : undefined };
  } catch {
    return clean(null);
  }
}

function readStaffMode(): Mode | null {
  try {
    const m = localStorage.getItem(MODE_KEY);
    return m === 'dark' || m === 'light' ? m : null;
  } catch {
    return null;
  }
}

function readStaffStyle(): StyleId | null {
  try {
    const s = localStorage.getItem(STYLE_KEY);
    return isStyle(s) ? s : null;
  } catch {
    return null;
  }
}

/**
 * Sets the attributes and the accent on <html> and keeps a copy of the club view for the next page load. The accent
 * shades are kept per style and mode ("style:mode"), because they depend on the surfaces of the style.
 */
function apply(view: ThemeView, style: StyleId, mode: Mode) {
  const d = document.documentElement;
  const club = normalizeTheme(view.theme);
  if (d.dataset.theme !== style) d.dataset.theme = style;
  if (d.dataset.mode !== mode) d.dataset.mode = mode;
  ACCENT_VARS.forEach(k => d.style.removeProperty(k));
  // The club accent belongs to the club style; another style of a staff member shows its own colours
  const vars = view.accent && style === club ? accentVars(view.accent) : {};
  Object.entries(vars).forEach(([k, v]) => d.style.setProperty(k, v));
  try {
    const old = readCache();
    const keep = old.accent === view.accent && old.theme === club ? old.vars ?? {} : {};
    const next = style === club ? { ...keep, [`${style}:${mode}`]: vars } : keep;
    localStorage.setItem(THEME_KEY, JSON.stringify({ ...view, theme: club, vars: next }));
  } catch { /* private mode: no copy, the server answer still applies */ }
}

type ClubTheme = {
  /** The style on this page: the staff member's own style, else the club style. */
  theme: ThemeId; mode: Mode; accent: string | null; logoUrl: string | null; logoSha256: string | null;
  /** The style of the club (Settings) and its accent (also while this staff member uses another style). */
  clubTheme: ThemeId;
  clubAccent: string | null;
  /** The staff member's own style (admin UI only); null = the club style. */
  staffStyle: ThemeId | null;
  setStaffStyle: (s: ThemeId | null) => void;
  /** The staff member's own mode (admin UI only); null = the default mode of the style. A new style has one mode. */
  setStaffMode: (m: Mode | null) => void;
  /** Asks the server again (after a change was saved). */
  refresh: () => Promise<void>;
};

const Ctx = createContext<ClubTheme>({
  theme: 'cyber', mode: 'dark', accent: null, logoUrl: null, logoSha256: null, clubTheme: 'cyber', clubAccent: null, staffStyle: null,
  setStaffStyle: () => undefined, setStaffMode: () => undefined, refresh: async () => undefined,
});

export function ClubThemeProvider({ staff, children }: { staff: boolean; children: React.ReactNode }) {
  const [view, setView] = useState<ThemeView>(clean(null));
  const [staffMode, setStaffModeState] = useState<Mode | null>(null);
  const [staffStyle, setStaffStyleState] = useState<ThemeId | null>(null);
  const [ready, setReady] = useState(false);

  // The copy first (the <head> script already applied it), then the server
  useEffect(() => {
    setView(clean(readCache()));
    setStaffModeState(staff ? readStaffMode() : null);
    setStaffStyleState(staff ? readStaffStyle() : null);
    setReady(true);
  }, [staff]);

  const clubTheme = normalizeTheme(view.theme);
  const theme = staffStyle ?? clubTheme;
  const mode: Mode = fixedMode(theme) ?? staffMode ?? DEFAULT_MODE[theme];
  useEffect(() => { if (ready) apply(view, theme, mode); }, [ready, view, theme, mode]);

  const refresh = useCallback(async () => {
    try {
      const res = await fetch(`${API}/api/public/theme`, { cache: 'no-store' });
      if (!res.ok) return; // 429 or the server is down: keep the last theme
      const next = clean(await res.json());
      setView(prev => (prev.theme === next.theme && prev.accent === next.accent && prev.logoSha256 === next.logoSha256 ? prev : next));
    } catch { /* offline: keep the last theme */ }
  }, []);

  useEffect(() => {
    refresh();
    const id = window.setInterval(refresh, 10_000);
    const onFocus = () => { refresh(); };
    window.addEventListener('focus', onFocus);
    return () => { window.clearInterval(id); window.removeEventListener('focus', onFocus); };
  }, [refresh]);

  const setStaffMode = useCallback((m: Mode | null) => {
    if (!staff) return;
    try { if (m) localStorage.setItem(MODE_KEY, m); else localStorage.removeItem(MODE_KEY); } catch { /* this page load only */ }
    setStaffModeState(m);
  }, [staff]);

  const setStaffStyle = useCallback((s: ThemeId | null) => {
    if (!staff) return;
    try { if (s) localStorage.setItem(STYLE_KEY, s); else localStorage.removeItem(STYLE_KEY); } catch { /* this page load only */ }
    setStaffStyleState(s);
  }, [staff]);

  const value = useMemo<ClubTheme>(() => ({
    theme, mode, accent: theme === clubTheme ? view.accent : null, logoSha256: view.logoSha256, clubTheme, clubAccent: view.accent, staffStyle,
    logoUrl: view.logoSha256 ? `${API}/api/public/theme/logo?v=${view.logoSha256.slice(0, 12)}` : null,
    setStaffStyle, setStaffMode, refresh,
  }), [theme, mode, clubTheme, staffStyle, view.accent, view.logoSha256, setStaffStyle, setStaffMode, refresh]);

  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

export const useClubTheme = () => useContext(Ctx);

/** The club logo when the Owner uploaded one, else the default icon. The image is checked by the server (PNG or JPEG). */
export function ClubLogo({ alt }: { alt: string }) {
  const { logoUrl } = useClubTheme();
  const [broken, setBroken] = useState<string | null>(null);
  if (!logoUrl || broken === logoUrl) return <Icon name="games" />;
  // eslint-disable-next-line @next/next/no-img-element
  return <img className="club-logo" src={logoUrl} alt={alt} onError={() => setBroken(logoUrl)} />;
}

/** Top bar: this staff member's own dark or light variant of the club theme (saved in this browser only). A new style has one mode. */
export function ModeToggle() {
  const { theme, mode, setStaffMode } = useClubTheme();
  if (fixedMode(theme)) return null;
  const next: Mode = mode === 'dark' ? 'light' : 'dark';
  const label = next === 'light' ? t.theme.toLight : t.theme.toDark;
  return (
    <button type="button" className="btn btn-sm mode-toggle" aria-label={label} title={label} onClick={() => setStaffMode(next)}>
      <Icon name={mode === 'dark' ? 'sun' : 'moon'} />
    </button>
  );
}
