import { COMMAND_CENTER_HEADER, COMMAND_CENTER_HEADER_VALUE, type CreateTaskInput, registrationPasswordFitsLogin, validateCreateTask } from './limits';

export type { CreateTaskInput } from './limits';
export interface Health { status: string; service: string }
export interface HicAccount { id: string; email: string; username: string }
export interface PersonalTask { id: string; title: string; description: string; createdAtUtc: string }
export interface PersonalProvider {
  id: string;
  displayName: string;
  availability: 'hosted-free' | 'offline-verification' | 'reserved-local';
  selectable: boolean;
  requiresKey: boolean;
  defaultModel: string | null;
  endpointHost: string | null;
  limitNote: string;
}
export interface PersonalJobRun {
  id: string;
  taskId: string;
  providerId: string;
  status: 'Executing' | 'Completed' | 'Failed';
  output: string | null;
  errorCode: string | null;
  createdAtUtc: string;
  completedAtUtc: string | null;
}
export interface PersonalConversation { id: string; title: string; createdAtUtc: string }
export interface NativeWorkspaceInspection {
  action: 'workspace.inspect';
  runId: string;
  checkedAtUtc: string;
  workspaceAvailable: boolean;
  gitCheckoutFound: boolean;
  solutionFound: boolean;
}

export interface LocalDiagnosticSnapshot {
  action: 'system.health';
  checkedAtUtc: string;
  controlPlane: 'ok';
  postgres: 'ok' | 'unavailable';
  redis: 'ok' | 'unavailable';
  worker: 'not-checked';
}
export interface LocalRunnerSession {
  accessToken: string;
  expiresInSeconds: number;
}
export interface LocalRunnerCapability {
  actorId: string;
  action: 'system.health';
  scope: 'control-plane:health:read';
  worker: 'not-used';
  provider: 'not-used';
}
export interface LocalHealthIntent {
  taskId: string;
  taskTitle: string;
  action: 'system.health';
  scope: 'control-plane:health:read';
  taskUpdatedAtUtc: string;
  intentDigestSha256: string;
}
export interface LocalHealthRunEvent {
  eventCode: string;
  recordedAtUtc: string;
}
export interface LocalHealthRunApproval {
  runId: string;
  taskId: string;
  action: 'system.health';
  scope: 'control-plane:health:read';
  intentDigestSha256: string;
  status: 'queued' | 'running' | 'completed' | 'expired' | 'invalidated';
}
export interface LocalHealthRunSnapshot {
  runId: string;
  taskId: string;
  action: 'system.health';
  scope: 'control-plane:health:read';
  intentDigestSha256: string;
  status: 'queued' | 'running' | 'completed' | 'expired' | 'invalidated';
  createdAtUtc: string;
  approvedAtUtc: string;
  expiresAtUtc: string;
  startedAtUtc: string | null;
  completedAtUtc: string | null;
  result: LocalDiagnosticSnapshot | null;
  events: LocalHealthRunEvent[];
}
export interface Task {
  id: string;
  title: string;
  description: string;
  status: string;
  attemptCount: number;
  result: string | null;
  errorMessage: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}
export interface Plan {
  id: string;
  projectKey: string | null;
  requestTitle: string;
  requestDescription: string | null;
  status: string;
  planSummary: string;
  createdAtUtc: string;
  updatedAtUtc: string;
}

type Guard<T> = (value: unknown) => value is T;
const object = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);
const str = (v: unknown): v is string => typeof v === 'string';
const nullable = (v: unknown): v is string | null => v === null || str(v);
const date = (v: unknown): v is string => str(v) && !Number.isNaN(Date.parse(v));
const guid = (v: unknown): v is string => str(v) && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(v);
const nativeWorkspace: Guard<NativeWorkspaceInspection> = (v): v is NativeWorkspaceInspection =>
  object(v) && v.action === 'workspace.inspect' && guid(v.runId) && date(v.checkedAtUtc) &&
  typeof v.workspaceAvailable === 'boolean' && typeof v.gitCheckoutFound === 'boolean' &&
  typeof v.solutionFound === 'boolean';
