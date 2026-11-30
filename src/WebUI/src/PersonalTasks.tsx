import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError, type PersonalTask } from './api';

export function PersonalTasks({ onSessionEnded }: { onSessionEnded: () => void }) {
  const [tasks, setTasks] = useState<PersonalTask[] | null>(null);
  const [detail, setDetail] = useState<PersonalTask | null>(null);
  const [title, setTitle] = useState('');
  const [description, setDescription] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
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
    setError(null);
    try {
      const result = await api.personalTaskDetail(id);
      if (alive.current && sequence === detailSequence.current) setDetail(result);
    } catch (reason) {
      if (alive.current && sequence === detailSequence.current) handleError(reason);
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

  return <section className="personal-tasks" aria-labelledby="personal-tasks-title">
    <h2 id="personal-tasks-title">Personal tasks</h2>
    <p className="muted">Private drafts for this account. These tasks are not executed.</p>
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
      <p className="muted">Draft · {new Date(detail.createdAtUtc).toLocaleString()}</p>
      <button className="text-button" type="button" onClick={() => { detailSequence.current++; setDetail(null); }}>Close personal task</button>
    </article>}
  </section>;
}
