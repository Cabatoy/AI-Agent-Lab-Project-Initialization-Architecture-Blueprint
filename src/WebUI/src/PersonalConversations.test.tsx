import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import App from './App';

const user = { id: '01234567-89ab-cdef-0123-456789abcdef', email: 'alex@example.test', username: 'alex' };
const otherUser = { id: '11111111-2222-3333-4444-555555555555', email: 'blair@example.test', username: 'blair' };
const first = { id: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee', title: 'First private conversation', createdAtUtc: '2026-11-30T12:00:00Z' };
const second = { id: 'bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee', title: 'Second private conversation', createdAtUtc: '2026-11-30T12:01:00Z' };
const deferred = () => {
  let resolve!: (value: Response) => void;
  const promise = new Promise<Response>(done => { resolve = done; });
  return { promise, resolve };
};
let current: typeof user | null;
let conversationRequest: (url: string, options?: RequestInit) => Promise<Response>;
let fetchMock: ReturnType<typeof vi.fn>;

beforeEach(() => {
  current = user;
  window.localStorage.clear();
  conversationRequest = async () => Response.json([]);
  fetchMock = vi.fn(async (input: string | URL | Request, options?: RequestInit) => {
    const url = String(input);
    if (url === '/api/auth/session') return Response.json({ authenticated: !!current, user: current });
    if (url === '/api/account/me') return Response.json(current);
    if (url === '/api/auth/csrf') return Response.json({ requestToken: 'csrf' });
    if (url === '/api/auth/logout') return new Response(null, { status: 204 });
    if (url === '/api/auth/login') return Response.json({ authenticated: true, user: current });
    if (url === '/api/personal/tasks') return Response.json([]);
    if (url.startsWith('/api/personal/conversations')) return conversationRequest(url, options);
    throw new Error(`Unexpected request: ${url}`);
  });
  vi.stubGlobal('fetch', fetchMock);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); window.localStorage.clear(); });

it('sends a private note and reads it again after reopening the conversation', async () => {
  const message = { id: 'cccccccc-bbbb-cccc-dddd-eeeeeeeeeeee', text: 'My private note', createdAtUtc: '2026-11-30T12:02:00Z' };
  let messages: typeof message[] = [];
  conversationRequest = async (url, options) => {
    if (url.endsWith('/messages')) {
      if (options?.method === 'POST') {
        expect(JSON.parse(String(options.body))).toEqual({ text: message.text });
        messages = [message];
        return Response.json(message, { status: 201 });
      }
      return Response.json(messages);
    }
    return Response.json(url.endsWith(first.id) ? first : [first]);
  };
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: first.title }, { timeout: 5000 }));
  await screen.findByText('No messages yet.');
  fireEvent.change(screen.getByLabelText('Message'), { target: { value: message.text } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
  await screen.findByText(message.text);
  fireEvent.click(screen.getByRole('button', { name: 'Close conversation' }));
  fireEvent.click(screen.getByRole('button', { name: first.title }));
  expect(await screen.findByText(message.text)).toBeInTheDocument();
});

it('prevents editing the draft while its submission is in flight', async () => {
  const pending = deferred();
  conversationRequest = async (url, options) => {
    if (url.endsWith('/messages')) return options?.method === 'POST' ? pending.promise : Response.json([]);
    return Response.json(url.endsWith(first.id) ? first : [first]);
  };
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: first.title }, { timeout: 5000 }));
  await screen.findByText('No messages yet.');
  fireEvent.change(screen.getByLabelText('Message'), { target: { value: 'First note' } });
  fireEvent.click(screen.getByRole('button', { name: 'Send message' }));
  await waitFor(() => expect(screen.getByLabelText('Message')).toBeDisabled());
  await act(async () => { pending.resolve(Response.json({ id: first.id, text: 'First note', createdAtUtc: first.createdAtUtc }, { status: 201 })); });
  await screen.findByText('First note');
});