const health: Guard<Health> = (v): v is Health => object(v) && str(v.status) && str(v.service);
const localDiagnostics: Guard<LocalDiagnosticSnapshot> = (v): v is LocalDiagnosticSnapshot =>
  object(v) && v.action === 'system.health' && date(v.checkedAtUtc) &&
  v.controlPlane === 'ok' && (v.postgres === 'ok' || v.postgres === 'unavailable') &&
  (v.redis === 'ok' || v.redis === 'unavailable') && v.worker === 'not-checked';
const localRunnerSession: Guard<LocalRunnerSession> = (v): v is LocalRunnerSession =>
  object(v) && str(v.accessToken) && v.accessToken.length >= 40 && v.accessToken.length <= 64 &&
  Number.isSafeInteger(v.expiresInSeconds) && Number(v.expiresInSeconds) > 0;
const localRunnerCapability: Guard<LocalRunnerCapability> = (v): v is LocalRunnerCapability =>
  object(v) && guid(v.actorId) && v.action === 'system.health' &&
  v.scope === 'control-plane:health:read' && v.worker === 'not-used' && v.provider === 'not-used';
const localHealthIntent: Guard<LocalHealthIntent> = (v): v is LocalHealthIntent =>
  object(v) && guid(v.taskId) && str(v.taskTitle) && v.action === 'system.health' &&
  v.scope === 'control-plane:health:read' && date(v.taskUpdatedAtUtc) &&
  str(v.intentDigestSha256) && /^[0-9a-f]{64}$/.test(v.intentDigestSha256);
const localHealthEvent: Guard<LocalHealthRunEvent> = (v): v is LocalHealthRunEvent =>
  object(v) && str(v.eventCode) && date(v.recordedAtUtc);
const localHealthRunApproval: Guard<LocalHealthRunApproval> = (v): v is LocalHealthRunApproval =>
  object(v) && guid(v.runId) && guid(v.taskId) && v.action === 'system.health' &&
  v.scope === 'control-plane:health:read' && str(v.intentDigestSha256) &&
  /^[0-9a-f]{64}$/.test(v.intentDigestSha256) &&
  ['queued', 'running', 'completed', 'expired', 'invalidated'].includes(String(v.status));
const localHealthRun: Guard<LocalHealthRunSnapshot> = (v): v is LocalHealthRunSnapshot =>
  object(v) && guid(v.runId) && guid(v.taskId) && v.action === 'system.health' &&
  v.scope === 'control-plane:health:read' && str(v.intentDigestSha256) &&
  /^[0-9a-f]{64}$/.test(v.intentDigestSha256) &&
  ['queued', 'running', 'completed', 'expired', 'invalidated'].includes(String(v.status)) &&
  date(v.createdAtUtc) && date(v.approvedAtUtc) && date(v.expiresAtUtc) &&
  (v.startedAtUtc === null || date(v.startedAtUtc)) &&
  (v.completedAtUtc === null || date(v.completedAtUtc)) &&
  (v.result === null || localDiagnostics(v.result)) &&
  list(localHealthEvent)(v.events);
const task: Guard<Task> = (v): v is Task => object(v) && guid(v.id) && str(v.title) &&
  str(v.description) && str(v.status) && Number.isSafeInteger(v.attemptCount) && Number(v.attemptCount) >= 0 &&
  nullable(v.result) && nullable(v.errorMessage) && date(v.createdAtUtc) && date(v.updatedAtUtc);
const personalTask: Guard<PersonalTask> = (v): v is PersonalTask => object(v) && guid(v.id) &&
  str(v.title) && str(v.description) && date(v.createdAtUtc);
const personalProvider: Guard<PersonalProvider> = (v): v is PersonalProvider => object(v) &&
  str(v.id) && /^[a-z0-9-]{1,40}$/.test(v.id) && str(v.displayName) &&
  (v.availability === 'hosted-free' || v.availability === 'offline-verification' || v.availability === 'reserved-local') &&
  typeof v.selectable === 'boolean' && typeof v.requiresKey === 'boolean' &&
  nullable(v.defaultModel) && nullable(v.endpointHost) && str(v.limitNote) && v.limitNote.length <= 800;
const personalJobRun: Guard<PersonalJobRun> = (v): v is PersonalJobRun => object(v) && guid(v.id) &&
  guid(v.taskId) && str(v.providerId) &&
  (v.status === 'Executing' || v.status === 'Completed' || v.status === 'Failed') &&
  nullable(v.output) && nullable(v.errorCode) && date(v.createdAtUtc) &&
  (v.completedAtUtc === null || date(v.completedAtUtc));
