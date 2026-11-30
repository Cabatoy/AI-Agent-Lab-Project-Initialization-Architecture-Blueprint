import { afterEach, expect, it, vi } from 'vitest';
import { api } from './api';

const conversation = { id: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee', title: 'Private conversation', createdAtUtc: '2026-11-30T12:00:00Z' };
afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers(); });

it('lists, creates and reads validated conversations with session cookies and a fresh CSRF token', async () => {
  const fetchMock = vi.fn()
    .mockResolvedValueOnce(Response.json([conversation]))
    .mockResolvedValueOnce(Response.json(conversation))
    .mockResolvedValueOnce(Response.json({ requestToken: 'fresh-csrf' }))
    .mockResolvedValueOnce(Response.json(conversation, { status: 201 }));
  vi.stubGlobal('fetch', fetchMock);
  expect(await api.personalConversations()).toEqual([conversation]);
  expect(await api.personalConversationDetail(conversation.id)).toEqual(conversation);
  expect(await api.createPersonalConversation('Private conversation')).toEqual(conversation);
  expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
    '/api/personal/conversations', `/api/personal/conversations/${conversation.id}`,
    '/api/auth/csrf', '/api/personal/conversations',
  ]);
  for (const [, options] of fetchMock.mock.calls)
    expect(options).toMatchObject({ credentials: 'include', cache: 'no-store' });
  expect(fetchMock.mock.calls[3][1]).toMatchObject({
    method: 'POST', headers: { 'X-HIC-CSRF': 'fresh-csrf' }, body: '{"title":"Private conversation"}',
  });
});

it.each(['', '   ', 'a'.repeat(201)])('rejects invalid or oversized conversation titles before HTTP', async title => {
  const fetchMock = vi.fn();
  vi.stubGlobal('fetch', fetchMock);
  await expect(api.createPersonalConversation(title)).rejects.toMatchObject({ kind: 'invalid', outcomeUnknown: false });
  expect(fetchMock).not.toHaveBeenCalled();
});

it('allows a title at the 200 character boundary', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(Response.json({ requestToken: 'csrf' }))
    .mockResolvedValueOnce(Response.json({ ...conversation, title: 'a'.repeat(200) }, { status: 201 })));
  expect((await api.createPersonalConversation('a'.repeat(200))).title).toHaveLength(200);
});

it.each([
  { ...conversation, id: 'bad' },
  { ...conversation, title: null },
  { ...conversation, createdAtUtc: 'bad' },
])('rejects malformed conversation response %j', async value => {
  vi.stubGlobal('fetch', vi.fn().mockImplementation(async () => Response.json([value])));
  await expect(api.personalConversations()).rejects.toMatchObject({ kind: 'invalid' });
});

it('rejects invalid detail identifiers locally and mismatched detail responses', async () => {
  const fetchMock = vi.fn().mockResolvedValue(Response.json(conversation));
  vi.stubGlobal('fetch', fetchMock);
  await expect(api.personalConversationDetail('../tasks')).rejects.toMatchObject({ kind: 'invalid' });
  expect(fetchMock).not.toHaveBeenCalled();
  await expect(api.personalConversationDetail('11111111-2222-3333-4444-555555555555'))
    .rejects.toMatchObject({ kind: 'invalid' });
});

it.each([401, 403, 404])('preserves personal read HTTP %i without displaying server body', async status => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('private-server-body', { status })));
  await expect(api.personalConversationDetail(conversation.id)).rejects.toMatchObject({ kind: 'http', status, outcomeUnknown: false });
});

it.each([
  ['network', () => Promise.reject(new TypeError('sensitive transport details'))],
  ['server', () => Promise.resolve(new Response('', { status: 500 }))],
  ['invalid JSON', () => Promise.resolve(new Response('invalid', { status: 201 }))],
  ['invalid contract', () => Promise.resolve(Response.json({}, { status: 201 }))],
] as const)('marks %s create results uncertain without automatically retrying', async (_, result) => {
  const fetchMock = vi.fn().mockResolvedValueOnce(Response.json({ requestToken: 'csrf' })).mockImplementationOnce(result);
  vi.stubGlobal('fetch', fetchMock);
  await expect(api.createPersonalConversation('Private')).rejects.toMatchObject({ outcomeUnknown: true });
  expect(fetchMock).toHaveBeenCalledTimes(2);
});

it('does not mark a failed CSRF fetch or rejected create as uncertain', async () => {
  const fetchMock = vi.fn().mockRejectedValueOnce(new TypeError('unreachable'));
  vi.stubGlobal('fetch', fetchMock);
  await expect(api.createPersonalConversation('Private')).rejects.toMatchObject({ outcomeUnknown: false });
  fetchMock.mockResolvedValueOnce(Response.json({ requestToken: 'csrf' }))
    .mockResolvedValueOnce(new Response('', { status: 400 }));
  await expect(api.createPersonalConversation('Private')).rejects.toMatchObject({ status: 400, outcomeUnknown: false });
});

it('treats a timed-out create as uncertain', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(Response.json({ requestToken: 'csrf' }))
    .mockImplementationOnce((_url, options: RequestInit) => new Promise((_resolve, reject) => {
      options.signal!.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')));
    })));
  const result = expect(api.createPersonalConversation('Private')).rejects.toMatchObject({ kind: 'timeout', outcomeUnknown: true });
  await vi.advanceTimersByTimeAsync(8000);
  await result;
});
