import http from 'node:http';
import type { Plugin } from 'vite';
import { COMMAND_CENTER_HEADER, COMMAND_CENTER_HEADER_VALUE, MAX_REQUEST_BYTES, registrationPasswordFitsLogin, validateCreateTask } from './src/limits';

const readPath = /^\/api\/(?:health|tasks|plans|diagnostics\/local|tasks\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const userAuthPath = /^\/api\/(?:auth\/(?:csrf|session|login|logout|register|password\/(?:forgot|reset))|account\/me)$/;
const personalTaskPath = /^\/api\/personal\/tasks(?:\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?$/i;
const personalProviderPath = '/api/personal/providers';
const personalRunPath = /^\/api\/personal\/tasks\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\/runs$/i;
const hostedJobProviders = new Set(['groq', 'gemini', 'openrouter']);
const personalConversationPath = /^\/api\/personal\/conversations(?:\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?$/i;
const createPath = '/api/tasks';
const localRunnerPath = /^\/api\/local-runner\/(?:session|capabilities|tasks\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\/(?:intent|approve)|runs\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?:\/execute)?)$/i;
const UPSTREAM_TIMEOUT_MS = 8000;
const BODY_TIMEOUT_MS = 8000;
const MAX_AUTH_REQUEST_BYTES = 4096;

export function apiTarget(value = process.env.HIC_API_URL ?? 'http://127.0.0.1:19480'): URL {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    throw new Error('HIC_API_URL must be an HTTP URL pointing to 127.0.0.1.');
  }
  if (url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || url.username || url.password ||
      url.pathname !== '/' || url.search || url.hash) {
    throw new Error('HIC_API_URL must be an HTTP origin on 127.0.0.1 without credentials or a path.');
  }
  return url;
}

function reject(res: http.ServerResponse, status: number, message: string, close = false) {
  if (res.headersSent) return;
  res.writeHead(status, {
    'Content-Type': 'text/plain; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'X-HIC-Proxy-Error': 'rejected',
    ...(close ? { Connection: 'close' } : {}),
  }).end(message);
}

const header = (req: http.IncomingMessage, name: string) => {
  const value = req.headers[name];
  return Array.isArray(value) ? value.join(',') : value;
};

function forward(req: http.IncomingMessage, res: http.ServerResponse, target: URL, method: 'GET' | 'POST', path: string, timeoutMs: number, body?: string, authorization?: string, cookies?: string, origin?: string, csrfToken?: string, forwardResponseCookies = false, forwardedProto?: 'http' | 'https') {
  let timedOut = false;
  let connected = false;
  const headers: http.OutgoingHttpHeaders = { accept: 'application/json' };
  if (authorization) headers.authorization = authorization;
  if (cookies) headers.cookie = cookies;
  if (origin) headers.origin = origin;
  if (csrfToken) headers['x-hic-csrf'] = csrfToken;
  if (forwardedProto) headers['x-forwarded-proto'] = forwardedProto;
  if (body !== undefined) {
    headers['content-type'] = 'application/json; charset=utf-8';
    headers['content-length'] = Buffer.byteLength(body);
  }
  const upstream = http.request({ hostname: target.hostname, port: target.port || 80, path, method, headers }, (response) => {
    res.writeHead(response.statusCode ?? 502, {
      'Content-Type': response.headers['content-type'] ?? 'application/octet-stream',
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
      ...(forwardResponseCookies && response.headers['set-cookie']
        ? { 'Set-Cookie': response.headers['set-cookie'] }
        : {}),
    });
    response.pipe(res);
  });
  upstream.on('socket', (socket) => {
    if (!socket.connecting) connected = true;
    else socket.once('connect', () => { connected = true; });
  });
  upstream.setTimeout(timeoutMs, () => {
    timedOut = true;
    upstream.destroy(new Error('Control Plane request timed out'));
  });
  upstream.on('error', () => {
    // "unreachable" is only reported when no connection was made, so a POST with that outcome was never delivered.
    const kind = timedOut ? 'timeout' : connected ? 'interrupted' : 'unreachable';
    if (!res.headersSent) res.writeHead(kind === 'timeout' ? 504 : 502, {
      'Content-Type': 'text/plain; charset=utf-8',
      'Cache-Control': 'no-store',
      'X-HIC-Proxy-Error': kind,
    });
    res.end('Control Plane is unavailable.');
  });
  req.on('aborted', () => upstream.destroy());
  upstream.end(body);
}

function readBody(req: http.IncomingMessage, timeoutMs: number, maxBytes = MAX_REQUEST_BYTES): Promise<{ ok: true; body: Buffer } | { ok: false; status: number; message: string }> {
  return new Promise((resolve) => {
    const chunks: Buffer[] = [];
    let size = 0;
    let settled = false;
    const finish = (result: { ok: true; body: Buffer } | { ok: false; status: number; message: string }) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(result);
    };
    const timer = setTimeout(() => {
      finish({ ok: false, status: 408, message: 'Request body was not received in time.' });
      req.destroy();
    }, timeoutMs);
    req.on('data', (chunk: Buffer) => {
      if (settled) return;
      size += chunk.length;
      if (size > maxBytes) {
        chunks.length = 0;
        finish({ ok: false, status: 413, message: 'Request body is too large.' });
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => finish({ ok: true, body: Buffer.concat(chunks) }));
    req.on('error', () => finish({ ok: false, status: 400, message: 'Request body could not be read.' }));
  });
}

function userAuthCookies(req: http.IncomingMessage): string | undefined {
  const raw = header(req, 'cookie');
  if (!raw) return undefined;
  const allowed = new Set(['hic-user-session', 'hic-antiforgery']);
  const cookies = raw.split(';').map(part => part.trim()).filter(part => {
    const separator = part.indexOf('=');
    return separator > 0 && allowed.has(part.slice(0, separator));
  });
  return cookies.length ? cookies.join('; ') : undefined;
}

async function userAuthRequest(
  req: http.IncomingMessage, res: http.ServerResponse, target: URL, origin: string,
  path: string, timeouts: Required<ProxyOptions>,
) {
  const isGet = req.method === 'GET';
  const isLogin = req.method === 'POST' && path === '/api/auth/login';
  const isLogout = req.method === 'POST' && path === '/api/auth/logout';
  const isForgot = req.method === 'POST' && path === '/api/auth/password/forgot';
  const isReset = req.method === 'POST' && path === '/api/auth/password/reset';
  const isRegister = req.method === 'POST' && path === '/api/auth/register';
  const isPersonalCreate = req.method === 'POST' && path === '/api/personal/tasks';
  const isRunStart = req.method === 'POST' && personalRunPath.test(path);
  const isConversationCreate = req.method === 'POST' && path === '/api/personal/conversations';
  const isPersonal = personalTaskPath.test(path);
  const forwardedProto = origin.startsWith('https://') ? 'https' : 'http';
  if ((!isGet && !isLogin && !isLogout && !isForgot && !isReset && !isRegister && !isPersonalCreate && !isConversationCreate && !isRunStart) ||
      (isGet && (path === '/api/auth/password/forgot' || path === '/api/auth/password/reset' || path === '/api/auth/register')))
    return reject(res, 403, 'Authentication endpoint is not allowlisted.', true);
  if (header(req, 'proxy-authorization') !== undefined || header(req, 'authorization') !== undefined)
    return reject(res, 403, 'Authentication credentials were rejected.', true);

  const requestOrigin = header(req, 'origin');
  const site = header(req, 'sec-fetch-site');
  if (site !== undefined && site !== 'same-origin')
    return reject(res, 403, 'Cross-site requests are not accepted.', true);
  if (isGet) {
    if (requestOrigin !== undefined && requestOrigin !== origin)
      return reject(res, 403, 'Cross-origin requests are not accepted.', true);
    if (header(req, 'content-length') !== undefined || header(req, 'transfer-encoding') !== undefined)
      return reject(res, 400, 'Read requests must not include a body.', true);
    forward(req, res, target, 'GET', path.slice(4), timeouts.upstreamTimeoutMs,
      undefined, undefined, userAuthCookies(req), undefined, undefined, true, forwardedProto);
    return;
  }

  if (requestOrigin !== origin)
    return reject(res, 403, 'Requests must originate from the HIC dashboard.', true);
  const csrfToken = header(req, 'x-hic-csrf');
  if (!csrfToken || csrfToken.length > 4096)
    return reject(res, 403, 'Authentication request was rejected.', true);

  if (isLogout) {
    if ((header(req, 'content-length') !== undefined && header(req, 'content-length') !== '0') ||
        header(req, 'transfer-encoding') !== undefined || header(req, 'content-type') !== undefined)
      return reject(res, 400, 'Logout does not accept a request body.', true);
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      undefined, undefined, userAuthCookies(req), origin, csrfToken, true, forwardedProto);
    return;
  }

  const [mediaType, ...parameters] = (header(req, 'content-type') ?? '').split(';').map(part => part.trim().toLowerCase());
  if (mediaType !== 'application/json' || parameters.some(part => part !== '' && part !== 'charset=utf-8'))
    return reject(res, 415, 'Content-Type must be application/json.', true);
  const encoding = header(req, 'content-encoding');
  if (encoding !== undefined && encoding.toLowerCase() !== 'identity')
    return reject(res, 415, 'Encoded request bodies are not accepted.', true);
  const declared = Number(header(req, 'content-length') ?? '0');
  const maxBytes = isRunStart ? 4096 : isRegister ? 8192 : isPersonal ? 16384 : MAX_AUTH_REQUEST_BYTES;
  if (Number.isFinite(declared) && declared > maxBytes)
    return reject(res, 413, 'Request body is too large.', true);

  const received = await readBody(req, timeouts.bodyTimeoutMs, maxBytes);
  if (!received.ok) return reject(res, received.status, received.message, true);
  let parsed: unknown;
  try { parsed = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(received.body)); }
  catch { return reject(res, 400, 'Request body must be valid UTF-8 JSON.'); }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed))
    return reject(res, 400, 'Invalid authentication request.');
  const fields = parsed as Record<string, unknown>;
  if (isRegister) {
    if (Object.keys(fields).length !== 3 || typeof fields.token !== 'string' ||
        !/^[A-Za-z0-9+/]{43}=$/.test(fields.token) || typeof fields.username !== 'string' ||
        !fields.username.trim() || fields.username.length > 64 || fields.username.includes('@') ||
        typeof fields.password !== 'string' || fields.password.length < 12 || fields.password.length > 1024 ||
        !registrationPasswordFitsLogin(fields.password))
      return reject(res, 400, 'Registration could not be completed.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ token: fields.token, username: fields.username, password: fields.password }),
      undefined, userAuthCookies(req), origin, csrfToken, true, forwardedProto);
    return;
  }
  if (isConversationCreate) {
    if (Object.keys(fields).length !== 1 || typeof fields.title !== 'string' ||
        !fields.title.trim() || fields.title.length > 200)
      return reject(res, 400, 'Invalid personal conversation request.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ title: fields.title }), undefined,
      userAuthCookies(req), origin, csrfToken, false, forwardedProto);
    return;
  }
  if (isRunStart) {
    if (fields.providerId === undefined || fields.providerId === '' || fields.providerId === 'disabled')
      return reject(res, 400, 'Choose a provider before running.');
    if (typeof fields.providerId !== 'string' || !/^[a-z0-9-]{1,40}$/.test(fields.providerId))
      return reject(res, 400, 'Choose a provider before running.');
    if (fields.providerId === 'offline-mock') {
      if (Object.keys(fields).length !== 1)
        return reject(res, 400, 'Invalid personal job request.');
      forward(req, res, target, 'POST', path.slice(4), Math.max(timeouts.upstreamTimeoutMs, 30000),
        JSON.stringify({ providerId: 'offline-mock' }), undefined, userAuthCookies(req), origin, csrfToken, false, forwardedProto);
      return;
    }
    if (!hostedJobProviders.has(fields.providerId) ||
        Object.keys(fields).some(key => key !== 'providerId' && key !== 'apiKey'))
      return reject(res, 400, 'Invalid personal job request.');
    const suppliedKey = typeof fields.apiKey === 'string' && fields.apiKey.trim() !== '';
    if (!suppliedKey) {
      forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
        JSON.stringify({ providerId: fields.providerId }), undefined,
        userAuthCookies(req), origin, csrfToken, false, forwardedProto);
      return;
    }
    if (typeof fields.apiKey !== 'string' || !/^[\x21-\x7e]{16,512}$/.test(fields.apiKey))
      return reject(res, 400, 'Invalid personal job request.');
    forward(req, res, target, 'POST', path.slice(4), Math.max(timeouts.upstreamTimeoutMs, 30000),
      JSON.stringify({ providerId: fields.providerId, apiKey: fields.apiKey }), undefined,
      userAuthCookies(req), origin, csrfToken, false, forwardedProto);
    return;
  }
  if (isPersonalCreate) {
    if (Object.keys(fields).some(key => key !== 'title' && key !== 'description') ||
        typeof fields.title !== 'string' || !fields.title.trim() || fields.title.length > 200 ||
        typeof fields.description !== 'string' || fields.description.length > 8000)
      return reject(res, 400, 'Invalid personal task request.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ title: fields.title, description: fields.description }), undefined,
      userAuthCookies(req), origin, csrfToken, false, forwardedProto);
    return;
  }
  if (isForgot) {
    if (Object.keys(fields).length !== 1 || typeof fields.identifier !== 'string' ||
        fields.identifier.trim().length < 1 || fields.identifier.length > 320)
      return reject(res, 400, 'Invalid recovery request.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ identifier: fields.identifier }), undefined, userAuthCookies(req), origin, csrfToken, true, forwardedProto);
    return;
  }
  if (isReset) {
    if (Object.keys(fields).length !== 2 || typeof fields.token !== 'string' ||
        !/^[A-Za-z0-9+/]{43}=$/.test(fields.token) || typeof fields.newPassword !== 'string' ||
        fields.newPassword.length < 12 || fields.newPassword.length > 1024)
      return reject(res, 400, 'Invalid recovery request.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ token: fields.token, newPassword: fields.newPassword }),
      undefined, userAuthCookies(req), origin, csrfToken, true, forwardedProto);
    return;
  }
  if (
      Object.keys(parsed).length !== 2 ||
      typeof (parsed as Record<string, unknown>).identifier !== 'string' ||
      (parsed as Record<string, string>).identifier.length < 1 ||
      (parsed as Record<string, string>).identifier.length > 320 ||
      typeof (parsed as Record<string, unknown>).password !== 'string' ||
      (parsed as Record<string, string>).password.length < 1 ||
      (parsed as Record<string, string>).password.length > 1024)
    return reject(res, 400, 'Invalid login request.');

  const body = JSON.stringify({
    identifier: (parsed as Record<string, string>).identifier,
    password: (parsed as Record<string, string>).password,
  });
  forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
    body, undefined, userAuthCookies(req), origin, csrfToken, true, forwardedProto);
}