const personalConversation: Guard<PersonalConversation> = (v): v is PersonalConversation => object(v) &&
  guid(v.id) && str(v.title) && date(v.createdAtUtc);
const plan: Guard<Plan> = (v): v is Plan => object(v) && guid(v.id) && nullable(v.projectKey) &&
  str(v.requestTitle) && nullable(v.requestDescription) && str(v.status) && str(v.planSummary) &&
  date(v.createdAtUtc) && date(v.updatedAtUtc);
const list = <T>(guard: Guard<T>): Guard<T[]> => (v): v is T[] => Array.isArray(v) && v.every(guard);
const hicAccount: Guard<HicAccount> = (v): v is HicAccount => object(v) && guid(v.id) &&
  str(v.email) && v.email.length > 0 && v.email.length <= 320 &&
  str(v.username) && v.username.length > 0 && v.username.length <= 320;
type AuthSession = { authenticated: false; user: null } | { authenticated: true; user: HicAccount };
const authSession: Guard<AuthSession> = (v): v is AuthSession => object(v) &&
  ((v.authenticated === false && v.user === null) ||
    (v.authenticated === true && hicAccount(v.user)));
const csrfResponse: Guard<{ requestToken: string }> = (v): v is { requestToken: string } =>
  object(v) && str(v.requestToken) && v.requestToken.length > 0 && v.requestToken.length <= 4096;

export class ApiError extends Error {
  constructor(public kind: 'network' | 'timeout' | 'http' | 'invalid', message: string, public status?: number,
    /** True when a write may have reached the Control Plane even though no confirmation was received. */
    public outcomeUnknown = false) {
    super(message);
    this.name = 'ApiError';
  }
}

const UNKNOWN_OUTCOME = 'The Control Plane did not confirm the request. The task may or may not have been created — check the Tasks list before submitting again.';
const SERVER_MESSAGE_MAX = 200;

async function serverMessage(response: Response): Promise<string | null> {
  try {
    const text = (await response.text()).trim();
    if (!text) return null;
    let message: unknown = text;
    if ((response.headers.get('content-type') ?? '').includes('json')) {
      const body: unknown = JSON.parse(text);
      message = object(body) ? body.error ?? body.title ?? body.detail : null;
    }
    return str(message) && message.length <= SERVER_MESSAGE_MAX && !/[\r\n]/.test(message) ? message : null;
  } catch {
    return null;
  }
}

async function createTask(input: CreateTaskInput, timeoutMs = 15000): Promise<Task> {
  const validation = validateCreateTask(input);
  if (!validation.ok) throw new ApiError('invalid', validation.error);
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    let response: Response;
    try {
      response = await fetch('/api/tasks', {
        method: 'POST',
        signal: controller.signal,
        cache: 'no-store',
        credentials: 'omit',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json', [COMMAND_CENTER_HEADER]: COMMAND_CENTER_HEADER_VALUE },
        body: JSON.stringify(validation.value),
      });
    } catch {
      throw new ApiError(controller.signal.aborted ? 'timeout' : 'network', UNKNOWN_OUTCOME, undefined, true);
    }
    if (!response.ok) {
      const proxyError = response.headers.get('X-HIC-Proxy-Error');
      if (proxyError === 'unreachable') throw new ApiError('network', 'Control Plane is unreachable. No task was created.');
      if (proxyError === 'timeout') throw new ApiError('timeout', UNKNOWN_OUTCOME, response.status, true);
      if (proxyError === 'interrupted') throw new ApiError('network', UNKNOWN_OUTCOME, response.status, true);
      const detail = await serverMessage(response);
      const source = proxyError === 'rejected' ? 'The local proxy rejected the request' : 'Control Plane returned';
      // A 5xx from the Control Plane may have occurred after the insert, so it is also treated as uncertain.
      const uncertain = proxyError !== 'rejected' && response.status >= 500;
      const summary = proxyError === 'rejected' ? `${source} (HTTP ${response.status})` : `${source} HTTP ${response.status}`;
      throw new ApiError('http', uncertain ? `${summary}. ${UNKNOWN_OUTCOME}` : `${summary}${detail ? `: ${detail}` : '.'} No task was created.`,
        response.status, uncertain);
    }
    let data: unknown;
    try {
      data = await response.json();
    } catch {
      throw new ApiError('invalid', `Control Plane returned an unreadable response. ${UNKNOWN_OUTCOME}`, response.status, true);
    }
    if (response.status !== 201 || !task(data) || data.status !== 'Draft') {
      throw new ApiError('invalid', `Control Plane response does not match the expected Draft task contract. ${UNKNOWN_OUTCOME}`,
        response.status, true);
    }
    return data;
  } finally {
    clearTimeout(timer);
  }
}

