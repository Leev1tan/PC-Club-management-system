import { errorMessage, t } from './i18n';

// API access for the admin UI.
// Same origin by default: the API is served under /api on the host that serves this UI
// (Cms.Server wwwroot, the admin-ui container proxy, or an ingress path split).
// NEXT_PUBLIC_API_URL (build time) points the UI to another API origin, e.g. for `npm run dev`;
// that origin must then be listed in the server setting Cors:AllowedOrigins.
export const API = process.env.NEXT_PUBLIC_API_URL ||
  (typeof window !== 'undefined' ? window.location.origin : 'http://localhost:5081');

export type Role = 'Owner' | 'Manager' | 'Cashier' | 'Tech';
/** The signed-in staff member; currency = ISO code of the club currency (UAH, EUR, USD, PLN). */
export type Me = { id: string; username: string; displayName: string; role: Role; currency?: string; timeZone?: string };
export type DemoAccount = { username: string; password: string; role: Role };
export type AuthStatus = { setupRequired: boolean; demoMode: boolean; demoAccounts: DemoAccount[] | null };

/** What each role may do; mirrors the server policies (the server always checks again). */
export function permissions(role: Role) {
  return {
    frontDesk: role === 'Owner' || role === 'Manager' || role === 'Cashier',
    management: role === 'Owner' || role === 'Manager',
    deviceAdmin: role === 'Owner' || role === 'Manager' || role === 'Tech',
    owner: role === 'Owner',
  };
}
export type Permissions = ReturnType<typeof permissions>;

let unauthorizedHandler: (() => void) | null = null;

/** Called when the login cookie is no longer valid (expired, password or role changed). */
export function setUnauthorizedHandler(handler: (() => void) | null) {
  unauthorizedHandler = handler;
}

/**
 * fetch() with the login cookie. State-changing requests carry the X-CCMS-CSRF header: the server
 * refuses cookie requests without it (a cross-site page cannot add the header).
 */
export async function api(path: string, init: RequestInit = {}): Promise<Response> {
  const method = (init.method || 'GET').toUpperCase();
  const headers = new Headers(init.headers);
  if (!['GET', 'HEAD', 'OPTIONS'].includes(method)) headers.set('X-CCMS-CSRF', '1');
  if (init.body && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json');
  let res: Response;
  try {
    res = await fetch(`${API}${path}`, { ...init, method, headers, credentials: 'include' });
  } catch {
    // No network or no server: an answer like a server error, so every caller shows its error toast
    // ("server unreachable") instead of an unhandled rejection and no feedback
    return new Response(JSON.stringify({ code: 'unreachable', error: t.common.unreachable }),
      { status: 503, headers: { 'Content-Type': 'application/json', [OFFLINE_HEADER]: '1' } });
  }
  if (res.status === 401 && unauthorizedHandler && !path.startsWith('/api/auth/')) unauthorizedHandler();
  return res;
}

const OFFLINE_HEADER = 'X-CCMS-Offline';
/** True for the answer of api() when the request did not reach the server (network down, server stopped). */
export const isOffline = (res: Response) => res.headers.get(OFFLINE_HEADER) === '1';

export const postJson = (path: string, body?: unknown, method = 'POST') =>
  api(path, { method, body: body === undefined ? undefined : JSON.stringify(body) });

export async function errorText(res: Response): Promise<string> {
  if (res.status === 403) {
    // The public demo refuses some changes with its own 403 (Demo/DemoEndpoints.cs): say so, not "no permission".
    // A 403 with a code says why (a receipt of a closed shift, an old receipt): show that text.
    const body = await res.text().catch(() => '');
    try {
      const json = JSON.parse(body);
      const translated = json?.code ? errorMessage(json.code, json.args) : null;
      if (translated) return translated;
    } catch { /* not JSON */ }
    return /public demo/i.test(body) ? t.common.demoBlocked : t.common.forbidden;
  }
  if (res.status === 429) return t.common.tooMany;
  const text = await res.text();
  try {
    const json = JSON.parse(text);
    // Billing errors carry a code with a translated text (app/i18n.ts)
    const translated = json.code ? errorMessage(json.code, json.args) : null;
    if (translated) return translated;
    return json.error ?? json.title ?? text;
  } catch {
    return text || `HTTP ${res.status}`;
  }
}

/** JSON of a successful response, or null (403/404 and network errors). */
export async function getJson<T>(path: string): Promise<T | null> {
  try {
    const res = await api(path);
    return res.ok ? ((await res.json()) as T) : null;
  } catch {
    return null;
  }
}

/** The code, the arguments and the text of an error answer (the text as errorText gives it). */
export async function apiError(res: Response): Promise<{ code: string | null; args: string[]; text: string }> {
  const body = await res.clone().text().catch(() => '');
  let code: string | null = null;
  let args: string[] = [];
  try {
    const json = JSON.parse(body);
    code = typeof json?.code === 'string' ? json.code : null;
    args = Array.isArray(json?.args) ? json.args.map(String) : [];
  } catch { /* not JSON */ }
  return { code, args, text: await errorText(res) };
}
