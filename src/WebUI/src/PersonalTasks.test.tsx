import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import App from './App';

const user = { id: '01234567-89ab-cdef-0123-456789abcdef', email: 'alex@example.test', username: 'alex' };
const task = { id: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee', title: 'Private draft', description: 'Private details', createdAtUtc: '2026-11-30T12:00:00Z' };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

it('creates, lists and opens an account task without calling the shared preview API', async () => {
  let created = false;
  const fetchMock = vi.fn(async (input: string | URL | Request, options?: RequestInit) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/auth/csrf') return Response.json({ requestToken: 'csrf-token' });
    if (url === '/api/personal/tasks' && options?.method === 'POST') {
      expect(options.credentials).toBe('include');
      expect(options.headers).toMatchObject({ 'X-HIC-CSRF': 'csrf-token' });
      expect(JSON.parse(String(options.body))).toEqual({ title: 'Private draft', description: 'Private details' });
      created = true;
      return Response.json(task, { status: 201 });
    }
    if (url === '/api/personal/tasks') return Response.json(created ? [task] : []);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === '/api/personal/providers') return Response.json([]);
    if (url === `/api/personal/tasks/${task.id}/runs`) return Response.json([]);
    throw new Error(`Unexpected request: ${url}`);
  });
  vi.stubGlobal('fetch', fetchMock);
  render(<App />);
  await screen.findByText('No personal tasks yet.');
  fireEvent.change(screen.getByLabelText('Task title'), { target: { value: 'Private draft' } });
  fireEvent.change(screen.getByLabelText('Task description'), { target: { value: 'Private details' } });
  fireEvent.click(screen.getByRole('button', { name: 'Create personal draft' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  expect(await screen.findByText('Private details')).toBeInTheDocument();
  expect(fetchMock.mock.calls.some(([url]) => String(url) === '/api/tasks')).toBe(false);
});

it('clears task content and returns to sign in on an expired personal request', async () => {
  let expired = false;
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/personal/tasks') return expired ? new Response('', { status: 401 }) : Response.json([task]);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  expect(await screen.findByRole('button', { name: 'Private draft' })).toBeInTheDocument();
  expired = true;
  fireEvent.click(screen.getByRole('button', { name: 'Refresh personal tasks' }));
  await waitFor(() => expect(screen.getByRole('heading', { name: 'Sign in to HIC' })).toBeInTheDocument());
  expect(screen.queryByText('Private draft')).not.toBeInTheDocument();
});

it('shows each run in the personal task history', async () => {
  const runs = [
    { id: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', taskId: task.id, providerId: 'groq', status: 'Completed',
      output: 'Recent result', errorCode: null, createdAtUtc: task.createdAtUtc, completedAtUtc: task.createdAtUtc },
    { id: 'cccccccc-cccc-cccc-cccc-cccccccccccc', taskId: task.id, providerId: 'gemini', status: 'Failed',
      output: null, errorCode: 'provider-request-failed', createdAtUtc: task.createdAtUtc, completedAtUtc: task.createdAtUtc },
  ];
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/personal/tasks') return Response.json([task]);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === '/api/personal/providers') return Response.json([]);
    if (url === `/api/personal/tasks/${task.id}/runs`) return Response.json(runs);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  expect(await screen.findByText('Completed · groq')).toBeInTheDocument();
  expect(screen.getByText('Failed · gemini')).toBeInTheDocument();
  expect(screen.getByText('Recent result')).toBeInTheDocument();
  expect(screen.getByText('provider-request-failed')).toBeInTheDocument();
});

it('does not present an unavailable run history as an empty history', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/personal/tasks') return Response.json([task]);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === '/api/personal/providers') return Response.json([]);
    if (url === `/api/personal/tasks/${task.id}/runs`) return new Response('', { status: 503 });
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  expect(await screen.findByText('Run history is unavailable.')).toBeInTheDocument();
  expect(screen.queryByText('Not run yet')).not.toBeInTheDocument();
});

it('waits for run history before allowing a new run and supports refreshing it', async () => {
  let resolveHistory!: (response: Response) => void;
  const history = new Promise<Response>(resolve => { resolveHistory = resolve; });
  let reads = 0;
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/personal/tasks') return Response.json([task]);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === '/api/personal/providers') return Response.json([
      { id: 'groq', displayName: 'Groq', availability: 'hosted-free', selectable: true, requiresKey: true, defaultModel: null, endpointHost: null, limitNote: 'Free tier.' },
    ]);
    if (url === `/api/personal/tasks/${task.id}/runs`) {
      reads++;
      return reads === 1 ? history : Response.json([]);
    }
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  fireEvent.change(await screen.findByLabelText('Provider'), { target: { value: 'groq' } });
  expect(screen.getByRole('button', { name: 'Run with selected provider' })).toBeDisabled();
  resolveHistory(Response.json([]));
  await waitFor(() => expect(screen.getByRole('button', { name: 'Run with selected provider' })).toBeEnabled());
  fireEvent.click(screen.getByRole('button', { name: 'Refresh run history' }));
  await waitFor(() => expect(reads).toBe(2));
});