async function get<T>(path: string, guard: Guard<T>, timeoutMs = 8000): Promise<T> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    let response: Response;
    try {
      response = await fetch(`/api${path}`, { method: 'GET', signal: controller.signal, cache: 'no-store' });
    } catch {
      throw new ApiError(controller.signal.aborted ? 'timeout' : 'network',
        controller.signal.aborted ? 'Control Plane request timed out.' : 'Control Plane is unreachable.');
    }
    if (!response.ok) {
      const proxyError = response.headers.get('X-HIC-Proxy-Error');
      if (proxyError === 'unreachable') throw new ApiError('network', 'Control Plane is unreachable.');
      if (proxyError === 'timeout') throw new ApiError('timeout', 'Control Plane request timed out.');
      throw new ApiError('http', `Control Plane returned HTTP ${response.status}.`, response.status);
    }
    let data: unknown;
    try {
      data = await response.json();
    } catch {
      if (controller.signal.aborted) throw new ApiError('timeout', 'Control Plane request timed out.');
      throw new ApiError('invalid', 'Control Plane returned invalid JSON.');
    }
    if (!guard(data)) throw new ApiError('invalid', 'Control Plane response does not match the expected contract.');
    return data;
  } finally {
    clearTimeout(timer);
  }
}

async function authRequest(path: string, method: 'GET' | 'POST', expectedStatus: number,
  body?: unknown, csrfToken?: string, timeoutMs = 8000): Promise<unknown> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    let response: Response;
    try {
      response = await fetch(`/api${path}`, {
        method,
        signal: controller.signal,
        cache: 'no-store',
        credentials: 'include',
        headers: {
          Accept: 'application/json',
          ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
          ...(csrfToken ? { 'X-HIC-CSRF': csrfToken } : {}),
        },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
    } catch {
      throw new ApiError(controller.signal.aborted ? 'timeout' : 'network',
        controller.signal.aborted ? 'Authentication request timed out.' : 'Authentication service is unreachable.');
    }
    if (response.status !== expectedStatus) {
      const proxyError = response.headers.get('X-HIC-Proxy-Error');
      if (proxyError === 'unreachable')
        throw new ApiError('network', 'Authentication service is unreachable.', response.status);
      if (proxyError === 'timeout')
        throw new ApiError('timeout', 'Authentication request timed out.', response.status);
      if (proxyError === 'interrupted')
        throw new ApiError('network', 'Authentication request was interrupted.', response.status);
      if (await serverMessage(response) === 'provider-quota-exceeded')
        throw new ApiError('http', 'provider-quota-exceeded', response.status);
      throw new ApiError('http', `Authentication request returned HTTP ${response.status}.`, response.status);
    }
    if (expectedStatus === 204) return null;
    try {
      return await response.json();
    } catch {
      throw new ApiError('invalid', 'Authentication service returned invalid JSON.', response.status);
    }
  } finally {
    clearTimeout(timer);
  }
}

async function getCsrfToken(): Promise<string> {
  const response = await authRequest('/auth/csrf', 'GET', 200);
  if (!csrfResponse(response)) throw new ApiError('invalid', 'CSRF response did not match its contract.');
  return response.requestToken;
}

async function currentUser(): Promise<HicAccount | null> {
  const session = await authRequest('/auth/session', 'GET', 200);
  if (!authSession(session)) throw new ApiError('invalid', 'Session response did not match its contract.');
  if (!session.authenticated) return null;

  const account = await authRequest('/account/me', 'GET', 200);
  if (!hicAccount(account) || account.id.toLowerCase() !== session.user.id.toLowerCase())
    throw new ApiError('invalid', 'Account response did not match the current session.');
  return account;
}

