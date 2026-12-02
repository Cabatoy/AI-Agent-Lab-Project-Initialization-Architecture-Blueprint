import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError, type PersonalJobRun, type PersonalProvider, type PersonalTask } from './api';

const listedProviders = (providers: PersonalProvider[]) =>
  providers.filter(provider => provider.availability !== 'offline-verification');

export function PersonalTasks({ onSessionEnded }: { onSessionEnded: () => void }) {
  const [tasks, setTasks] = useState<PersonalTask[] | null>(null);
  const [detail, setDetail] = useState<PersonalTask | null>(null);
  const [providers, setProviders] = useState<PersonalProvider[] | null>(null);
  const [runs, setRuns] = useState<PersonalJobRun[]>([]);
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

  const open = async (id: string) => {
    const sequence = ++detailSequence.current;
    setDetail(null);
    setProviders(null);
    setRuns([]);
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
    try {
      const jobRuns = await api.personalJobRuns(id);
      if (alive.current && sequence === detailSequence.current) setRuns(jobRuns);
    } catch (reason) {
      if (reason instanceof ApiError && reason.status === 401 && alive.current && sequence === detailSequence.current)
        handleError(reason);
    }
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
    if (!detail || running) return;
    if (!selected || selected.availability !== 'hosted-free' || !selected.selectable) {
      setError('Choose a provider before running this job.');
      return;
    }
    const key = apiKey;
    setApiKey('');
    setRunning(true);
    setError(null);
    try {
      const started = await api.startPersonalJob(detail.id, selected.id, selected.requiresKey ? key : undefined);
      if (!alive.current) return;
      setRuns(current => [started, ...current.filter(item => item.id !== started.id)]);
    } catch (reason) {
      if (alive.current) handleError(reason);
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
      <p className="muted">{runs[0] ? `${runs[0].status} · ${runs[0].providerId}` : 'Not run yet'}</p>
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
        <button className="primary" type="submit" disabled={running || selected?.availability !== 'hosted-free' || !selected.selectable}>
          {running ? 'Running…' : 'Run with selected provider'}
        </button>
      </form>}
      {runs[0]?.output && <p className="preserve">{runs[0].output}</p>}
      {runs[0]?.errorCode && <p className="auth-error" role="alert">{runs[0].errorCode}</p>}
      <button className="text-button" type="button" onClick={() => { detailSequence.current++; setDetail(null); setApiKey(''); }}>Close personal task</button>
    </article>}
  </section>;
}