it('does not display a delayed run under a different task', async () => {
  const other = { ...task, id: 'dddddddd-dddd-dddd-dddd-dddddddddddd', title: 'Other draft' };
  let resolveRun!: (response: Response) => void;
  const pendingRun = new Promise<Response>(resolve => { resolveRun = resolve; });
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request, options?: RequestInit) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/auth/csrf') return Response.json({ requestToken: 'csrf-token' });
    if (url === '/api/personal/tasks') return Response.json([task, other]);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === `/api/personal/tasks/${other.id}`) return Response.json(other);
    if (url === '/api/personal/providers') return Response.json([
      { id: 'groq', displayName: 'Groq', availability: 'hosted-free', selectable: true, requiresKey: true, defaultModel: null, endpointHost: null, limitNote: 'Free tier.' },
    ]);
    if (url === `/api/personal/tasks/${task.id}/runs` && options?.method === 'POST') return pendingRun;
    if (url.endsWith('/runs')) return Response.json([]);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  fireEvent.change(await screen.findByLabelText('Provider'), { target: { value: 'groq' } });
  await screen.findByText('Not run yet');
  fireEvent.click(screen.getByRole('button', { name: 'Run with selected provider' }));
  fireEvent.click(screen.getByRole('button', { name: 'Other draft' }));
  await screen.findByRole('heading', { name: 'Other draft' });
  resolveRun(Response.json({
    id: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', taskId: task.id, providerId: 'groq', status: 'Completed',
    output: 'First task output', errorCode: null, createdAtUtc: task.createdAtUtc, completedAtUtc: task.createdAtUtc,
  }, { status: 201 }));
  await waitFor(() => expect(screen.queryByRole('button', { name: 'Running…' })).not.toBeInTheDocument());
  expect(screen.queryByText('First task output')).not.toBeInTheDocument();
});

