import { act, cleanup, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { api, ApiError, type HicAccount, type PersonalConversation, type PersonalTask } from './api';
import { readState, useDashboard } from './useDashboard';

const account: HicAccount = { id: '01234567-89ab-cdef-0123-456789abcdef', email: 'user@example.test', username: 'user' };
const otherAccount: HicAccount = { ...account, id: '11234567-89ab-cdef-0123-456789abcdef', username: 'other' };
const task: PersonalTask = {
  id: '21234567-89ab-cdef-0123-456789abcdef', title: 'Private task', description: 'Personal work',
  createdAtUtc: '2026-11-10T12:00:00Z',
};
const conversation: PersonalConversation = {
  id: '31234567-89ab-cdef-0123-456789abcdef', title: 'Private conversation', createdAtUtc: '2026-11-10T12:00:00Z',
};
const flush = async () => { await act(async () => { await Promise.resolve(); await Promise.resolve(); }); };

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date('2026-11-10T12:00:00Z'));
  vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
  vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(true);
  vi.spyOn(api, 'currentUser').mockResolvedValue(account);
  vi.spyOn(api, 'personalTasks').mockResolvedValue([task]);
  vi.spyOn(api, 'personalConversations').mockResolvedValue([conversation]);
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.useRealTimers(); });

describe('authenticated Dashboard reads', () => {
  it('verifies the account before reading only its existing personal APIs', async () => {
    let verify: ((value: HicAccount) => void) | undefined;
    vi.mocked(api.currentUser)
      .mockImplementationOnce(() => new Promise(resolve => { verify = resolve; }))
      .mockResolvedValue(account);
    const health = vi.spyOn(api, 'health');
    const tasks = vi.spyOn(api, 'tasks');
    const plans = vi.spyOn(api, 'plans');
    const diagnostics = vi.spyOn(api, 'localDiagnostics');
    const { result } = renderHook(() => useDashboard());

    expect(api.personalTasks).not.toHaveBeenCalled();
    expect(api.personalConversations).not.toHaveBeenCalled();
    await act(async () => { verify?.(account); });
    await flush();

    expect(api.currentUser).toHaveBeenCalledTimes(2);
    expect(api.personalTasks).toHaveBeenCalledOnce();
    expect(api.personalConversations).toHaveBeenCalledOnce();
    expect(result.current.account.data).toEqual(account);
    expect(result.current.tasks.data).toEqual([task]);
    expect(result.current.conversations.data).toEqual([conversation]);
    expect(health).not.toHaveBeenCalled();
    expect(tasks).not.toHaveBeenCalled();
    expect(plans).not.toHaveBeenCalled();
    expect(diagnostics).not.toHaveBeenCalled();
  });

  it('does not request personal data when there is no authenticated account', async () => {
    vi.mocked(api.currentUser).mockResolvedValue(null);
    const { result } = renderHook(() => useDashboard());
    await flush();

    expect(api.personalTasks).not.toHaveBeenCalled();
    expect(api.personalConversations).not.toHaveBeenCalled();
    expect(result.current.account.failure).toBe('unauthenticated');
    expect(readState(result.current.tasks, result.current.now, true)).toBe('unauthenticated');
  });

  it('erases the previous account snapshot when the authenticated identity changes', async () => {
    const { result } = renderHook(() => useDashboard());
    await flush();
    expect(result.current.tasks.data).toEqual([task]);

    vi.mocked(api.currentUser).mockResolvedValue(otherAccount);
    let finishTasks: ((value: PersonalTask[]) => void) | undefined;
    let finishConversations: ((value: PersonalConversation[]) => void) | undefined;
    vi.mocked(api.personalTasks).mockImplementation(() => new Promise(resolve => { finishTasks = resolve; }));
    vi.mocked(api.personalConversations).mockImplementation(() => new Promise(resolve => { finishConversations = resolve; }));
    let pending!: Promise<boolean>;
    act(() => { pending = result.current.refresh(); });
    await flush();

    expect(result.current.account.data).toEqual(otherAccount);
    expect(result.current.tasks.data).toBeNull();
    expect(result.current.conversations.data).toBeNull();
    await act(async () => {
      finishTasks?.([]);
      finishConversations?.([]);
      await pending;
    });
    expect(result.current.tasks.data).toEqual([]);
    expect(result.current.conversations.data).toEqual([]);
  });

  it('discards personal responses when the account changes during a refresh', async () => {
    vi.mocked(api.currentUser).mockResolvedValueOnce(account).mockResolvedValueOnce(otherAccount);
    const { result } = renderHook(() => useDashboard());
    await flush();

    expect(api.currentUser).toHaveBeenCalledTimes(2);
    expect(result.current.account.data).toBeNull();
    expect(result.current.tasks.data).toBeNull();
    expect(result.current.conversations.data).toBeNull();
    expect(result.current.tasks.failure).toBe('unauthenticated');
  });

  it('clears all personal data on an authorization failure', async () => {
    const { result } = renderHook(() => useDashboard());
    await flush();
    vi.mocked(api.personalTasks).mockRejectedValue(new ApiError('http', 'Access denied.', 401));
    await act(async () => { await result.current.refresh(); });

    expect(result.current.account.data).toBeNull();
    expect(result.current.tasks.data).toBeNull();
    expect(result.current.conversations.data).toBeNull();
    expect(result.current.tasks.failure).toBe('unauthenticated');
  });

  it.each(['hic-operator-session-ended', 'hic-dashboard-context-changed'])('clears and suspends the snapshot on %s', async event => {
    const { result } = renderHook(() => useDashboard());
    await flush();
    act(() => window.dispatchEvent(new Event(event)));

    expect(result.current.tasks.data).toBeNull();
    expect(result.current.conversations.data).toBeNull();
    expect(result.current.tasks.failure).toBe('unauthenticated');
    await act(async () => { await vi.advanceTimersByTimeAsync(60000); await result.current.refresh(); });
    expect(api.currentUser).toHaveBeenCalledTimes(2);
  });

  it('ignores late responses after the page goes hidden and releases timers on unmount', async () => {
    let finish: ((values: PersonalTask[]) => void) | undefined;
    vi.mocked(api.personalTasks).mockImplementation(() => new Promise(resolve => { finish = resolve; }));
    const { result, unmount } = renderHook(() => useDashboard());
    await flush();
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    act(() => document.dispatchEvent(new Event('visibilitychange')));
    await act(async () => { finish?.([task]); });
    expect(result.current.tasks.data).toBeNull();

    unmount();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('clears personal data when focus is lost and reloads it when focus returns', async () => {
    const { result } = renderHook(() => useDashboard());
    await flush();
    expect(result.current.tasks.data).toEqual([task]);
    expect(result.current.conversations.data).toEqual([conversation]);

    act(() => window.dispatchEvent(new Event('blur')));
    expect(result.current.tasks.data).toBeNull();
    expect(result.current.conversations.data).toBeNull();

    act(() => window.dispatchEvent(new Event('focus')));
    await flush();
    expect(result.current.tasks.data).toEqual([task]);
    expect(api.currentUser).toHaveBeenCalledTimes(4);
  });

  it('distinguishes empty, stale, offline and loading data', () => {
    const resource = { data: [], error: null, failure: null, fetchedAt: 0 };
    expect(readState(resource, 59999, true)).toBe('empty');
    expect(readState(resource, 60000, true)).toBe('stale');
    expect(readState({ ...resource, data: null, fetchedAt: null }, 60000, true)).toBe('loading');
    expect(readState(resource, 60000, false)).toBe('offline');
  });
});
