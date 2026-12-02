import { useCallback, useEffect, useRef, useState } from 'react';
import {
  api, ApiError, type HicAccount, type PersonalConversation, type PersonalTask,
} from './api';

export type ReadState = 'loading' | 'empty' | 'ready' | 'stale' | 'offline' |
  'unauthenticated' | 'forbidden' | 'invalid-contract' | 'unavailable';
export interface Resource<T> {
  data: T | null;
  error: string | null;
  failure: ReadState | null;
  fetchedAt: number | null;
}
const initial = <T,>(): Resource<T> => ({ data: null, error: null, failure: null, fetchedAt: null });
export const initialDashboard = () => ({
  account: initial<HicAccount>(), tasks: initial<PersonalTask[]>(),
  conversations: initial<PersonalConversation[]>(),
});
type Snapshot = ReturnType<typeof initialDashboard>;

export function readState<T>(resource: Resource<T>, now: number, online: boolean): ReadState {
  if (!online) return 'offline';
  if (resource.data !== null && (resource.failure || (resource.fetchedAt !== null && now - resource.fetchedAt >= 60000))) return 'stale';
  if (resource.failure) return resource.failure;
  if (resource.data === null) return 'loading';
  return Array.isArray(resource.data) && resource.data.length === 0 ? 'empty' : 'ready';
}

function failure(reason: unknown): { failure: ReadState; error: string } {
  if (reason instanceof ApiError) {
    if (reason.status === 401) return { failure: 'unauthenticated', error: 'Access requires authentication. Sign in to view personal data.' };
    if (reason.status === 403) return { failure: 'forbidden', error: 'Access denied. Personal data is unavailable.' };
    if (reason.kind === 'invalid') return { failure: 'invalid-contract', error: 'Invalid API contract. Data is unknown.' };
    if (reason.kind === 'network') return { failure: 'offline', error: reason.message };
    return { failure: 'unavailable', error: reason.message };
  }
  return { failure: 'unavailable', error: 'Personal account data is unavailable.' };
}