async function createTask(req: http.IncomingMessage, res: http.ServerResponse, target: URL, origin: string, timeouts: Required<ProxyOptions>) {
  if (header(req, 'origin') !== origin) return reject(res, 403, 'Requests must originate from the HIC dashboard.', true);
  const site = header(req, 'sec-fetch-site');
  if (site !== undefined && site !== 'same-origin') return reject(res, 403, 'Cross-site requests are not accepted.', true);
  if (header(req, 'authorization') !== undefined || header(req, 'proxy-authorization') !== undefined) {
    return reject(res, 403, 'Credentials are not accepted.', true);
  }
  if (header(req, COMMAND_CENTER_HEADER.toLowerCase()) !== COMMAND_CENTER_HEADER_VALUE) {
    return reject(res, 403, 'Missing Command Center request header.', true);
  }
  const [mediaType, ...parameters] = (header(req, 'content-type') ?? '').split(';').map(part => part.trim().toLowerCase());
  if (mediaType !== 'application/json' || parameters.some(part => part !== '' && part !== 'charset=utf-8')) {
    return reject(res, 415, 'Content-Type must be application/json.', true);
  }
  const encoding = header(req, 'content-encoding');
  if (encoding !== undefined && encoding.toLowerCase() !== 'identity') return reject(res, 415, 'Encoded request bodies are not accepted.', true);
  const declared = Number(header(req, 'content-length') ?? '0');
  if (Number.isFinite(declared) && declared > MAX_REQUEST_BYTES) return reject(res, 413, 'Request body is too large.', true);

  const received = await readBody(req, timeouts.bodyTimeoutMs);
  if (!received.ok) return reject(res, received.status, received.message, true);
  let parsed: unknown;
  try {
    parsed = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(received.body));
  } catch {
    return reject(res, 400, 'Request body must be valid UTF-8 JSON.');
  }
  const validation = validateCreateTask(parsed);
  if (!validation.ok) return reject(res, 400, validation.error);
  forward(req, res, target, 'POST', '/tasks', timeouts.upstreamTimeoutMs, JSON.stringify(validation.value));
}