async function login(identifier: string, password: string): Promise<void> {
  if (!identifier || identifier.length > 320 || !password || password.length > 1024)
    throw new ApiError('invalid', 'Enter a valid email or username and password.');
  const csrfToken = await getCsrfToken();
  const response = await authRequest('/auth/login', 'POST', 200, { identifier, password }, csrfToken);
  if (!authSession(response) || !response.authenticated)
    throw new ApiError('invalid', 'Login response did not match its contract.');
}

async function register(token: string, username: string, password: string): Promise<void> {
  const body = { token, username, password };
  if (!/^[A-Za-z0-9+/]{43}=$/.test(token) || !username.trim() ||
      username.length > 64 || username.includes('@') || password.length < 12 || password.length > 1024 ||
      !registrationPasswordFitsLogin(password) ||
      new TextEncoder().encode(JSON.stringify(body)).length > 8192)
    throw new ApiError('invalid', 'Registration could not be completed.');
  const csrf = await getCsrfToken();
  await authRequest('/auth/register', 'POST', 204, body, csrf);
}

// API proposal for #148; absent backend routes must never be treated as delivered mail.
async function requestPasswordReset(identifier: string): Promise<void> {
  const value = identifier.trim();
  if (!value || value.length > 320) throw new ApiError('invalid', 'Enter an account email or username.');
  const csrf = await getCsrfToken();
  await authRequest('/auth/password/forgot', 'POST', 202, { identifier: value }, csrf);
}

async function completePasswordReset(token: string, newPassword: string): Promise<void> {
  if (!/^[A-Za-z0-9+/=_-]{40,256}$/.test(token) || newPassword.length < 12 || newPassword.length > 1024)
    throw new ApiError('invalid', 'Invalid reset token or password.');
  const csrf = await getCsrfToken();
  await authRequest('/auth/password/reset', 'POST', 204, { token, newPassword }, csrf);
}

async function logout(): Promise<void> {
  const csrfToken = await getCsrfToken();
  await authRequest('/auth/logout', 'POST', 204, undefined, csrfToken);
}

async function personalTasks(): Promise<PersonalTask[]> {
  const result = await authRequest('/personal/tasks', 'GET', 200);
  if (!list(personalTask)(result)) throw new ApiError('invalid', 'Personal task list has an unexpected format.');
  return result;
}

async function personalTaskDetail(id: string): Promise<PersonalTask> {
  if (!guid(id)) throw new ApiError('invalid', 'Invalid personal task identifier.');
  const result = await authRequest(`/personal/tasks/${id}`, 'GET', 200);
  if (!personalTask(result) || result.id.toLowerCase() !== id.toLowerCase())
    throw new ApiError('invalid', 'Personal task response has an unexpected format.');
  return result;
}

async function personalProviders(): Promise<PersonalProvider[]> {
  const result = await authRequest('/personal/providers', 'GET', 200);
  if (!list(personalProvider)(result)) throw new ApiError('invalid', 'Provider list has an unexpected format.');
  return result;
}

async function personalJobRuns(taskId: string): Promise<PersonalJobRun[]> {
  if (!guid(taskId)) throw new ApiError('invalid', 'Invalid personal task identifier.');
  const result = await authRequest(`/personal/tasks/${taskId}/runs`, 'GET', 200);
  if (!list(personalJobRun)(result) || result.some(run => run.taskId.toLowerCase() !== taskId.toLowerCase()))
    throw new ApiError('invalid', 'Personal job list has an unexpected format.');
  return result;
}

async function startPersonalJob(taskId: string, providerId: string, apiKey?: string): Promise<PersonalJobRun> {
  if (!guid(taskId) || !/^[a-z0-9-]{1,40}$/.test(providerId))
    throw new ApiError('invalid', 'Choose a listed provider.');
  const trimmed = apiKey?.trim() ?? '';
  const supplied = trimmed !== '';
  const body = supplied ? { providerId, apiKey: requireHostedKey(trimmed) } : { providerId };
  const csrf = await getCsrfToken();
  const result = await authRequest(`/personal/tasks/${taskId}/runs`, 'POST', 201, body, csrf, supplied ? 35000 : 8000);
  if (!personalJobRun(result) || result.taskId.toLowerCase() !== taskId.toLowerCase() || result.providerId !== providerId)
    throw new ApiError('invalid', 'Personal job response has an unexpected format.');
  return result;
}

