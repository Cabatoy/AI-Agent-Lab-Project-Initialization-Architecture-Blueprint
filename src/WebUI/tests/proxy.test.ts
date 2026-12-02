// @vitest-environment node
import http from 'node:http';
import { once } from 'node:events';
import { afterAll, beforeAll, beforeEach, describe, expect, it } from 'vitest';
import { createServer, type ViteDevServer } from 'vite';
import { apiTarget, localApiProxy, type ProxyOptions } from '../vite.proxy';
import { DESCRIPTION_MAX_LENGTH, MAX_REQUEST_BYTES } from '../src/limits';

type Recorded = { method?: string; url?: string; headers: http.IncomingHttpHeaders; body: string };
type Mode = 'ok' | 'error' | 'hang' | 'reset' | 'malformed' | 'registration-disabled';

const created = {
  id: '01234567-89ab-cdef-0123-456789abcdef', title: 'Synthetic', description: 'Synthetic request',
  status: 'Draft', attemptCount: 0, result: null, errorMessage: null,
  createdAtUtc: '2026-11-06T12:00:00Z', updatedAtUtc: '2026-11-06T12:00:00Z',
};
const SECRET_MARKER = 'synthetic-private-request-marker';

async function listen(server: http.Server) {
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  const address = server.address();
  if (!address || typeof address === 'string') throw new Error('No port');
  return address.port;
}

async function startProxy(target: string, options?: ProxyOptions) {
  const vite = await createServer({ configFile: false, logLevel: 'silent', plugins: [localApiProxy(target, options)],
    server: { host: '127.0.0.1', port: 0, cors: false, hmr: false } });
  await vite.listen();
  const bound = vite.httpServer?.address();
  if (!bound || typeof bound === 'string') throw new Error('No proxy port');
  return { vite, origin: `http://127.0.0.1:${bound.port}`, port: bound.port };
}

const close = (server: http.Server) => new Promise<void>((resolve) => { server.closeAllConnections(); server.close(() => resolve()); });