it('creates, lists and opens an account conversation without calling preview APIs', async () => {
  let created = false;
  conversationRequest = async (url, options) => {
    if (url.endsWith('/messages')) return Response.json([]);
    if (options?.method === 'POST') {
      expect(JSON.parse(String(options.body))).toEqual({ title: first.title });
      created = true;
      return Response.json(first, { status: 201 });
    }
    return Response.json(url.endsWith(first.id) ? first : created ? [first] : []);
  };
  render(<App />);
  await screen.findByText('No personal conversations yet.');
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: first.title } });
  fireEvent.click(screen.getByRole('button', { name: 'Create conversation' }));
  fireEvent.click(await screen.findByRole('button', { name: first.title }));
  expect(await screen.findByRole('heading', { name: first.title })).toBeInTheDocument();
  expect(await screen.findByText('No messages yet.')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'Close conversation' }));
  expect(screen.queryByRole('heading', { name: first.title })).not.toBeInTheDocument();
  expect(screen.getByLabelText('Conversation title')).toHaveValue('');
  expect(fetchMock.mock.calls.some(([url]) => /\/api\/(?:tasks|plans)|execute/.test(String(url)))).toBe(false);
  expect(window.localStorage.length).toBe(0);
  expect(window.sessionStorage.length).toBe(0);
});

it('ignores a stale detail response and a response arriving after detail is closed', async () => {
  const pending = deferred();
  conversationRequest = async url => url.endsWith(first.id) ? pending.promise
    : Response.json(url.endsWith(second.id) ? second : [first, second]);
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: first.title }));
  fireEvent.click(screen.getByRole('button', { name: second.title }));
  await screen.findByRole('heading', { name: second.title });
  fireEvent.click(screen.getByRole('button', { name: 'Close conversation' }));
  await act(async () => { pending.resolve(Response.json(first)); });
  expect(screen.queryByRole('heading', { name: first.title })).not.toBeInTheDocument();
  expect(screen.queryByRole('heading', { name: second.title })).not.toBeInTheDocument();
});

it('ignores an older list response after create refresh has completed', async () => {
  const initial = deferred();
  let reads = 0;
  conversationRequest = async (_url, options) => options?.method === 'POST'
    ? Response.json(first, { status: 201 }) : ++reads === 1 ? initial.promise : Response.json([first]);
  render(<App />);
  await screen.findByLabelText('Conversation title');
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: first.title } });
  fireEvent.click(screen.getByRole('button', { name: 'Create conversation' }));
  await screen.findByRole('button', { name: first.title });
  await act(async () => { initial.resolve(Response.json([])); });
  expect(screen.getByRole('button', { name: first.title })).toBeInTheDocument();
});

it('blocks repeat submission after uncertain creation until a successful refresh', async () => {
  let reads = 0;
  let writes = 0;
  conversationRequest = async (_url, options) => {
    if (options?.method === 'POST') { writes++; throw new TypeError('interrupted'); }
    return ++reads === 2 ? new Response('', { status: 503 }) : Response.json([]);
  };
  render(<App />);
  await screen.findByText('No personal conversations yet.');
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: 'Unconfirmed' } });
  const create = screen.getByRole('button', { name: 'Create conversation' });
  fireEvent.click(create);
  fireEvent.click(create);
  expect(await screen.findByRole('alert')).toHaveTextContent('could not be confirmed');
  expect(create).toBeDisabled();
  expect(writes).toBe(1);
  fireEvent.click(screen.getByRole('button', { name: 'Refresh conversations' }));
  await screen.findByRole('alert');
  expect(create).toBeDisabled();
  await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh conversations' })).toBeEnabled());
  fireEvent.click(screen.getByRole('button', { name: 'Refresh conversations' }));
  await waitFor(() => expect(create).toBeEnabled());
});

