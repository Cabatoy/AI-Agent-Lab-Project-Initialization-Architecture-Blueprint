---
name: ecc-token-efficiency
description: Token-first, provider-neutral coding and research workflow adapted from ECC; use for scoped tasks, long sessions, cost-sensitive LLM work, and agent handover.
---

# ECC-inspired token efficiency (v0.1 pilot)

This is a locally authored, compact adaptation, not the upstream ECC distribution or a plugin installation. It is a project-level working method, not authority to execute unrelated work. Load this single file on demand; existing repository instructions, user decisions, tests, security and approval gates take precedence. No global auto-loading or model switching is required.

## Working rules
1. Verify repository, branch, working tree and task scope. Read mandatory entry-point instructions and only the relevant status, interfaces, tests and nearby code. Search existing implementations before adding code or dependencies; avoid repeated repository-wide scans and full-file dumps.
2. Plan proportionately: for a routine change, use a brief checklist; for a risky change, identify acceptance criteria, required approvals and evidence. Make the smallest correct change, reuse existing code and retain security, accessibility, validation and required tests.
3. Use deterministic tools first (search, diff, lint, typecheck, targeted tests). Limit tool results to useful evidence, batch related read-only queries when supported, reuse earlier verified results while still checking freshness. Avoid redundant agent delegations and giant reports.
4. At a natural phase boundary or genuine context pressure, checkpoint the task, decisions, modified paths, test evidence, blockers and next action. Compact or start a fresh session only where the actual harness supports it, and preserve required project documentation. Never claim compaction happened without evidence.
5. Prefer the cheapest already-authorized capable model for simple work only if the harness permits selection. Escalate for complexity or security within existing approvals. Do not change providers, enable paid calls or install tools just because ECC suggests them. Reuse valid cache entries keyed by version, inputs and relevant configuration; never cache secrets or mix tenant data.
6. After a failed attempt, inspect the error and make a meaningful correction. After two unsuccessful equivalent retries, stop repeating the same method and checkpoint the blocker; continue independent in-scope work if useful. No unbounded loops.
7. Record reusable lessons as concise, project-scoped, reviewed notes; never capture full chat transcripts or auto-promote instructions, hooks or skills. Do not weaken security, approvals, tests or correctness for token savings.
8. Finish with short evidence: change, paths, tests actually run/results, PR/commit if applicable, blockers, and measured usage if available. Required durable handover remains mandatory.

## Project-specific guardrails
- Preserve HIC's Control Plane, execution approval, user isolation, provider neutrality and retired Developer Relay boundary. Start with AGENTS.md and its required continuity documents; reconcile current evidence rather than treating old context as runtime state.
- Do not change routing, runtime, infrastructure or execution permissions merely to apply this development skill. Relate evaluation to #295 and #136. If portability contracts are affected, run the repository's required tests. Documentation language and review requirements remain authoritative.

## Measurement and rollout
Compare equivalent tasks from equivalent commits using the same model/harness and comparable cache conditions. Count input/output/cache/reasoning/tool/subagent/retry usage where exposed; report unavailable metrics as unavailable, not zero. Measure cost/credits and elapsed time per accepted passing task, including rework. Provider request quotas are not token counts. Suggested pilot goal: at least 15% median reduction with no quality/security/test regression; this is a target, not a verified result. Record actual evidence before widening adoption. Revert this documentation commit if it harms workflow. No automatic installation, hooks, network scanners, external telemetry, background learning, new paid services, deployment or merge is authorized by this skill.

## Upstream references (reviewed 2026-12-10)
- ECC (MIT): https://github.com/affaan-m/ECC
- Strategic compaction: https://github.com/affaan-m/ECC/blob/main/skills/strategic-compact/SKILL.md
- Cost-aware pipelines: https://github.com/affaan-m/ECC/blob/main/skills/cost-aware-llm-pipeline/SKILL.md
- Continuous learning: https://github.com/affaan-m/ECC/blob/main/skills/continuous-learning-v2/SKILL.md (concept only; no hooks or observation capture enabled)
- AgentShield: https://github.com/affaan-m/agentshield (optional future evaluation only)
- Search-first, content-hash cache and minimum-diff principles are local working rules in this adaptation; no upstream skill file is vendored. Before any future upstream import, pin revision, inspect license and scripts, preserve required notices and seek authorization for installation.

No executable code or third-party payload is included. No native skill-discovery support is assumed: manually read this file if the current agent cannot discover it.
