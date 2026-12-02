# Provider-neutral development contracts

These files define repository-controlled contracts for developing HIC with any
compatible agent. They are not an agent runtime, scheduler, credential store,
or claim database.

## Files

- `agent-contract.v1.json` defines the identity, externally referenced
  credentials, capabilities, task claim, status, heartbeat, and handover
  payloads.
- `automation-policy.v1.yaml` defines portable task-selection, retry, review,
  safety, and handover rules.

The policy deliberately separates rules from the platform that executes them.
An agent must report unsupported capabilities instead of emulating them or
claiming success. Credential references identify an external secret mechanism;
secret values must never be written to these files, issues, pull requests,
logs, or project memory.

## Verification status

The offline contract tests validate the checked-in shape and safety invariants
without a paid AI subscription or outbound provider call. They do not prove
that GitHub, an agent provider, a scheduler, or a durable shared claim store
will execute the policy. Those integrations remain explicitly unverified until
an independent implementation is tested.

`tools/portable-dev/coordination.py` is an offline SQLite-backed reference
implementation for exclusive claims, lease renewal, expiry-based recovery,
event recording, and terminal handover states. The same event id with the same
canonical payload and issue is an idempotent no-op. The same event id with a
different payload or issue raises `EventConflict` and does not change the
stored event. That conflict is the offline equivalent of HTTP 409. Exception
text and logs from this reference omit lease identifiers and fencing material.
It is not a production service or a permission grant. Until a shared deployment is
approved and verified, competing automated coordinators must not be enabled.
An active claim is renewed only by the same agent and lease token. Tokens are
never reused, including after expiry or reassignment. A released task may be
claimed again with a fresh token. Completed tasks are terminal. Ordinary claims
reject blocked tasks. An explicit `reopen_blocked()` call records recovery
evidence and acquires a fresh lease in one transaction.

The recovery evidence reference is for audit. A future adapter must verify
operator authorization and validate a redacted evidence reference before
calling `reopen_blocked()`.