export function useDashboard(contextKey = 'operator-session') {
  const [snapshot, setSnapshot] = useState(initialDashboard);
  const [loading, setLoading] = useState(false);
  const [online, setOnline] = useState(navigator.onLine);
  const [now, setNow] = useState(Date.now);
  const epoch = useRef(0);
  const active = useRef(false);
  const suspended = useRef(false);
  const accountId = useRef<string | null>(null);
  const cycle = useRef<{ controller: AbortController; promise: Promise<boolean> } | null>(null);

  const cancel = useCallback((clear = false) => {
    epoch.current++;
    cycle.current?.controller.abort();
    cycle.current = null;
    setLoading(false);
    if (clear) setSnapshot(initialDashboard());
  }, []);

  const refresh = useCallback((): Promise<boolean> => {
    if (!active.current || suspended.current || document.visibilityState === 'hidden' || !navigator.onLine) return Promise.resolve(false);
    if (cycle.current) return cycle.current.promise;
    const generation = epoch.current;
    const controller = new AbortController();
    const current = () => active.current && epoch.current === generation && !controller.signal.aborted;
    setLoading(true);
    const permissionFailure = (reason: unknown) => {
      const error = failure(reason);
      if (error.failure !== 'unauthenticated' && error.failure !== 'forbidden') return false;
      controller.abort();
      suspended.current = true;
      accountId.current = null;
      setSnapshot({
        account: { ...initial(), ...error }, tasks: { ...initial(), ...error },
        conversations: { ...initial(), ...error },
      });
      return true;
    };
    const read = async <T,>(request: () => Promise<T>): Promise<{ ok: true; data: T } | { ok: false; error: unknown }> => {
      try {
        return { ok: true, data: await request() };
      } catch (error) {
        return { ok: false, error };
      }
    };
    const promise = (async () => {
      try {
        const account = await api.currentUser();
        if (!current()) return false;
        if (!account) {
          accountId.current = null;
          const error = { failure: 'unauthenticated' as const, error: 'Sign in to view personal account data.' };
          setSnapshot({
            account: { ...initial(), ...error }, tasks: { ...initial(), ...error },
            conversations: { ...initial(), ...error },
          });
          return false;
        }

        const changedAccount = accountId.current !== null && accountId.current.toLowerCase() !== account.id.toLowerCase();
        accountId.current = account.id;
        const accountResource = { data: account, error: null, failure: null, fetchedAt: Date.now() };
        if (changedAccount) {
          setSnapshot({ ...initialDashboard(), account: accountResource });
        } else {
          setSnapshot(previous => ({ ...previous, account: accountResource }));
        }

        const [taskResult, conversationResult] = await Promise.all([
          read(() => api.personalTasks()),
          read(() => api.personalConversations()),
        ]);
        if (!current()) return false;
        const denied = [taskResult, conversationResult].find(result =>
          !result.ok && ['unauthenticated', 'forbidden'].includes(failure(result.error).failure));
        if (denied && !denied.ok) {
          permissionFailure(denied.error);
          return false;
        }

        const verifiedAccount = await api.currentUser();
        if (!current()) return false;
        if (!verifiedAccount || verifiedAccount.id.toLowerCase() !== account.id.toLowerCase()) {
          accountId.current = verifiedAccount?.id ?? null;
          const error = {
            failure: 'unauthenticated' as const,
            error: 'Account changed during refresh. Refresh again to load current personal data.',
          };
          setSnapshot({
            account: { ...initial(), ...error }, tasks: { ...initial(), ...error },
            conversations: { ...initial(), ...error },
          });
          return false;
        }

        const fetchedAt = Date.now();
        setSnapshot(previous => ({
          account: { data: verifiedAccount, error: null, failure: null, fetchedAt },
          tasks: taskResult.ok
            ? { data: taskResult.data, error: null, failure: null, fetchedAt }
            : { ...previous.tasks, ...failure(taskResult.error) },
          conversations: conversationResult.ok
            ? { data: conversationResult.data, error: null, failure: null, fetchedAt }
            : { ...previous.conversations, ...failure(conversationResult.error) },
        }));
        return current() && taskResult.ok;
      } catch (reason) {
        if (!current()) return false;
        if (!permissionFailure(reason)) {
          const error = failure(reason);
          setSnapshot(previous => ({ ...previous, account: { ...previous.account, ...error } }));
        }
        return false;
      } finally {
        if (active.current && epoch.current === generation) {
          cycle.current = null;
          setLoading(false);
          setNow(Date.now());
        }
      }
    })();
    cycle.current = { controller, promise };
    return promise;
  }, []);

  useEffect(() => {
    active.current = true;
    suspended.current = false;
    accountId.current = null;
    setSnapshot(initialDashboard());
    const availability = () => {
      setOnline(navigator.onLine);
      setNow(Date.now());
      if (document.visibilityState === 'hidden' || !navigator.onLine) {
        accountId.current = null;
        cancel(true);
      }
      else void refresh();
    };
    const loseFocus = () => {
      accountId.current = null;
      cancel(true);
    };
    const endSession = () => {
      suspended.current = true;
      accountId.current = null;
      cancel(true);
      const error = { failure: 'unauthenticated' as const, error: 'Session/context ended. Sign in to view personal data.' };
      setSnapshot({
        account: { ...initial(), ...error }, tasks: { ...initial(), ...error },
        conversations: { ...initial(), ...error },
      });
    };
    document.addEventListener('visibilitychange', availability);
    window.addEventListener('online', availability);
    window.addEventListener('offline', availability);
    window.addEventListener('focus', availability);
    window.addEventListener('blur', loseFocus);
    window.addEventListener('hic-operator-session-ended', endSession);
    window.addEventListener('hic-dashboard-context-changed', endSession);
    const interval = setInterval(() => { void refresh(); }, 30000);
    const clock = setInterval(() => setNow(Date.now()), 1000);
    void refresh();
    return () => {
      active.current = false;
      epoch.current++;
      cycle.current?.controller.abort();
      cycle.current = null;
      clearInterval(interval);
      clearInterval(clock);
      document.removeEventListener('visibilitychange', availability);
      window.removeEventListener('online', availability);
      window.removeEventListener('offline', availability);
      window.removeEventListener('focus', availability);
      window.removeEventListener('blur', loseFocus);
      window.removeEventListener('hic-operator-session-ended', endSession);
      window.removeEventListener('hic-dashboard-context-changed', endSession);
    };
  }, [contextKey, cancel, refresh]);

  const refreshAfterWrite = useCallback(async () => {
    if (cycle.current) await cycle.current.promise;
    return refresh();
  }, [refresh]);

  return { ...snapshot, loading, online, now, refresh, refreshAfterWrite };
}