function requireHostedKey(apiKey: string): string {
  if (!/^[\x21-\x7e]{16,512}$/.test(apiKey))
    throw new ApiError('invalid', 'Enter a valid provider key, or leave it empty. It is not saved.');
  return apiKey;
}

async function createPersonalTask(title: string, description: string): Promise<PersonalTask> {
  if (!title.trim() || title.length > 200 || description.length > 8000 ||
      new TextEncoder().encode(JSON.stringify({ title, description })).length > 16384)
    throw new ApiError('invalid', 'Enter a valid title and description within the request size limit.');
  const csrf = await getCsrfToken();
  try {
    const result = await authRequest('/personal/tasks', 'POST', 201, { title, description }, csrf);
    if (!personalTask(result)) throw new ApiError('invalid', 'Personal task response has an unexpected format.');
    return result;
  } catch (reason) {
    if (reason instanceof ApiError && (reason.kind !== 'http' || (reason.status !== undefined && reason.status >= 500)))
      throw new ApiError(reason.kind, 'Creation could not be confirmed. Refresh the list before trying again.', reason.status, true);
    throw reason;
  }
}

async function personalConversations(): Promise<PersonalConversation[]> {
  const result = await authRequest('/personal/conversations', 'GET', 200);
  if (!list(personalConversation)(result))
    throw new ApiError('invalid', 'Personal conversation list has an unexpected format.');
  return result;
}

async function personalConversationDetail(id: string): Promise<PersonalConversation> {
  if (!guid(id)) throw new ApiError('invalid', 'Invalid personal conversation identifier.');
  const result = await authRequest(`/personal/conversations/${id}`, 'GET', 200);
  if (!personalConversation(result) || result.id.toLowerCase() !== id.toLowerCase())
    throw new ApiError('invalid', 'Personal conversation response has an unexpected format.');
  return result;
}

async function createPersonalConversation(title: string): Promise<PersonalConversation> {
  if (!title.trim() || title.length > 200 ||
      new TextEncoder().encode(JSON.stringify({ title })).length > 4096)
    throw new ApiError('invalid', 'Enter a conversation title of at most 200 characters within the request size limit.');
  const csrf = await getCsrfToken();
  try {
    const result = await authRequest('/personal/conversations', 'POST', 201, { title }, csrf);
    if (!personalConversation(result))
      throw new ApiError('invalid', 'Personal conversation response has an unexpected format.');
    return result;
  } catch (reason) {
    if (reason instanceof ApiError && (reason.kind !== 'http' || (reason.status !== undefined && reason.status >= 500)))
      throw new ApiError(reason.kind, 'Conversation creation could not be confirmed. Refresh the list before trying again.', reason.status, true);
    throw reason;
  }
}

async function localRunnerRequest<T>(
  path: string, guard: Guard<T>, token: string, method: 'GET' | 'POST',
  body?: unknown, expectedStatus = 200, timeoutMs = 15000,
): Promise<T> {
  if (!token || token.length > 128) throw new ApiError('invalid', 'Local runner session is unavailable.');
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    let response: Response;
    try {
      response = await fetch(`/api/local-runner${path}`, {
        method, signal: controller.signal, cache: 'no-store', credentials: 'omit',
        headers: {
          Accept: 'application/json',
          'X-HIC-Request': 'local-runner',
          Authorization: `Bearer ${token}`,
          ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
        },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
    } catch {
      throw new ApiError(controller.signal.aborted ? 'timeout' : 'network',
        'The local runner did not confirm the request.', undefined, method === 'POST');
    }
    if (response.status !== expectedStatus) {
      const message = response.status === 401 ? 'The local runner session is invalid or expired.'
        : response.status === 503 ? 'The local runner is not registered or its approved schema is unavailable.'
          : response.status === 409 ? 'The task or approved run is no longer eligible.'
            : `The local runner returned HTTP ${response.status}.`;
      throw new ApiError('http', message, response.status, method === 'POST' && response.status >= 500);
    }
    let data: unknown;
    try { data = await response.json(); }
    catch { throw new ApiError('invalid', 'The local runner response was not valid JSON.', response.status, method === 'POST'); }
    if (!guard(data)) throw new ApiError('invalid', 'The local runner response did not match its contract.', response.status, method === 'POST');
    return data;
  } finally {
    clearTimeout(timer);
  }
}

async function createLocalRunnerSession(bootstrapToken: string): Promise<LocalRunnerSession> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 8000);
  try {
    const response = await fetch('/api/local-runner/session', {
      method: 'POST', signal: controller.signal, cache: 'no-store', credentials: 'omit',
      headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-HIC-Request': 'local-runner' },
      body: JSON.stringify({ bootstrapToken }),
    }).catch(() => { throw new ApiError(controller.signal.aborted ? 'timeout' : 'network', 'Local runner registration is unavailable.'); });
    if (response.status !== 200) {
      throw new ApiError(response.status === 401 ? 'http' : 'network',
        response.status === 503 ? 'Local runner registration or schema is unavailable.' : 'Local runner registration was rejected.',
        response.status);
    }
    const data: unknown = await response.json().catch(() => null);
    if (!localRunnerSession(data)) throw new ApiError('invalid', 'Local runner session response did not match its contract.');
    return data;
  } finally {
    clearTimeout(timer);
  }
}

