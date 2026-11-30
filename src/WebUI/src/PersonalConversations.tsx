import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError, type PersonalConversation } from './api';

export function PersonalConversations({ onSessionEnded }: { onSessionEnded: () => void }) {
  const [conversations, setConversations] = useState<PersonalConversation[] | null>(null);
  const [detail, setDetail] = useState<PersonalConversation | null>(null);
  const [title, setTitle] = useState('');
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
    setError(reason instanceof ApiError ? reason.message : 'Personal conversations are unavailable.');
  }, [onSessionEnded]);

  const refresh = useCallback(async () => {
    const sequence = ++listSequence.current;
    setLoading(true);
    setError(null);
    try {
      const result = await api.personalConversations();
      if (!alive.current || sequence !== listSequence.current) return;
      setConversations(result);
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
      const result = await api.personalConversationDetail(id);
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
      await api.createPersonalConversation(title);
      if (!alive.current) return;
      setTitle('');
      await refresh();
    } catch (reason) {
      if (!alive.current) return;
      if (reason instanceof ApiError && reason.outcomeUnknown) {
        listSequence.current++;
        setLoading(false);
        setUncertain(true);
      }
      handleError(reason);
    } finally {
      savingRef.current = false;
      if (alive.current) setSaving(false);
    }
  };

  return <section className="personal-tasks" aria-labelledby="personal-conversations-title">
    <h2 id="personal-conversations-title">Personal conversations</h2>
    <p className="muted">Private conversation records for this account. Messages, models and execution are not available.</p>
    <form className="auth-form" onSubmit={create}>
      <label htmlFor="conversation-title">Conversation title</label>
      <input id="conversation-title" required maxLength={200} value={title} onChange={event => setTitle(event.target.value)} />
      <button className="primary" type="submit" disabled={saving || uncertain}>Create conversation</button>
    </form>
    {error && <p className="auth-error" role="alert">{error}</p>}
    {uncertain && <p role="status">Refresh conversations before submitting again to avoid creating a duplicate.</p>}
    <button className="secondary" type="button" disabled={loading} onClick={() => void refresh()}>Refresh conversations</button>
    {loading && <p role="status">Loading personal conversations…</p>}
    {conversations && conversations.length === 0 && <p>No personal conversations yet.</p>}
    {conversations && conversations.length > 0 && <ul>{conversations.map(conversation => <li key={conversation.id}>
      <button className="task-link" type="button" onClick={() => void open(conversation.id)}>{conversation.title}</button>
    </li>)}</ul>}
    {detail && <article className="detail-block">
      <h3>{detail.title}</h3>
      <p className="muted">Created · {new Date(detail.createdAtUtc).toLocaleString()}</p>
      <p>No messages yet. Messaging is not available.</p>
      <button className="text-button" type="button" onClick={() => { detailSequence.current++; setDetail(null); }}>Close conversation</button>
    </article>}
  </section>;
}
