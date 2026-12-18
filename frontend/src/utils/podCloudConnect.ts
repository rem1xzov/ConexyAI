// No Google token is stored in the SPA. The in-tab state corroborates the server's signed,
// single-use Pod + owner binding and expires at the same time as the PKCE challenge.
const FLOW = 'conexy.pod-google-flow.v1';
const SETUP = 'conexy.pod-google-setup.v1';
const TTL = 10 * 60 * 1000;
const POD_ID = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;

function saved(key: string): { pod: string; state?: string; until: number } | null {
  try {
    const value = JSON.parse(sessionStorage.getItem(key) || 'null');
    return value && POD_ID.test(value.pod) && Number.isFinite(value.until) && value.until > Date.now() ? value : null;
  } catch { return null; }
}

export function googleAuthorizationUrl(url: string, pod: string): string {
  const authorize = new URL(url);
  const state = authorize.searchParams.get('state');
  if (authorize.origin !== 'https://accounts.google.com' || !state || !POD_ID.test(pod)) throw new Error('Invalid Google connection');
  sessionStorage.setItem(FLOW, JSON.stringify({ pod, state, until: Date.now() + TTL }));
  return authorize.toString();
}

export function takePodGoogleState(state: string | null): string | null {
  const flow = saved(FLOW);
  if (!state || !flow || flow.state !== state) return null;
  sessionStorage.removeItem(FLOW);
  return flow.pod;
}

// A Capacitor webview never performs Google OAuth. Only the public Pod ID is passed to the
// ordinary HTTPS site in the system browser; that browser must authenticate as the Pod owner.
export function setupLink(pod: string, origin: string = location.origin): string {
  if (!POD_ID.test(pod)) throw new Error('Invalid Pod');
  const url = new URL(origin);
  if (origin !== url.origin || (url.protocol !== 'https:' && url.origin !== location.origin)) throw new Error('Invalid callback site');
  url.pathname = '/';
  url.searchParams.set('connectPod', pod);
  return url.toString();
}

export function pendingSetupPod(url: URL): string | null {
  const requested = url.searchParams.get('connectPod');
  if (requested && POD_ID.test(requested)) {
    sessionStorage.setItem(SETUP, JSON.stringify({ pod: requested, until: Date.now() + TTL }));
    return requested;
  }
  return saved(SETUP)?.pod || null;
}

export function clearSetupPod() { sessionStorage.removeItem(SETUP); }