function validRunnerAuthorization(value: string | undefined): value is string {
  return value !== undefined && /^Bearer [A-Za-z0-9+/_=-]{40,128}$/.test(value);
}

async function localRunnerRequest(
  req: http.IncomingMessage, res: http.ServerResponse, target: URL, origin: string,
  path: string, timeouts: Required<ProxyOptions>,
) {
  const requestOrigin = header(req, 'origin');
  const site = header(req, 'sec-fetch-site');
  if (site !== undefined && site !== 'same-origin') return reject(res, 403, 'Cross-site requests are not accepted.', true);
  const sameOriginReadWithoutOrigin = req.method === 'GET' && requestOrigin === undefined && site === 'same-origin';
  if (!sameOriginReadWithoutOrigin && requestOrigin !== origin)
    return reject(res, 403, 'Requests must originate from the HIC dashboard.', true);
  if (header(req, 'proxy-authorization') !== undefined ||
      header(req, 'x-hic-request') !== 'local-runner') {
    return reject(res, 403, 'Local runner request was rejected.', true);
  }
  const isSession = path === '/api/local-runner/session';
  const isRead = req.method === 'GET' &&
    (/^\/api\/local-runner\/(?:capabilities|tasks\/[0-9a-f-]+\/intent|runs\/[0-9a-f-]+)$/i.test(path));
  const isApprove = req.method === 'POST' &&
    /^\/api\/local-runner\/tasks\/[0-9a-f-]+\/approve$/i.test(path);
  const isExecute = req.method === 'POST' &&
    /^\/api\/local-runner\/runs\/[0-9a-f-]+\/execute$/i.test(path);
  if (!isSession && !isRead && !isApprove && !isExecute)
    return reject(res, 403, 'Local runner endpoint is not allowlisted.', true);

  const authorization = header(req, 'authorization');
  if ((isSession && authorization !== undefined) ||
      (!isSession && !validRunnerAuthorization(authorization))) {
    return reject(res, 403, 'Local runner credentials were rejected.', true);
  }
  if (isRead) {
    if (header(req, 'content-length') !== undefined || header(req, 'transfer-encoding') !== undefined)
      return reject(res, 400, 'Read requests must not include a body.', true);
    forward(req, res, target, 'GET', path.slice(4), timeouts.upstreamTimeoutMs, undefined, authorization);
    return;
  }

  if (isExecute) {
    if ((Number(header(req, 'content-length') ?? '0') || 0) > 0 ||
        header(req, 'transfer-encoding') !== undefined ||
        header(req, 'content-type') !== undefined)
      return reject(res, 400, 'The allowlisted action does not accept arguments.', true);
    const received = await readBody(req, timeouts.bodyTimeoutMs);
    if (!received.ok || received.body.length !== 0) return reject(res, 400, 'The allowlisted action does not accept arguments.', true);
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs, undefined, authorization);
    return;
  }

  const [mediaType, ...parameters] = (header(req, 'content-type') ?? '').split(';').map(part => part.trim().toLowerCase());
  if (mediaType !== 'application/json' || parameters.some(part => part !== '' && part !== 'charset=utf-8') ||
      (header(req, 'content-encoding') !== undefined && header(req, 'content-encoding')?.toLowerCase() !== 'identity'))
    return reject(res, 415, 'Content-Type must be application/json.', true);
  const received = await readBody(req, timeouts.bodyTimeoutMs);
  if (!received.ok) return reject(res, received.status, received.message, true);
  let parsed: unknown;
  try { parsed = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(received.body)); }
  catch { return reject(res, 400, 'Request body must be valid UTF-8 JSON.'); }

  if (isSession) {
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed) ||
        Object.keys(parsed).length !== 1 ||
        typeof (parsed as Record<string, unknown>).bootstrapToken !== 'string' ||
        !/^[A-Za-z0-9+/]{43}=$/.test((parsed as Record<string, string>).bootstrapToken))
      return reject(res, 400, 'Invalid local session request.');
    forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
      JSON.stringify({ bootstrapToken: (parsed as Record<string, string>).bootstrapToken }));
    return;
  }

  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed) ||
      Object.keys(parsed).length !== 1 ||
      typeof (parsed as Record<string, unknown>).intentDigestSha256 !== 'string' ||
      !/^[0-9a-f]{64}$/.test((parsed as Record<string, string>).intentDigestSha256))
    return reject(res, 400, 'Invalid approval intent.');
  forward(req, res, target, 'POST', path.slice(4), timeouts.upstreamTimeoutMs,
    JSON.stringify({ intentDigestSha256: (parsed as Record<string, string>).intentDigestSha256 }), authorization);
}