it('does not let a list started before an uncertain create unlock duplicate submission', async () => {
  const initial = deferred();
  let reads = 0;
  conversationRequest = async (_url, options) => {
    if (options?.method === 'POST') throw new TypeError('interrupted');
    return ++reads === 1 ? initial.promise : Response.json([first]);
  };
  render(<App />);
  await screen.findByLabelText('Conversation title');
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: first.title } });
  fireEvent.click(screen.getByRole('button', { name: 'Create conversation' }));
  await screen.findByRole('alert');
  await act(async () => { initial.resolve(Response.json([])); });
  expect(screen.getByRole('button', { name: 'Create conversation' })).toBeDisabled();
  expect(screen.getByRole('button', { name: 'Refresh conversations' })).toBeEnabled();
  fireEvent.click(screen.getByRole('button', { name: 'Refresh conversations' }));
  await screen.findByRole('button', { name: first.title });
  expect(screen.getByRole('button', { name: 'Create conversation' })).toBeEnabled();
});

it.each(['list', 'detail', 'create'])('clears private state on an expired %s request', async operation => {
  let expired = false;
  conversationRequest = async (url, options) => expired ? new Response('', { status: 401 })
    : Response.json(url.endsWith(first.id) || options?.method === 'POST' ? first : [first]);
  render(<App />);
  await screen.findByRole('button', { name: first.title });
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: 'Unsaved private title' } });
  expired = true;
  fireEvent.click(screen.getByRole('button', { name: operation === 'list' ? 'Refresh conversations' : operation === 'detail' ? first.title : 'Create conversation' }));
  await screen.findByRole('heading', { name: 'Sign in to HIC' });
  expect(screen.queryByText(first.title)).not.toBeInTheDocument();
  expect(screen.queryByLabelText('Conversation title')).not.toBeInTheDocument();
});

it.each(['logout', 'focus', 'preview'])('does not restore content after %s unmounts the account workspace', async operation => {
  const pending = deferred();
  conversationRequest = async url => url.endsWith(first.id) ? pending.promise : Response.json([first]);
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: first.title }));
  if (operation === 'focus') { current = null; fireEvent.focus(window); }
  else fireEvent.click(screen.getByRole('button', { name: operation === 'logout' ? 'Sign out' : 'Open developer preview' }));
  await waitFor(() => expect(screen.queryByLabelText('Conversation title')).not.toBeInTheDocument());
  await act(async () => { pending.resolve(Response.json(first)); });
  expect(screen.queryByText(first.title)).not.toBeInTheDocument();
});

it('isolates a new account from a pending create and old unsaved input', async () => {
  const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {});
  const pending = deferred();
  conversationRequest = async (_url, options) => options?.method === 'POST' ? pending.promise : Response.json([]);
  render(<App />);
  await screen.findByText('No personal conversations yet.');
  fireEvent.change(screen.getByLabelText('Conversation title'), { target: { value: 'Old private title' } });
  fireEvent.click(screen.getByRole('button', { name: 'Create conversation' }));
  await waitFor(() => expect(fetchMock.mock.calls.some(([url, options]) =>
    String(url) === '/api/personal/conversations' && options?.method === 'POST')).toBe(true));
  fireEvent.click(screen.getByRole('button', { name: 'Sign out' }));
  await screen.findByRole('heading', { name: 'Sign in to HIC' });
  current = otherUser;
  fireEvent.change(screen.getByLabelText('Email or username'), { target: { value: 'blair' } });
  fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'synthetic-password' } });
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));
  await screen.findByText(otherUser.email);
  await act(async () => { pending.resolve(Response.json(first, { status: 201 })); });
  expect(screen.getByLabelText('Conversation title')).toHaveValue('');
  expect(screen.queryByText(first.title)).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Create conversation' })).toBeEnabled();
  fireEvent.click(screen.getByRole('button', { name: 'Sign out' }));
  await screen.findByRole('heading', { name: 'Sign in to HIC' });
  current = user;
  conversationRequest = async () => Response.json([first]);
  fireEvent.change(screen.getByLabelText('Email or username'), { target: { value: 'alex' } });
  fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'synthetic-password' } });
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));
  await screen.findByRole('button', { name: first.title });
  expect(screen.getByLabelText('Conversation title')).toHaveValue('');
  expect(screen.queryByRole('heading', { name: first.title })).not.toBeInTheDocument();
  expect(consoleError.mock.calls.filter(args => args.some(arg => String(arg).includes('same key')))).toEqual([]);
});
