# Portable development handover

This is a proposed workflow for an approved operator or development agent. It applies to repository maintenance. Product execution and its approval boundaries are described in [Architecture](ARCHITECTURE.md) and [AgentBridge](AGENT_BRIDGE.md).

## Start from repository state

1. Read the issue, its comments, and linked pull requests. Check the current default-branch commit, branch rules, and existing assignments before taking a task. Use [Roadmap](ROADMAP.md) for context and the latest dated owner decision for scope and priority.
2. Record the issue, base commit, intended changes, validation, and unresolved dependencies. Follow repository instructions and applicable approval rules. When instructions disagree, stop the affected action until the scope or approval is clear.
3. Use the least privileges required for each action. Read-only access can inspect and prepare work. A bot assignment, branch write, or pull request requires the corresponding authorized capability. Deployment, live migrations, paid calls, secret access, and corporate resources require separate authorization. Keep authorization and credentials outside the handover record.

## Claim and resume work

- Use one issue number per development slice. Before writing or assigning, reread the issue, assignments, open pull requests, and current agent state when available. Adopt an existing branch or PR only when explicitly authorized. If the task has already been claimed or attribution is unclear, skip the write and work on an independent task.
- Record the issue, claimant, base SHA, branch, draft PR URL, current head SHA, and validation links as they become available. These fields form the portable queue record. Store only references and redacted evidence. Record the observation time and identify any unknown fields.
- Deduplicate failures by PR, head SHA, and check or job. On an ambiguous write result, reread GitHub state before retrying. For access or capacity uncertainty, leave the assignment unchanged. Record blockers once with a concrete condition for resumption.
- A handover recipient rereads GitHub and compares the issue, branch, and head to the record. If the head changed, inspect the new diff and use only verification tied to the new head. A draft, unresolved review finding, missing required check, or unverified branch rule blocks merge.

## Cold-start verification

Use synthetic issue records and a mock repository adapter with outbound access disabled. Exercise these cases before enabling automated writes.

| Fixture | Expected action |
| --- | --- |
| An unassigned issue has no linked branch or PR and the adapter is read-only | Prepare a plan and report the missing write capability. |
| A draft PR already covers the issue | Resume only with explicit permission. Create no duplicate branch, PR, or assignment. |
| The write response is lost and a matching PR exists on reread | Record the existing PR. Issue no second create call. |
| A handover points to a different head from the current PR | Discard the prior head's verification for merge purposes. |
| Agent capacity or branch rules cannot be confirmed | Defer the affected action and record what must be verified. |

Record the adapter, fixture IDs, observed result, and tested commit. The cases above are acceptance criteria for the later mock run.
