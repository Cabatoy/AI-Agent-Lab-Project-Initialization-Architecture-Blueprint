# Agent Reach — vendored skill provenance

| Field | Value |
|---|---|
| Upstream | https://github.com/Panniantong/Agent-Reach |
| Release | v1.6.1 (tag commit `7a38047acf26a729cbb27851e3cb81639da86b29`) |
| Source commit read | `8d9ecc1f5521fe7d223cde782aaa4005695e2671` (main, 2026-11-24) |
| Files | `agent_reach/skill/SKILL_en.md` → `SKILL.md`, `agent_reach/skill/references/*` (verbatim) |
| License | MIT (copy in `LICENSE`) |
| Vendored | 2026-12-09 |

`SKILL.md` is upstream's English template with its two placeholders filled the way
`agent_reach/runtime/manage.py::render_skill` fills them: `{{VERSION}}` → `1.6.1`,
`{{CHANNEL_TABLE}}` → the channel table built from `agent_reach/channels/*.py`
(name, level, actions, login entry). Nothing else was changed.

The skill only documents the `agent-reach` CLI. The CLI itself is **not** vendored and is
installed per developer machine (see the project's `docs/AGENT_REACH.md`).

## Reviewed before adoption (owner rule: inspect third-party tools first)

- Read-only by design: no post/comment/like/message actions; never asks for passwords.
- Keeps its state in `~/.agent-reach/` (channel tools, sessions, config). Nothing is written to the repo.
- Browser channels run a dedicated local browser (CloakBrowser, fallback Chrome), local-only.
- Logins are reused from the user's own browser for that site only; use a secondary account where possible.
- **The PyPI package named `agent-reach` is NOT this project.** Install only from the GitHub release.
- `agent-reach setup` links the skill into user-wide agent folders (`~/.claude/skills`, `~/.agents/skills`, ...).
  To keep it project-scoped, run `agent-reach skill unlink <folder>` afterwards.

## Updating

Re-clone upstream at the new tag, re-render the two placeholders, diff against this folder,
update this file (release, commits, date) and the channel table.
