# HIC — Universal development entry point

## Start here

This repository is the source of truth for HIC development, independent of any AI vendor, account, conversation history, or developer workstation. The legacy local Developer Relay is retired by owner decision; see [#242](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/242). Do not reintroduce it. Product AgentBridge, Worker, Control Plane and execution approval boundaries are separate and must be preserved.

Read [development continuity](docs-md/development-continuity.md), then the [handoff](docs-md/continuation.md), [vision](docs-md/00-project-vision.md), [principles](docs-md/01-architecture-principles.md), [decisions](docs-md/02-current-decisions.md), [open questions](docs-md/03-open-questions.md), [roadmap](docs-md/05-implementation-roadmap.md), [README](README.md), and [existing safety and development instructions](.github/copilot-instructions.md). Inspect the live default branch, open issues, open PRs, CI and actual execution capabilities before choosing work. Historical documents are evidence, not current runtime status.

The provider-neutral machine-readable contracts are in
[contracts/development](contracts/development/README.md). Run
`python3 -m unittest tests/portability_contract_tests.py` after changing
those contracts or their governing documentation.

For AWS sandbox access and browser testing from Windows, follow the
[HIC AWS sandbox runbook](docs-md/aws-sandbox-runbook.md).

## Authority and safety

- Current explicit owner decisions and approved repository policy control scope. Preserve restrictive safety/approval gates; if older instructions conflict, document the discrepancy and seek resolution rather than silently broadening permissions.
- No corporate resources, production deployment, live migration, external data deletion, new paid infrastructure or secret disclosure. No real agent execution or runtime enablement without the existing required approval.
- Work only in the personal HIC repository. Use least-privilege credentials supplied outside Git; never commit, print, or request raw secrets in issue/PR text.
- Use isolated branches, small changes, tests, and PR review. Required CI must pass for the exact head; missing checks are not success. Never bypass protections or force-push shared branches.
- Report actual evidence, not inferred execution. Distinguish confirmed facts, proposals, blockers and untested claims.

## Current priority

Owner decision dated 2026-12-01: prioritize [#243 — platform-independent development](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/243) and [#242 — legacy Relay retirement](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/242). Do not start unrelated MVP work until the portability gate is approved. Preserve existing work; no destructive cancellation. Existing agent jobs are not assumed stopped by this file.

A provider with insufficient capabilities must report the missing capability; never pretend an API credential alone grants terminal, GitHub writes, scheduling or execution. See the continuity contract for onboarding and handover. No provider-specific tool is required by this entry point.

## Agent Reach (external research — required)

- Use the `agent-reach` skill (`.github/skills/agent-reach/SKILL.md`) for read-only lookups outside this repo:
  GitHub repos/issues/PRs, web pages, YouTube subtitles, Reddit and the other listed channels.
  It is required whenever built-in search/fetch is unavailable, blocked or incomplete, and for
  platforms built-in tools cannot read. Project use cases, install and rules: `docs-md/agent-reach.md`.
- Read-only; never log in for the owner or handle credentials; stop on `PLATFORM_BLOCKED`,
  `RATE_LIMITED`, `NEED_LOGIN`. Development research only, never product runtime.
- Any agent (Copilot, Codex, Cursor, Gemini, Grok, local models): load the skill if your tool supports
  Agent Skills, otherwise read its SKILL.md and use the CLI; without a shell, report the missing capability.
