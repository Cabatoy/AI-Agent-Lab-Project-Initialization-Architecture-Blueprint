# Agent budget and task governance — Paperclip / Amazon Ergo reference (v0.1)

Owner-requested, documentation-only working protocol, 2026-12-10. Complements existing repository instructions and the ECC token-efficiency pilot (if present). Read only for task coordination, budget planning, model selection or runaway execution. This is not a runtime dependency, an installation, a scheduler or a grant of additional permissions. Existing approval, security, test, branch and data-handling requirements prevail.

## Reuse the useful principles from Paperclip
- One task, one accountable execution owner. Check existing issues, PRs and active branches before claiming work; avoid overlapping changes. Use the existing authoritative task/lease mechanism if available; never treat a text note as an atomic lock. If ownership is ambiguous, report it and do not start conflicting work.
- Define acceptance criteria, estimated usage, maximum authorized spend/time/retries and required approvals before expensive or parallel work. No paid work without existing explicit authorization. If budgets are unknown, use already-authorized resources only and stop before additional spend. Avoid launching duplicate agents or unnecessary recurring runs.
- Where a real budget service exists, atomically reserve estimated cost before dispatch across all applicable scopes, reconcile with actual metered spend, release reservation only on confirmed completion/cancellation, and block dispatch when capacity is insufficient. Unknown usage must not be counted as zero. A reservation cannot guarantee a hard provider-side cap; enforce provider/output limits and cancellation independently where supported. Manual agents must report that automated enforcement is unavailable.
- Use an approved shared task record for brief durable checkpoints: issue/PR, branch, owner, state, actual evidence, remaining work and next action. Resume only after verifying state and ownership; never imply automatic background execution or enable a heartbeat just because the reference platform supports it.
- Track input/output/cache/reasoning tokens where exposed, billed credits/cost, wall time and all retries/review runs per accepted task. Keep subscription quotas separate from tokens. Prefer existing deterministic tools and narrow context; use ECC rules if available. Do not log secrets or private payloads.

## Amazon Ergo 1.0 — optional provider candidate, not enabled
Official launch 2026-12-01; text-in/text-out, 1.1T total / 55B active parameters, 1M context, up to 128K output. AWS publishes >400 output tokens/s on Bedrock; not a measured result in this project. Open weights under Amazon's specific open-weights license/AUP, not automatically Apache/MIT. Full weights are impractical for our ordinary single-workstation deployment; don't download them or provision accelerators.
- AWS Bedrock global cross-region standard price (USD per 1M tokens as of 2026-12-10): input 1, output 3, cache read 0.03, cache write 1.25 (30-min TTL); verify current pricing before any use. Example 100k uncached input + 20k output = $0.16 excluding other calls, infrastructure and retries. No free entitlement assumed.
- Bedrock model ID amazon.ergo-1.0; global inference ID global.amazon.ergo-1.0. US geographic profile is available only from listed US source regions; Stockholm eu-north-1 offers global cross-region inference, not EU-only/in-region inference. Zero data retention/operator access claims do not establish geographic residency. Verify data classification, provider terms, routing, credentials and owner approval before transmitting anything; never send secrets or personal data.
- AWS documents compatibility with Codex/Kiro/OpenCode and Claude Code via LiteLLM proxy. Do not assume GitHub Copilot/Grok support arbitrary model endpoints. Do not alter subscription, provider, AWS IAM, proxy, deployment or runtime configuration. Existing free/local model priorities remain.
- If an explicitly approved future evaluation is needed, use synthetic or public tasks only, same tests and matched scope versus existing approved agents; bound context/output/retries and cost; compare total cost per accepted task, latency, correctness and tool-call reliability, including unsuccessful work. Large context is not a reason to load entire repositories. No inferred savings, no automatic fallback.

## References
- Paperclip: https://github.com/paperclipai/paperclip
- Budget scopes, reserves and stops: https://github.com/paperclipai/paperclip/blob/master/docs/guides/board-operator/costs-and-budgets.md
- License: https://github.com/paperclipai/paperclip/blob/master/LICENSE (MIT; inspect individual dependencies and pin revision before any future import).
- Amazon announcement and license link: https://www.aboutamazon.com/amazon-ergo
- AWS model card (API, pricing, regions and capabilities): https://docs.aws.amazon.com/bedrock/latest/userguide/model-card-amazon-ergo-1-0.html
- ECC pilot reference: .agents/skills/ecc-token-efficiency/SKILL.md (may be on a separate unmerged branch).

No upstream code vendored, no agents started, no integration activated, no paid calls performed. Any implementation or provider activation requires separate scoped approval and evidence.

## HIC-specific design reference
Compare Paperclip against existing Control Plane, task ownership/fencing, persistent memory, permission checks, and budget/approval contracts before proposing anything new. Keep GitHub and provider-neutral execution boundaries; don't revive retired Developer Relay or replace HIC with a second orchestrator. Evaluate idempotent settlement, concurrent reservation races, crash recovery, unknown usage and stale ownership using synthetic tests only in a separately approved change. HIC's product budget enforcement belongs in the existing architecture, not in a parallel Node service. Relate to #295 and existing portability work. No live runtime or AWS changes.
