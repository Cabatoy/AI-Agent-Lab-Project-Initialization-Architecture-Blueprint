# Agent Reach in HIC (Human in Control)

HIC platform repository. Agent Reach is an optional development-research capability; it is not part of the product AgentBridge, Worker or Control Plane.

Skill: `.github/skills/agent-reach/SKILL.md` (vendored upstream v1.6.1, MIT).

## What this project uses it for

| Channel | Use |
|---|---|
| github | Research agent frameworks, approval/sandbox patterns and portability work for #243: read issues, PRs and READMEs of comparable projects with evidence links. |
| web | Read provider documentation (capabilities, pricing, terms) when built-in fetch fails, for `docs-md/02-current-decisions.md` and open questions. |
| youtube | Subtitles of agent-safety and human-in-the-loop talks, summarised into research notes. |
| reddit / v2ex (optional) | Practitioner discussions on agent failures and approval UX, as signals for open questions. |

**Not for:** Product runtime, the Worker or AgentBridge, real agent execution, or anything behind the existing approval gates. A provider without Agent Reach reports the missing capability (see `contracts/development`).

## Install the CLI (once per machine, pinned v1.6.1)

The skill only teaches the agent; the `agent-reach` CLI does the work. Install it from the
GitHub release, never from PyPI (the PyPI package named `agent-reach` is a different project).

```bash
# needs uv: https://docs.astral.sh/uv/  (Windows: powershell -c "irm https://astral.sh/uv/install.ps1 | iex")
uv tool install https://github.com/Panniantong/Agent-Reach/releases/download/v1.6.1/agent-reach.zip
agent-reach setup            # default channels: web, github, youtube, v2ex, bilibili
agent-reach doctor --text    # what works on this machine
# optional, keep the skill project-scoped (setup links it user-wide):
agent-reach skill unlink ~/.claude/skills
```

Add a channel only when a task needs it: `agent-reach add reddit`. Logins are done by the owner
in the window `agent-reach login <channel>` opens; prefer a secondary account. API keys (e.g. a
Groq key for transcription) are entered by the owner with `agent-reach configure groq-key`, never
pasted into chat or committed. Cost: the tool and default channels are free; transcription keys
may be paid and need explicit owner approval.

## Rules for every agent

1. **Required use.** For any read-only lookup outside this repository, use Agent Reach whenever
   your built-in search/fetch is unavailable, blocked or misses the body, and always for YouTube
   subtitles, Reddit threads, X/Twitter, Instagram, LinkedIn jobs, Bilibili, V2EX and other
   channels your built-in tools cannot read. Public pages your own tools read fully stay with your
   own tools (cheaper). Do not guess or stop when Reach could fetch the evidence.
2. **Read-only.** Never post, comment, like or message. Never log in for the owner; never ask for,
   print or commit passwords, cookies, tokens or keys.
3. **Stop conditions.** On `PLATFORM_BLOCKED`, `RATE_LIMITED`, `NEED_LOGIN` or `BUSY`, stop that
   attempt and report it. No retry loops, no switching accounts/backends, no CAPTCHA bypass.
4. **Evidence, not content.** Cite URLs and dates in docs/PRs. Summarise; do not paste copyrighted
   text, and do not store personal data of people found online.
5. **Development only.** Agent Reach is a research tool for agents. Never call it from product
   runtime code, CI or production workers.
6. **No auto-update.** Run `agent-reach update` only after the owner agrees; update the pinned
   version here and in `.github/skills/agent-reach/UPSTREAM.md` together.

## Other agents

- Agents that load Agent Skills (Claude Code, Copilot, Codex, Cursor, Gemini CLI, OpenCode):
  the skill is at `.github/skills/agent-reach/SKILL.md`. If your agent looks elsewhere, run
  `agent-reach skill link <your agent's skills folder>` locally (do not commit a second copy).
- Agents without skill support (Grok, ChatGPT, local models): read `.github/skills/agent-reach/SKILL.md` and run
  the CLI from a terminal. Without a terminal, report "Agent Reach unavailable: no shell" instead of
  claiming the lookup was done.

Upstream: https://github.com/Panniantong/Agent-Reach (MIT). Provenance and review notes:
`.github/skills/agent-reach/UPSTREAM.md`.
