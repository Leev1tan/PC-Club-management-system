import registry from './styles.json';

// Club styles (styles phase 1): the four club themes and the six new styles of app/styles.json (the same ids as
// Cms.Shared.ClubStyles). A new style has one mode, its own navigation (side or top) and its own hall view
// (app/halls/). The club picks the default style in Settings; a staff member may use another one in this browser.

export type ClubThemeId = keyof typeof registry.themes;
export type NewStyleId = keyof typeof registry.styles;
export type StyleId = ClubThemeId | NewStyleId;
export type Mode = 'dark' | 'light';

export const CLUB_THEMES = Object.keys(registry.themes) as ClubThemeId[];
export const NEW_STYLES = Object.keys(registry.styles) as NewStyleId[];
export const STYLES: StyleId[] = [...CLUB_THEMES, ...NEW_STYLES];

export const isStyle = (s: unknown): s is StyleId => typeof s === 'string' && (STYLES as string[]).includes(s);
export const isNewStyle = (s: unknown): s is NewStyleId => typeof s === 'string' && (NEW_STYLES as string[]).includes(s);

/** The mode a style starts in (the only mode of a new style). */
export const DEFAULT_MODE = Object.fromEntries([
  ...Object.entries(registry.themes).map(([id, v]) => [id, v.mode]),
  ...Object.entries(registry.styles).map(([id, v]) => [id, v.mode]),
]) as Record<StyleId, Mode>;

/** The one mode of a new style; null for a club theme (staff may switch it between dark and light). */
export const fixedMode = (s: StyleId): Mode | null => (isNewStyle(s) ? (registry.styles[s].mode as Mode) : null);

/** Where the navigation of the style sits on a wide screen (phones always get the bottom tab bar of a new style). */
export const navOf = (s: StyleId): 'side' | 'top' => (isNewStyle(s) ? (registry.styles[s].nav as 'side' | 'top') : 'side');

/** The club theme that the lock screens of the PCs show for a style (the same rule as Cms.Shared.ClubStyles.LauncherTheme). */
export const launcherOf = (s: StyleId): ClubThemeId => (isNewStyle(s) ? (registry.styles[s].launcher as ClubThemeId) : s);