export interface ProxyOptions { upstreamTimeoutMs?: number; bodyTimeoutMs?: number }

export function localApiProxy(value?: string, options: ProxyOptions = {}): Plugin {
  const target = apiTarget(value);
  const timeouts = { upstreamTimeoutMs: options.upstreamTimeoutMs ?? UPSTREAM_TIMEOUT_MS, bodyTimeoutMs: options.bodyTimeoutMs ?? BODY_TIMEOUT_MS };
  return {
    name: 'hic-local-api',
    configureServer(server) {
      server.middlewares.use('/api', (req, res) => {
        const path = `/api${req.url ?? ''}`;
        const port = req.socket.localPort;
        const origin = `${server.config.server.https ? 'https' : 'http'}://127.0.0.1:${port}`;
        // Host check blocks DNS-rebinding; Origin checks block hostile pages from reading or writing.
        const host = header(req, 'host');
        const authority = header(req, ':authority');
        if (!port || (host ?? authority) !== `127.0.0.1:${port}` ||
            (authority !== undefined && authority !== `127.0.0.1:${port}`))
          return reject(res, 403, 'Unexpected host.');
        const requestOrigin = header(req, 'origin');
        if (userAuthPath.test(path) || personalTaskPath.test(path) || personalConversationPath.test(path) ||
            path === personalProviderPath || personalRunPath.test(path)) {
          void userAuthRequest(req, res, target, origin, path, timeouts);
          return;
        }
        if (req.method === 'GET' && readPath.test(path)) {
          if (requestOrigin !== undefined && requestOrigin !== origin) return reject(res, 403, 'Cross-origin requests are not accepted.');
          forward(req, res, target, 'GET', path.slice(4), timeouts.upstreamTimeoutMs);
          return;
        }
        if (localRunnerPath.test(path)) {
          void localRunnerRequest(req, res, target, origin, path, timeouts);
          return;
        }
        if (req.method === 'POST' && path === createPath) {
          void createTask(req, res, target, origin, timeouts);
          return;
        }
        reject(res, 403, 'Only permitted endpoints are available.', req.method !== 'GET' && req.method !== 'HEAD');
      });
    },
  };
}
