import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError, type PersonalJobRun, type PersonalProvider, type PersonalTask } from './api';

const listedProviders = (providers: PersonalProvider[]) =>
  providers.filter(provider => provider.availability !== 'offline-verification');

export function PersonalTasks({ onSessionEnded }: { onSessionEnded: () => void }) {
  const [tasks, setTasks] = useState<PersonalTask[] | null>(null);
  const [detail, setDetail] = useState<PersonalTask | null>(null);
  const [providers, setProviders] = useState<PersonalProvider[] | null>(null);
  const [runs, setRuns] = useState<PersonalJobRun[] | null>(null);
  const [runsError, setRunsError] = useState(false);
  const [runsLoading, setRunsLoading] = useState(false);
  const [providerId, setProviderId] = useState('');
  const [apiKey, setApiKey] = useState('');
  const [title, setTitle] = useState('');
  const [description, setDescription] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [running, setRunning] = useState(false);
  const [uncertain, setUncertain] = useState(false);
  const alive = useRef(true);
  const listSequence = useRef(0);
  const detailSequence = useRef(0);
  const savingRef = useRef(false);

  const handleError = useCallback((reason: unknown) => {
    if (!alive.current) return;
    if (reason instanceof ApiError && reason.status === 401) {
      onSessionEnded();
      return;
    }
    if (reason instanceof ApiError && reason.message === 'provider-quota-exceeded') {
      setError('The daily shared provider limit for this account has been reached. Try again after midnight UTC or use your own provider key.');
      return;
    }
    setError(reason instanceof ApiError ? reason.message : 'Personal tasks are unavailable.');
  }, [onSessionEnded]);

  const refresh = useCallback(async () => {
    const sequence = ++listSequence.current;
    setLoading(true);
    setError(null);
    try {
      const result = await api.personalTasks();
      if (!alive.current || sequence !== listSequence.current) return;
      setTasks(result);
      setUncertain(false);
    } catch (reason) {
      if (alive.current && sequence === listSequence.current) handleError(reason);
    } finally {
      if (alive.current && sequence === listSequence.current) setLoading(false);
    }
  }, [handleError]);

  useEffect(() => {
    alive.current = true;
    void refresh();
    return () => { alive.current = false; listSequence.current++; detailSequence.current++; };
  }, [refresh]);

  const refreshRuns = async (id: string, sequence: number) => {
    setRunsLoading(true);
    setRunsError(false);
    try {
      const jobRuns = await api.personalJobRuns(id);
      if (alive.current && sequence === detailSequence.current) setRuns(jobRuns);
    } catch (reason) {
      if (alive.current && sequence === detailSequence.current) {
        if (reason instanceof ApiError && reason.status === 401) handleError(reason);
        else setRunsError(true);
      }
    } finally {
      if (alive.current && sequence === detailSequence.current) setRunsLoading(false);
    }
  };

  const open = async (id: string) => {
    const sequence = ++detailSequence.current;
    setDetail(null);
    setProviders(null);
    setRuns(null);
    setRunsError(false);
    setRunsLoading(true);
    setProviderId('');
    setApiKey('');
    setError(null);
    try {
      const task = await api.personalTaskDetail(id);
      if (!alive.current || sequence !== detailSequence.current) return;
      setDetail(task);
    } catch (reason) {
      if (alive.current && sequence === detailSequence.current) handleError(reason);
      return;
    }
    try {
      const providerList = await api.personalProviders();
      if (alive.current && sequence === detailSequence.current) setProviders(providerList);
    } catch (reason) {
      if (alive.current && sequence === detailSequence.current) handleError(reason);
    }
    if (alive.current && sequence === detailSequence.current) await refreshRuns(id, sequence);
  };

  const create = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (savingRef.current || uncertain) return;
    savingRef.current = true;
    setSaving(true);
    setError(null);
    try {
      await api.createPersonalTask(title, description);
      if (!alive.current) return;
      setTitle('');
      setDescription('');
      await refresh();
    } catch (reason) {
      if (!alive.current) return;
      if (reason instanceof ApiError && reason.outcomeUnknown) setUncertain(true);
      handleError(reason);
    } finally {
      savingRef.current = false;
      if (alive.current) setSaving(false);
    }
  };

  const selected = providers?.find(provider => provider.id === providerId) ?? null;
  const run = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!detail || running || runsLoading) return;
    if (!selected || selected.availability !== 'hosted-free' || !selected.selectable) {
      setError('Choose a provider before running this job.');
      return;
    }
    const key = apiKey;
    const sequence = detailSequence.current;
    setApiKey('');
    setRunning(true);
    setError(null);
    try {
      const started = await api.startPersonalJob(detail.id, selected.id, selected.requiresKey ? key : undefined);
      if (!alive.current || sequence !== detailSequence.current) return;
      setRuns(current => [started, ...(current ?? []).filter(item => item.id !== started.id)]);
    } catch (reason) {
      if (alive.current && sequence === detailSequence.current) handleError(reason);
    } finally {
      if (alive.current) setRunning(false);
    }
  };

  return <section className="personal-tasks" aria-labelledby="personal-tasks-title">
    <h2 id="personal-tasks-title">Personal tasks</h2>
    <p className="muted">Private work for this account. Choose a free hosted provider and run the task. A provider key is optional: leave it empty to use the operator key, or enter one for this request only. It is not stored. Local models stay unavailable until phase 2.</p>
    <form className="auth-form" onSubmit={create}>
      <label htmlFor="personal-title">Task title</label>
      <input id="personal-title" required maxLength={200} value={title} onChange={event => setTitle(event.target.value)} />
      <label htmlFor="personal-description">Task description</label>
      <textarea id="personal-description" maxLength={8000} value={description} onChange={event => setDescription(event.target.value)} />
      <button className="primary" type="submit" disabled={saving || uncertain}>Create personal draft</button>
    </form>
    {error && <p className="auth-error" role="alert">{error}</p>}
    <button className="secondary" type="button" disabled={loading} onClick={() => void refresh()}>Refresh personal tasks</button>
    {loading && <p role="status">Loading personal tasks…</p>}
    {tasks && tasks.length === 0 && <p>No personal tasks yet.</p>}
    {tasks && tasks.length > 0 && <ul>{tasks.map(task => <li key={task.id}>
      <button className="task-link" type="button" onClick={() => void open(task.id)}>{task.title}</button>
    </li>)}</ul>}
    {detail && <article className="detail-block">
      <h3>{detail.title}</h3>
      <p className="preserve">{detail.description || 'No description provided.'}</p>
      <h4>Run history</h4>
      <button className="secondary" type="button" disabled={runsLoading || running}
        onClick={() => void refreshRuns(detail.id, detailSequence.current)}>Refresh run history</button>
      {runsError && <p className="auth-error" role="alert">Run history is unavailable.</p>}
      {runsLoading && <p role="status">Loading run history…</p>}
      {!runsLoading && !runsError && runs?.length === 0 && <p className="muted">Not run yet</p>}
      {runs && runs.length > 0 && <ul>{runs.map(item => <li key={item.id}>
        <p className="muted">{item.status} · {item.providerId}</p>
        <time dateTime={item.createdAtUtc}>{new Date(item.createdAtUtc).toLocaleString()}</time>
        {item.output && <p className="preserve">{item.output}</p>}
        {item.errorCode && <p className="auth-error">{item.errorCode}</p>}
      </li>)}</ul>}
      {providers && <form className="auth-form" onSubmit={run}>
        <label htmlFor="personal-provider">Provider</label>
        <select id="personal-provider" value={providerId} onChange={event => { setProviderId(event.target.value); setApiKey(''); }}>
          <option value="">Choose a provider</option>
          {listedProviders(providers).map(provider => <option key={provider.id} value={provider.id} disabled={!provider.selectable}>
            {provider.displayName}{provider.selectable ? '' : ' — phase 2'}
          </option>)}
        </select>
        {selected && <p className="muted small">{selected.limitNote}{selected.requiresKey ? ' Optional key: used only for this request and not stored. Leave it empty to use the operator key.' : ''}</p>}
        {selected?.requiresKey && <>
          <label htmlFor="personal-provider-key">Provider key</label>
          <input id="personal-provider-key" type="password" autoComplete="off" value={apiKey}
            onChange={event => setApiKey(event.target.value)} />
        </>}
        <button className="primary" type="submit" disabled={running || runsLoading || selected?.availability !== 'hosted-free' || !selected.selectable}>
          {running ? 'Running…' : 'Run with selected provider'}
        </button>
      </form>}
      <button className="text-button" type="button" onClick={() => { detailSequence.current++; setDetail(null); setApiKey(''); }}>Close personal task</button>
    </article>}
  </section>;
}