async function inspectNativeWorkspace(timeoutMs = 8000): Promise<NativeWorkspaceInspection> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    let response: Response;
    try {
      response = await fetch('/api/native/actions', {
        method: 'POST', signal: controller.signal, cache: 'no-store', credentials: 'omit',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-HIC-Request': 'native-action' },
        body: JSON.stringify({ action: 'workspace.inspect' }),
      });
    } catch {
      throw new ApiError(controller.signal.aborted ? 'timeout' : 'network', 'Native host is unavailable.');
    }
    if (!response.ok) throw new ApiError('http', 'Native host rejected the read-only action.', response.status);
    let body: unknown;
    try { body = await response.json(); }
    catch { throw new ApiError('invalid', 'Native host response was not valid JSON.'); }
    if (!nativeWorkspace(body)) throw new ApiError('invalid', 'Native host response did not match the expected contract.');
    return body;
  } finally { clearTimeout(timer); }
}

export const api = {
  currentUser,
  personalTasks,
  personalTaskDetail,
  personalProviders,
  personalJobRuns,
  startPersonalJob,
  personalConversations,
  personalConversationDetail,
  createPersonalConversation,
  createPersonalTask,
  login,
  register,
  logout,
  requestPasswordReset,
  completePasswordReset,
  inspectNativeWorkspace,
  createLocalRunnerSession,
  localRunnerCapabilities: (token: string) =>
    localRunnerRequest('/capabilities', localRunnerCapability, token, 'GET'),
  localHealthIntent: (taskId: string, token: string) => {
    if (!guid(taskId)) return Promise.reject(new ApiError('invalid', 'Invalid task identifier.'));
    return localRunnerRequest(`/tasks/${taskId}/intent`, localHealthIntent, token, 'GET');
  },
  approveLocalHealthRun: (taskId: string, intentDigestSha256: string, token: string) => {
    if (!guid(taskId) || !/^[0-9a-f]{64}$/.test(intentDigestSha256))
      return Promise.reject(new ApiError('invalid', 'Invalid local run approval intent.'));
    return localRunnerRequest(`/tasks/${taskId}/approve`, localHealthRunApproval, token, 'POST',
      { intentDigestSha256 }, 202);
  },
  executeLocalHealthRun: (runId: string, token: string) => {
    if (!guid(runId)) return Promise.reject(new ApiError('invalid', 'Invalid local run identifier.'));
    return localRunnerRequest(`/runs/${runId}/execute`, object, token, 'POST');
  },
  localHealthRun: (runId: string, token: string) => {
    if (!guid(runId)) return Promise.reject(new ApiError('invalid', 'Invalid local run identifier.'));
    return localRunnerRequest(`/runs/${runId}`, localHealthRun, token, 'GET');
  },
  health: () => get('/health', health),
  localDiagnostics: () => get('/diagnostics/local', localDiagnostics),
  tasks: () => get('/tasks', list(task)),
  task: (id: string) => {
    if (!guid(id)) return Promise.reject(new ApiError('invalid', 'Invalid task identifier.'));
    return get(`/tasks/${id}`, task);
  },
  plans: () => get('/plans', list(plan)),
  createTask,
};