describe('local development proxy', () => {
  let upstream: http.Server;
  let vite: ViteDevServer;
  let origin: string;
  let proxyPort: number;
  let mode: Mode = 'ok';
  const received: Recorded[] = [];

  const post = (body: string, headers: Record<string, string> = {}) => fetch(`${origin}/api/tasks`, {
    method: 'POST', body,
    headers: { 'content-type': 'application/json', origin, 'x-hic-request': 'command-center', ...headers },
  });
  const valid = JSON.stringify({ title: 'Synthetic', description: `Synthetic request ${SECRET_MARKER}` });

  beforeAll(async () => {
    upstream = http.createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on('data', chunk => chunks.push(chunk));
      req.on('end', () => {
        received.push({ method: req.method, url: req.url, headers: req.headers, body: Buffer.concat(chunks).toString('utf8') });
        if (mode === 'hang') return;
        if (mode === 'reset') { req.socket.destroy(); return; }
        if (mode === 'error') { res.writeHead(500, { 'content-type': 'application/json' }).end('{"error":"boom"}'); return; }
        if (mode === 'registration-disabled') { res.writeHead(503).end(); return; }
        if (mode === 'malformed') { res.writeHead(201, { 'content-type': 'application/json' }).end('{not json'); return; }
        if (req.url === '/auth/csrf') {
          res.writeHead(200, { 'content-type': 'application/json', 'set-cookie': 'hic-antiforgery=synthetic; HttpOnly; SameSite=Strict; Path=/' })
            .end('{"requestToken":"synthetic-csrf-token"}');
          return;
        }
        if (req.url === '/auth/login') {
          res.writeHead(200, { 'content-type': 'application/json', 'set-cookie': 'hic-user-session=synthetic; HttpOnly; SameSite=Strict; Path=/' })
            .end('{"authenticated":true}');
          return;
        }
        if (req.url === '/auth/logout') {
          res.writeHead(204, { 'set-cookie': 'hic-user-session=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0' }).end();
          return;
        }
        if (req.method === 'POST') res.writeHead(201, { 'content-type': 'application/json' }).end(JSON.stringify(created));
        else res.writeHead(200, { 'content-type': 'application/json' }).end('[]');
      });
    });
    const port = await listen(upstream);
    ({ vite, origin, port: proxyPort } = await startProxy(`http://127.0.0.1:${port}`, { upstreamTimeoutMs: 300, bodyTimeoutMs: 300 }));
  });
  beforeEach(() => { received.length = 0; mode = 'ok'; });
  afterAll(async () => {
    await vite?.close();
    if (upstream) await close(upstream);
  });

  it('only forwards same-origin registration POSTs with CSRF and a bounded JSON payload', async () => {
    const path = `${origin}/api/auth/register`;
    const headers = { origin, 'content-type': 'application/json', 'x-hic-csrf': 'token',
      cookie: 'hic-antiforgery=synthetic; unrelated=private' };
    const body = JSON.stringify({ token: 'A'.repeat(43) + '=', username: 'pilot', password: 'synthetic-password' });
    expect((await fetch(path, { method: 'POST', headers, body })).status).toBe(201);
    expect(received.at(-1)).toMatchObject({ method: 'POST', url: '/auth/register', body });
    expect(received.at(-1)?.headers.cookie).toBe('hic-antiforgery=synthetic');
    received.length = 0;
    expect((await fetch(path)).status).toBe(403);
    expect((await fetch(path, { method: 'POST', headers: { ...headers, origin: 'https://attacker.example' }, body })).status).toBe(403);
    expect((await fetch(path, { method: 'POST', headers: { ...headers, 'x-hic-csrf': '' }, body })).status).toBe(403);
    expect((await fetch(path, { method: 'POST', headers, body: JSON.stringify({ token: 'bad', username: 'pilot', password: 'synthetic-password' }) })).status).toBe(400);
    expect((await fetch(path, { method: 'POST', headers, body: 'x'.repeat(8193) })).status).toBe(413);
    expect(received).toEqual([]);
  });

  it('propagates unavailable registration instead of treating it as success', async () => {
    mode = 'registration-disabled';
    const response = await fetch(`${origin}/api/auth/register`, {
      method: 'POST',
      headers: { origin, 'content-type': 'application/json', 'x-hic-csrf': 'token' },
      body: JSON.stringify({ token: 'A'.repeat(43) + '=', username: 'pilot', password: 'synthetic-password' }),
    });
    expect(response.status).toBe(503);
  });

  it('rejects registration passwords that cannot fit a login request', async () => {
    const response = await fetch(`${origin}/api/auth/register`, {
      method: 'POST',
      headers: { origin, 'content-type': 'application/json', 'x-hic-csrf': 'token' },
      body: JSON.stringify({ token: 'A'.repeat(43) + '=', username: 'pilot', password: '\u0001'.repeat(700) }),
    });
    expect(response.status).toBe(400);
    expect(received).toEqual([]);
  });

  it('keeps the existing GET endpoints working', async () => {
    for (const path of ['/api/health', '/api/tasks', '/api/plans', '/api/diagnostics/local', `/api/tasks/${created.id}`]) {
      expect((await fetch(`${origin}${path}`)).status).toBe(200);
      expect((await fetch(`${origin}${path}`, { headers: { origin } })).status).toBe(200);
    }
    expect(received.map(r => `${r.method} ${r.url}`)).toEqual(
      ['/health', '/health', '/tasks', '/tasks', '/plans', '/plans', '/diagnostics/local', '/diagnostics/local', `/tasks/${created.id}`, `/tasks/${created.id}`].map(p => `GET ${p}`));
  });

  it('only proxies personal tasks with user cookies and same-origin CSRF for creation', async () => {
    const cookie = 'hic-user-session=synthetic; hic-antiforgery=synthetic; unrelated=private';
    for (const path of ['/api/personal/tasks', `/api/personal/tasks/${created.id}`]) {
      expect((await fetch(`${origin}${path}`, { headers: { origin, cookie } })).status).toBe(200);
      expect(received.at(-1)?.headers.cookie).toBe('hic-user-session=synthetic; hic-antiforgery=synthetic');
    }
    const headers = { origin, cookie, 'content-type': 'application/json', 'x-hic-csrf': 'token' };
    expect((await fetch(`${origin}/api/personal/tasks`, {
      method: 'POST', headers, body: JSON.stringify({ title: 'Private', description: '' }),
    })).status).toBe(201);
    expect(JSON.parse(received.at(-1)!.body)).toEqual({ title: 'Private', description: '' });
    expect(received.at(-1)!.headers['x-hic-csrf']).toBe('token');
    received.length = 0;
    for (const [path, body, requestHeaders] of [
      ['/api/personal/tasks', { title: 'Private', description: '', ownerId: created.id }, headers],
      ['/api/personal/tasks', { title: 'Private', description: '' }, { ...headers, origin: 'https://attacker.example' }],
      ['/api/personal/tasks', { title: 'Private', description: '' }, { ...headers, 'x-hic-csrf': '' }],
      [`/api/personal/tasks/${created.id}`, { title: 'Private', description: '' }, headers],
    ] as const) {
      expect([400, 403]).toContain((await fetch(`${origin}${path}`, {
        method: 'POST', headers: requestHeaders, body: JSON.stringify(body),
      })).status);
    }
    expect(received).toEqual([]);
  });

  it('forwards a personal job only for an allowlisted provider and does not echo a rejected key', async () => {
    const cookie = 'hic-user-session=synthetic; hic-antiforgery=synthetic';
    const headers = { origin, cookie, 'content-type': 'application/json', 'x-hic-csrf': 'token' };
    const key = 'synthetic-provider-key';
    expect((await fetch(`${origin}/api/personal/providers`, { headers: { origin, cookie } })).status).toBe(200);
    expect(received.at(-1)?.url).toBe('/personal/providers');
    for (const providerId of ['groq', 'gemini', 'openrouter']) {
      expect((await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
        method: 'POST', headers, body: JSON.stringify({ providerId }),
      })).status).toBe(201);
      expect(JSON.parse(received.at(-1)!.body)).toEqual({ providerId });
      expect(received.at(-1)!.body).not.toContain(key);
    }
    received.length = 0;
    expect((await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: 'groq', apiKey: key }),
    })).status).toBe(201);
    expect(JSON.parse(received.at(-1)!.body)).toEqual({ providerId: 'groq', apiKey: key });
    received.length = 0;
    const shortKey = 'short-secret';
    const rejectedKey = await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: 'groq', apiKey: shortKey }),
    });
    expect(rejectedKey.status).toBe(400);
    const rejectedText = await rejectedKey.text();
    expect(rejectedText).not.toContain(shortKey);
    expect(rejectedText).not.toContain(key);
    const missing = await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: '' }),
    });
    expect(missing.status).toBe(400);
    expect(await missing.text()).toBe('Choose a provider before running.');
    const disabled = await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: 'disabled', apiKey: key }),
    });
    expect(disabled.status).toBe(400);
    const disabledText = await disabled.text();
    expect(disabledText).toBe('Choose a provider before running.');
    expect(disabledText).not.toContain(key);
    const rejected = await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: 'local-ollama', apiKey: key }),
    });
    expect(rejected.status).toBe(400);
    expect(await rejected.text()).not.toContain(key);
    expect((await fetch(`${origin}/api/personal/tasks/${created.id}/runs`, {
      method: 'POST', headers, body: JSON.stringify({ providerId: 'offline-mock', apiKey: key }),
    })).status).toBe(400);
    expect((await fetch(`${origin}/api/tasks/${created.id}/approve`, {
      method: 'POST', headers, body: '{}',
    })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('only proxies conversation reads and bounded title-only creation with session cookies and CSRF', async () => {
    const cookie = 'hic-user-session=synthetic; hic-antiforgery=synthetic; unrelated=private';
    const path = '/api/personal/conversations';
    for (const read of [path, `${path}/${created.id}`]) {
      const response = await fetch(`${origin}${read}`, { headers: { origin, cookie } });
      expect(response.status).toBe(200);
      expect(response.headers.get('cache-control')).toBe('no-store');
      expect(received.at(-1)?.url).toBe(read.slice(4));
      expect(received.at(-1)?.headers.cookie).toBe('hic-user-session=synthetic; hic-antiforgery=synthetic');
    }
    const headers = { origin, cookie, 'content-type': 'application/json', 'x-hic-csrf': 'token' };
    expect((await fetch(`${origin}${path}`, {
      method: 'POST', headers, body: JSON.stringify({ title: 'Private conversation' }),
    })).status).toBe(201);
    expect(received.at(-1)).toMatchObject({ method: 'POST', url: '/personal/conversations',
      body: '{"title":"Private conversation"}', headers: { origin, 'x-hic-csrf': 'token' } });
    received.length = 0;
    for (const body of [
      { title: '' }, { title: '  ' }, { title: 'a'.repeat(201) },
      { title: 'Private', description: '' }, { title: 'Private', ownerId: created.id },
      { title: 'Private', ownerUserId: created.id }, { title: 'Private', owner_user_id: created.id },
    ]) {
      expect([400, 413]).toContain((await fetch(`${origin}${path}`, {
        method: 'POST', headers, body: JSON.stringify(body),
      })).status);
    }
    expect((await fetch(`${origin}${path}`, {
      method: 'POST', headers, body: ' '.repeat(4096) + '{"title":"Private"}',
    })).status).toBe(413);
    for (const requestHeaders of [
      { ...headers, origin: 'https://attacker.example' }, { ...headers, 'x-hic-csrf': '' },
      { ...headers, authorization: '******' }, { ...headers, 'sec-fetch-site': 'cross-site' },
    ])
      expect((await fetch(`${origin}${path}`, { method: 'POST', headers: requestHeaders, body: '{"title":"Private"}' })).status).toBe(403);
    for (const [method, suffix] of [
      ['POST', `/${created.id}`], ['DELETE', ''], ['PATCH', ''], ['GET', '/bad'],
      ['GET', '/'], ['GET', '?ownerId=synthetic'], ['GET', `/${created.id}/messages`],
      ['POST', `/${created.id}/messages`], ['POST', `/${created.id}/execute`],
    ])
      expect((await fetch(`${origin}${path}${suffix}`, {
        method, headers, ...(method === 'GET' ? {} : { body: '{"title":"Private"}' }),
      })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('allows only GET reads and POST /api/tasks', async () => {
    const denied: [string, string][] = [
      ['PUT', '/api/tasks'], ['DELETE', '/api/tasks'], ['PATCH', '/api/tasks'], ['POST', '/api/plans'],
      ['POST', '/api/health'], ['POST', '/api/diagnostics/local'], ['POST', `/api/tasks/${created.id}`], ['POST', `/api/tasks/${created.id}/approve`],
      ['POST', `/api/tasks/${created.id}/retry`], ['POST', '/api/tasks/'], ['POST', '/api/tasks?x=1'],
      ['GET', '/api/tasks?x=1'], ['GET', '/api/diagnostics/local?x=1'], ['GET', `/api/tasks/${created.id}/approve`], ['GET', '/api/agents'],
    ];
    for (const [method, path] of denied) {
      const response = await fetch(`${origin}${path}`, { method, headers: { origin, 'content-type': 'application/json', 'x-hic-request': 'command-center' },
        body: method === 'GET' ? undefined : valid });
      expect(response.status, `${method} ${path}`).toBe(403);
    }
    expect(received).toEqual([]);
  });

  it('proxies the HIC cookie-session contract while forwarding only its cookies and CSRF header', async () => {
    const csrf = await fetch(`${origin}/api/auth/csrf`, { headers: { origin } });
    expect(csrf.status).toBe(200);
    expect(csrf.headers.get('set-cookie')).toContain('hic-antiforgery=synthetic');
    const login = await fetch(`${origin}/api/auth/login`, {
      method: 'POST',
      headers: {
        origin, 'content-type': 'application/json', 'x-hic-csrf': 'synthetic-csrf-token',
        cookie: 'hic-antiforgery=synthetic; unrelated=private', 'x-forwarded-proto': 'https',
      },
      body: JSON.stringify({ identifier: 'alice@example.test', password: 'synthetic-password' }),
    });
    expect(login.status).toBe(200);
    expect(login.headers.get('set-cookie')).toContain('hic-user-session=synthetic');
    expect(JSON.parse(received[1].body)).toEqual({ identifier: 'alice@example.test', password: 'synthetic-password' });
    expect(received[1].headers.origin).toBe(origin);
    expect(received[1].headers['x-forwarded-proto']).toBe('http');
    expect(received[1].headers['x-hic-csrf']).toBe('synthetic-csrf-token');
    expect(received[1].headers.cookie).toBe('hic-antiforgery=synthetic');
    for (const name of ['authorization', 'proxy-authorization', 'x-forwarded-for', 'unrelated']) {
      expect(received[1].headers[name], name).toBeUndefined();
    }

    expect((await fetch(`${origin}/api/account/me`, {
      headers: { origin, cookie: 'hic-user-session=synthetic; unrelated=private' },
    })).status).toBe(200);
    expect(received[2].headers.cookie).toBe('hic-user-session=synthetic');

    const logout = await fetch(`${origin}/api/auth/logout`, {
      method: 'POST',
      headers: {
        origin, 'x-hic-csrf': 'synthetic-csrf-token',
        cookie: 'hic-user-session=synthetic; hic-antiforgery=synthetic; unrelated=private',
      },
    });
    expect(logout.status).toBe(204);
    expect(logout.headers.get('set-cookie')).toContain('Max-Age=0');
    expect(received[3].headers.cookie).toBe('hic-user-session=synthetic; hic-antiforgery=synthetic');
    expect(received.map(item => `${item.method} ${item.url}`)).toEqual([
      'GET /auth/csrf', 'POST /auth/login', 'GET /account/me', 'POST /auth/logout',
    ]);
  });

  it('rejects login/logout requests without same-origin CSRF proof and unknown auth paths', async () => {
    const headers = { origin, 'content-type': 'application/json', 'x-hic-csrf': 'synthetic-csrf-token' };
    expect((await fetch(`${origin}/api/auth/login`, {
      method: 'POST', headers: { ...headers, origin: 'https://attacker.example' },
      body: JSON.stringify({ identifier: 'alice', password: 'password' }),
    })).status).toBe(403);
    expect((await fetch(`${origin}/api/auth/login`, {
      method: 'POST', headers: { origin, 'content-type': 'application/json' },
      body: JSON.stringify({ identifier: 'alice', password: 'password' }),
    })).status).toBe(403);
    expect((await fetch(`${origin}/api/auth/other`, { headers: { origin } })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('only forwards bounded password recovery POSTs with origin, CSRF, and allowed cookies', async () => {
    const headers = { origin, 'content-type': 'application/json', 'x-hic-csrf': 'synthetic-csrf-token',
      cookie: 'hic-antiforgery=synthetic; unrelated=private' };
    const token = 'A'.repeat(43) + '=';
    const cases = [
      ['/api/auth/password/forgot', { identifier: 'alice@example.test' }],
      ['/api/auth/password/reset', { token, newPassword: 'a-valid-synthetic-password' }],
    ] as const;
    for (const [path, body] of cases) {
      expect((await fetch(`${origin}${path}`, { method: 'POST', headers, body: JSON.stringify(body) })).status).toBe(201);
      const request = received.at(-1)!;
      expect(request.url).toBe(path.slice(4));
      expect(JSON.parse(request.body)).toEqual(body);
      expect(request.headers.cookie).toBe('hic-antiforgery=synthetic');
      expect(request.headers['x-hic-csrf']).toBe('synthetic-csrf-token');
      expect(request.headers.authorization).toBeUndefined();
    }
    received.length = 0;
    const denied = [
      ['/api/auth/password/forgot', { identifier: 'alice', extra: 'unexpected' }, headers],
      ['/api/auth/password/reset', { token: 'bad', newPassword: 'a-valid-synthetic-password' }, headers],
      ['/api/auth/password/reset', { token, newPassword: 'short' }, headers],
      ['/api/auth/password/forgot', { identifier: 'alice' }, { ...headers, origin: 'https://attacker.example' }],
      ['/api/auth/password/forgot', { identifier: 'alice' }, { ...headers, 'x-hic-csrf': '' }],
    ] as const;
    for (const [path, body, requestHeaders] of denied) {
      const response = await fetch(`${origin}${path}`, { method: 'POST', headers: requestHeaders, body: JSON.stringify(body) });
      expect([400, 403]).toContain(response.status);
    }
    expect((await fetch(`${origin}/api/auth/password/forgot`, { headers: { origin } })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('proxies only the authenticated local runner allowlist and never forwards unrelated headers', async () => {
    const token = 'Bearer ' + 'S'.repeat(44);
    const session = await fetch(`${origin}/api/local-runner/session`, {
      method: 'POST',
      headers: { origin, 'content-type': 'application/json', 'x-hic-request': 'local-runner' },
      body: JSON.stringify({ bootstrapToken: 'R'.repeat(43) + '=' }),
    });
    expect(session.status).toBe(201);
    expect((await fetch(`${origin}/api/local-runner/capabilities`, {
      headers: { 'sec-fetch-site': 'same-origin', 'x-hic-request': 'local-runner', authorization: token, cookie: 'private=1' },
    })).status).toBe(200);
    const digest = 'a'.repeat(64);
    const approval = await fetch(`${origin}/api/local-runner/tasks/${created.id}/approve`, {
      method: 'POST',
      headers: { origin, 'content-type': 'application/json', 'x-hic-request': 'local-runner',
        authorization: token, cookie: 'private=1' },
      body: JSON.stringify({ intentDigestSha256: digest }),
    });
    expect(approval.status).toBe(201);

    const forwarded = received.slice(-3);
    expect(forwarded.map(item => `${item.method} ${item.url}`)).toEqual([
      'POST /local-runner/session',
      'GET /local-runner/capabilities',
      `POST /local-runner/tasks/${created.id}/approve`,
    ]);
    expect(JSON.parse(forwarded[0].body)).toEqual({ bootstrapToken: 'R'.repeat(43) + '=' });
    expect(forwarded[0].headers.authorization).toBeUndefined();
    expect(forwarded[1].headers.authorization).toBe(token);
    expect(forwarded[2].headers.authorization).toBe(token);
    for (const request of forwarded) expect(request.headers.cookie).toBeUndefined();

    const before = received.length;
    for (const [method, path, headers, body] of [
      ['POST', `/api/local-runner/tasks/${created.id}/approve`, { authorization: token }, JSON.stringify({ intentDigestSha256: digest, action: 'shell.run' })],
      ['POST', `/api/local-runner/runs/${created.id}/execute`, { authorization: token, 'content-type': 'application/json' }, JSON.stringify({ command: 'whoami' })],
      ['GET', `/api/local-runner/runs/${created.id}`, {}, undefined],
      ['POST', '/api/local-runner/tasks/../approve', { authorization: token }, '{}'],
    ] as [string, string, Record<string, string>, string | undefined][]) {
      const response = await fetch(`${origin}${path}`, {
        method, headers: { origin, 'x-hic-request': 'local-runner', ...headers },
        body: method === 'GET' ? undefined : body ?? '',
      });
      expect(response.status).toBeGreaterThanOrEqual(400);
    }
    expect(received).toHaveLength(before);

    const missingOrigin = await fetch(`${origin}/api/local-runner/capabilities`, {
      headers: { 'x-hic-request': 'local-runner', authorization: token },
    });
    expect(missingOrigin.status).toBe(403);
    expect(received).toHaveLength(before);
  });

  it('forwards one validated POST with a re-serialized body and no client credentials', async () => {
    const response = await post(JSON.stringify({ description: 'Exact\n  request text  ', title: 'Title' }),
      { cookie: 'session=private', 'x-forwarded-for': '10.0.0.1', 'content-type': 'application/json; charset=utf-8' });
    expect(response.status).toBe(201);
    expect(await response.json()).toEqual(created);
    expect(response.headers.get('access-control-allow-origin')).toBeNull();
    expect(received).toHaveLength(1);
    const [forwarded] = received;
    expect(forwarded.method).toBe('POST');
    expect(forwarded.url).toBe('/tasks');
    expect(JSON.parse(forwarded.body)).toEqual({ title: 'Title', description: 'Exact\n  request text  ' });
    expect(forwarded.headers['content-type']).toBe('application/json; charset=utf-8');
    for (const name of ['cookie', 'authorization', 'origin', 'referer', 'x-hic-request', 'x-forwarded-for']) {
      expect(forwarded.headers[name], name).toBeUndefined();
    }
  });

  it('rejects unexpected origins, cross-site requests and missing CSRF headers', async () => {
    const cases: Record<string, string>[] = [
      { origin: 'https://attacker.example' },
      { origin: 'http://localhost:5173' },
      { origin: 'null' },
      { 'sec-fetch-site': 'cross-site' },
      { 'sec-fetch-site': 'same-site' },
      { 'x-hic-request': 'other' },
    ];
    for (const headers of cases) {
      const response = await post(valid, headers);
      expect(response.status, JSON.stringify(headers)).toBe(403);
      expect(response.headers.get('access-control-allow-origin')).toBeNull();
    }
    const withoutOrigin = await fetch(`${origin}/api/tasks`, { method: 'POST', body: valid,
      headers: { 'content-type': 'application/json', 'x-hic-request': 'command-center' } });
    expect(withoutOrigin.status).toBe(403);
    const withoutHeader = await fetch(`${origin}/api/tasks`, { method: 'POST', body: valid,
      headers: { 'content-type': 'application/json', origin } });
    expect(withoutHeader.status).toBe(403);
    expect((await fetch(`${origin}/api/tasks`, { headers: { origin: 'https://attacker.example' } })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('rejects requests whose Host header is not the loopback dashboard (DNS rebinding)', async () => {
    const status = await new Promise<number>((resolve, reject) => {
      http.get({ hostname: '127.0.0.1', port: proxyPort, path: '/api/tasks', headers: { host: 'attacker.example' } },
        res => { res.resume(); resolve(res.statusCode ?? 0); }).on('error', reject);
    });
    expect(status).toBe(403);
    expect(received).toEqual([]);
  });

  it('rejects authorization headers', async () => {
    expect((await post(valid, { authorization: 'Bearer synthetic' })).status).toBe(403);
    expect((await post(valid, { 'proxy-authorization': 'Basic synthetic' })).status).toBe(403);
    expect(received).toEqual([]);
  });

  it('rejects non-JSON, invalid, and oversized bodies without echoing input', async () => {
    const responses = [
      [await post(valid, { 'content-type': 'text/plain' }), 415],
      [await post(valid, { 'content-type': 'application/x-www-form-urlencoded' }), 415],
      [await post(valid, { 'content-type': 'application/json; charset=latin1' }), 415],
      [await post(`{"title":"x","description":"${SECRET_MARKER}"`), 400],
      [await post(JSON.stringify([SECRET_MARKER])), 400],
      [await post(JSON.stringify({ title: 'x', description: SECRET_MARKER, status: 'Approved' })), 400],
      [await post(JSON.stringify({ title: '   ', description: SECRET_MARKER })), 400],
      [await post(JSON.stringify({ title: 'x', description: ' ' })), 400],
      [await post(JSON.stringify({ title: 'x'.repeat(201), description: SECRET_MARKER })), 400],
      [await post(JSON.stringify({ title: 'x', description: `${SECRET_MARKER}${'y'.repeat(DESCRIPTION_MAX_LENGTH)}` })), 400],
      [await post(JSON.stringify({ title: 'x', description: SECRET_MARKER + 'z'.repeat(MAX_REQUEST_BYTES) })), 413],
    ] as const;
    for (const [response, status] of responses) {
      expect(response.status).toBe(status);
      expect(response.headers.get('x-hic-proxy-error')).toBe('rejected');
      expect(await response.text()).not.toContain(SECRET_MARKER);
    }
    expect(received).toEqual([]);
  });

  it('passes through Control Plane errors and malformed responses for the client to handle', async () => {
    mode = 'error';
    const failed = await post(valid);
    expect(failed.status).toBe(500);
    expect(failed.headers.get('x-hic-proxy-error')).toBeNull();
    mode = 'malformed';
    const malformed = await post(valid);
    expect(malformed.status).toBe(201);
    expect(await malformed.text()).toBe('{not json');
  });

  it('reports upstream timeouts and interrupted connections as uncertain outcomes', async () => {
    mode = 'hang';
    const timedOut = await post(valid);
    expect(timedOut.status).toBe(504);
    expect(timedOut.headers.get('x-hic-proxy-error')).toBe('timeout');
    mode = 'reset';
    const reset = await post(valid);
    expect(reset.status).toBe(502);
    expect(reset.headers.get('x-hic-proxy-error')).toBe('interrupted');
    expect(await reset.text()).not.toContain(SECRET_MARKER);
  });

  it('reports an unreachable Control Plane as not delivered', async () => {
    const closed = http.createServer();
    const port = await listen(closed);
    await close(closed);
    const proxy = await startProxy(`http://127.0.0.1:${port}`);
    try {
      const response = await fetch(`${proxy.origin}/api/tasks`, { method: 'POST', body: valid,
        headers: { 'content-type': 'application/json', origin: proxy.origin, 'x-hic-request': 'command-center' } });
      expect(response.status).toBe(502);
      expect(response.headers.get('x-hic-proxy-error')).toBe('unreachable');
      expect((await fetch(`${proxy.origin}/api/health`)).headers.get('x-hic-proxy-error')).toBe('unreachable');
    } finally {
      await proxy.vite.close();
    }
  });

  it('rejects non-loopback, credentials, paths, and TLS targets', () => {
    for (const target of ['http://localhost:8080', 'http://192.168.1.1:8080', 'http://user:pass@127.0.0.1:8080', 'http://127.0.0.1:8080/x', 'https://127.0.0.1']) {
      expect(() => apiTarget(target)).toThrow();
    }
  });

  it('does not grant cross-origin access', async () => {
    const response = await fetch(`${origin}/api/health`, { headers: { origin: 'https://attacker.example' } });
    expect(response.headers.get('access-control-allow-origin')).toBeNull();
    const preflight = await fetch(`${origin}/api/tasks`, { method: 'OPTIONS', headers: {
      origin: 'https://attacker.example', 'access-control-request-method': 'POST', 'access-control-request-headers': 'content-type,x-hic-request' } });
    expect(preflight.headers.get('access-control-allow-origin')).toBeNull();
    expect(preflight.headers.get('access-control-allow-headers')).toBeNull();
  });
});
