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

Task claims, lease renewal, event deduplication, and handover currently remain
contract requirements. Until a shared durable implementation is verified,
competing automated coordinators must not be enabled.