it('clears an idle workspace when session verification detects revocation on focus', async () => {
  let revoked = false;
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json(revoked
      ? { authenticated: false, user: null } : { authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/personal/tasks') return Response.json([task]);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  await screen.findByRole('button', { name: 'Private draft' });
  revoked = true;
  fireEvent.focus(window);
  expect(await screen.findByRole('heading', { name: 'Sign in to HIC' })).toBeInTheDocument();
  expect(screen.queryByText('Private draft')).not.toBeInTheDocument();
});

it('blocks repeat creation after an uncertain result until the list is refreshed', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request, options?: RequestInit) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/auth/csrf') return Response.json({ requestToken: 'csrf-token' });
    if (url === '/api/personal/tasks' && options?.method === 'POST') throw new TypeError('connection interrupted');
    if (url === '/api/personal/tasks') return Response.json([]);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  await screen.findByText('No personal tasks yet.');
  fireEvent.change(screen.getByLabelText('Task title'), { target: { value: 'Draft' } });
  fireEvent.click(screen.getByRole('button', { name: 'Create personal draft' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('could not be confirmed');
  expect(screen.getByRole('button', { name: 'Create personal draft' })).toBeDisabled();
  fireEvent.click(screen.getByRole('button', { name: 'Refresh personal tasks' }));
  await waitFor(() => expect(screen.getByRole('button', { name: 'Create personal draft' })).toBeEnabled());
});

it('runs only after an explicit hosted choice and keeps phase 2 providers disabled', async () => {
  let quotaExceeded = false;
  const providers = [
    { id: 'groq', displayName: 'Groq', availability: 'hosted-free', selectable: true, requiresKey: true, defaultModel: 'openai/gpt-oss-20b', endpointHost: 'api.groq.com', limitNote: 'Free hosted quota is on the provider account page.' },
    { id: 'gemini', displayName: 'Google Gemini API', availability: 'hosted-free', selectable: true, requiresKey: true, defaultModel: 'gemini-3.5-flash-lite', endpointHost: 'generativelanguage.googleapis.com', limitNote: 'Free tier.' },
    { id: 'openrouter', displayName: 'OpenRouter free router', availability: 'hosted-free', selectable: true, requiresKey: true, defaultModel: 'openrouter/free', endpointHost: 'openrouter.ai', limitNote: 'Free route.' },
    { id: 'offline-mock', displayName: 'Offline verification', availability: 'offline-verification', selectable: true, requiresKey: false, defaultModel: null, endpointHost: null, limitNote: 'Tests only.' },
    { id: 'local-ollama', displayName: 'Ollama (local)', availability: 'reserved-local', selectable: false, requiresKey: false, defaultModel: null, endpointHost: null, limitNote: 'Phase 2.' },
  ];
  const run = {
    id: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', taskId: task.id, providerId: 'groq', status: 'Executing',
    output: null, errorCode: null, createdAtUtc: task.createdAtUtc, completedAtUtc: null,
  };
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request, options?: RequestInit) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: true, user });
    if (url === '/api/account/me') return Response.json(user);
    if (url === '/api/personal/conversations') return Response.json([]);
    if (url === '/api/auth/csrf') return Response.json({ requestToken: 'csrf-token' });
    if (url === '/api/personal/tasks') return Response.json([task]);
    if (url === `/api/personal/tasks/${task.id}`) return Response.json(task);
    if (url === '/api/personal/providers') return Response.json(providers);
    if (url === `/api/personal/tasks/${task.id}/runs` && options?.method === 'POST') {
      const body = JSON.parse(String(options.body));
      expect(options.headers).toMatchObject({ 'X-HIC-CSRF': 'csrf-token' });
      if (body.apiKey) {
        expect(body).toEqual({ providerId: 'groq', apiKey: 'synthetic-provider-key' });
        return Response.json({ ...run, status: 'Completed', output: 'user-key-result', completedAtUtc: task.createdAtUtc }, { status: 201 });
      }
      expect(body).toEqual({ providerId: 'groq' });
      if (quotaExceeded) return Response.json({ error: 'provider-quota-exceeded' }, { status: 429 });
      return Response.json(run, { status: 201 });
    }
    if (url === `/api/personal/tasks/${task.id}/runs`) return Response.json([]);
    throw new Error(`Unexpected request: ${url}`);
  }));
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Private draft' }));
  const provider = await screen.findByLabelText('Provider');
  expect(provider).toHaveValue('');
  for (const name of ['Groq', 'Google Gemini API', 'OpenRouter free router'])
    expect(screen.getByRole('option', { name })).toBeEnabled();
  expect(screen.getByRole('option', { name: 'Ollama (local) — phase 2' })).toBeDisabled();
  expect(screen.queryByRole('option', { name: 'Offline verification' })).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Run with selected provider' })).toBeDisabled();
  fireEvent.change(provider, { target: { value: 'groq' } });
  const keyField = screen.getByLabelText('Provider key');
  expect(keyField).toHaveAttribute('type', 'password');
  expect(keyField).toHaveAttribute('autocomplete', 'off');
  fireEvent.click(screen.getByRole('button', { name: 'Run with selected provider' }));
  expect(await screen.findByText('Executing · groq')).toBeInTheDocument();
  fireEvent.change(screen.getByLabelText('Provider key'), { target: { value: 'synthetic-provider-key' } });
  fireEvent.click(screen.getByRole('button', { name: 'Run with selected provider' }));
  expect(await screen.findByText('user-key-result')).toBeInTheDocument();
  expect(screen.getByLabelText('Provider key')).toHaveValue('');
  quotaExceeded = true;
  fireEvent.click(screen.getByRole('button', { name: 'Run with selected provider' }));
  expect(await screen.findByRole('alert')).toHaveTextContent(
    'The daily shared provider limit for this account has been reached. Try again after midnight UTC or use your own provider key.',
  );
});
