import { useRef, useState, type FormEvent } from 'react';
import { api, ApiError } from './api';

export function Registration({ onBack, onComplete }: { onBack: () => void; onComplete: (username: string) => void }) {
  const [token, setToken] = useState('');
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const pending = useRef(false);

  const submit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (pending.current) return;
    pending.current = true;
    setBusy(true);
    setError('');
    const submittedPassword = password;
    setPassword('');
    try {
      await api.register(token, username, submittedPassword);
      setToken('');
      onComplete(username.trim());
    } catch (reason) {
      setError(reason instanceof ApiError && reason.status === 503
        ? 'Registration is not available on this server.'
        : reason instanceof ApiError && reason.status === 429
          ? 'Too many requests. Try again later.'
          : reason instanceof ApiError && (reason.kind === 'network' || reason.kind === 'timeout')
            ? 'Registration could not be confirmed. Try signing in before retrying.'
            : 'Registration could not be completed.');
    } finally {
      pending.current = false;
      setBusy(false);
    }
  };

  return <>
    <p className="eyebrow">PERSONAL ACCOUNT</p>
    <h1 id="auth-title">Register with an invite</h1>
    <p className="auth-subtitle">Enter your invitation code and choose your credentials.</p>
    <form className="auth-form" aria-label="Registration form" autoComplete="off" onSubmit={submit}>
      <label htmlFor="registration-token">Invitation code</label>
      <input id="registration-token" type="password" autoComplete="off" maxLength={44} required
        value={token} onChange={event => setToken(event.target.value)} disabled={busy} />
      <label htmlFor="registration-username">Username</label>
      <input id="registration-username" autoComplete="off" maxLength={64} required
        value={username} onChange={event => setUsername(event.target.value)} disabled={busy} />
      <label htmlFor="registration-password">New password</label>
      <input id="registration-password" type="password" autoComplete="new-password" minLength={12} maxLength={1024} required
        value={password} onChange={event => setPassword(event.target.value)} disabled={busy} />
      {error && <p className="auth-error" role="alert">{error}</p>}
      <button className="primary auth-submit" type="submit" disabled={busy}>{busy ? 'Creating account…' : 'Create account'}</button>
    </form>
    <button className="text-button" type="button" onClick={onBack} disabled={busy}>Back to sign in</button>
  </>;
}
