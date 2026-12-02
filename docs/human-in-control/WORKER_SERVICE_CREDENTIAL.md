# Worker service credential (status-only) — ADR and runbook

**Status:** Implemented in PR #270 (fixes #268). Owner decisions of 2 December 2026: the Worker uses its own
non-expiring, status-only service identity (separate from operator sessions), and `POST /tasks/{id}/retry` and all
`/plans*` endpoints are removed.

## Decision

| Endpoint | Accepted credential |
|---|---|
| `POST /tasks/{id}/approve` | Operator session only (`/local-runner/session` exchange of `HIC_LOCAL_OPERATOR_TOKEN`) |
| `POST /tasks/{id}/status` | **Worker service credential only** (`HIC_WORKER_SERVICE_TOKEN`); operator sessions are rejected |
| `POST /tasks/{id}/retry`, `GET /plans`, `POST /plans/generate`, `POST /plans/{id}/approve` | Removed — `404` |

The Worker service credential authorizes nothing else. It is not an operator session, cannot approve tasks, cannot
open a Local Runner session and is ignored by `/personal/*`. The `execution_plans` table is intentionally left in
place (no destructive schema change); only the HTTP surface and its dead code were removed.

## Why not an operator session for the Worker

Operator sessions are in-memory and last 15 minutes. After expiry or a Control Plane restart the Worker received
`401` (a permanent failure) and tasks stalled. A long-lived operator session would instead hand the Worker approval
authority. A separate, status-only, non-expiring credential survives restarts without widening the Worker's authority.

## Configuration

* `HIC_WORKER_SERVICE_TOKEN` — base64 of 32 random bytes (`openssl rand -base64 32`), set identically on the Control
  Plane and the Worker through the environment (local `.env` is git-ignored). Never commit a real value, never write
  it to logs, issues or PRs.
* Control Plane: only a SHA-256 digest is held in memory; comparison is constant-time
  (`CryptographicOperations.FixedTimeEquals`). Unset or malformed ⇒ fail-closed: `POST /tasks/{id}/status` returns
  `503` and startup logs an error naming the variable (never the value).
* Worker: sends the value as `Authorization: Bearer …` on status writes only (never on other requests). If it is not
  set, startup logs `CONFIGURATION ERROR: HIC_WORKER_SERVICE_TOKEN is not set…`; every refused status write
  (`503` Control Plane unconfigured / `401` Worker value missing or mismatched) is logged as a configuration error
  instead of the task silently stalling.
* `docker-compose.yml` passes the variable to `control-plane` and `agent-worker` (empty default ⇒ fail-closed);
  `deploy/hic-managed/compose.yaml` passes it to the Control Plane only (the managed stack has no Worker);
  `deploy/hic-runtime-test/compose.json` contains only dedicated environment references. The harness generates
  independent 32-byte random Base64 Worker/operator tokens on each invocation and passes them temporarily through
  the Compose process environment, restoring previous values afterwards. Separate staged invocations reuse the
  owned Control Plane container's credentials only after ownership, network and configuration checks; an existing
  Worker's credential must match. Values are never logged or written to state/generated Compose files; container
  environment metadata still contains them. Existing projects with the old fixed-token configuration are rejected;
  use a fresh isolated project rather than adopting those credentials.

## Rotation

Generate a new value, set it on both services, restart both. There is one active value; there is no expiry, so rotate
after any suspected exposure. An in-flight status write during rotation fails with `401`/`503` and is logged.

## Known limits

`POST /tasks/{id}/executions/claim` is still unauthenticated worker-facing surface (R2); it is outside this change.
