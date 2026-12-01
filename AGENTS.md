# Human-in-Control repository guidance

Start with the linked issue or PR and the current base commit. Read the nearest existing tests before editing. Open only the handoff or reference that applies to the change.

| Area | Start here |
| --- | --- |
| Local setup and handoff | [README](README.md), [continuation notes](docs-md/continuation.md) |
| Identity, personal data, and workspace | `src/ControlPlane/`, `src/WebUI/`, `tests/ControlPlane.Api.Tests/` |
| Bridge and task handoff | [Agent Bridge](docs/human-in-control/AGENT_BRIDGE.md), `src/AgentBridge/`, `tests/AgentBridge.Tests/` |
| Copilot workflow | [Existing Copilot instructions](.github/copilot-instructions.md) and the issue's acceptance criteria |

Keep changes small and validate the normal entry points with the existing test suite. Record the tested commit and actual results in the PR. Use English in new repository material and Turkish in conversation with the maintainer.

Use [hic-plan-review](.agents/skills/hic-plan-review/SKILL.md) before implementing changes to authentication, authorization, tenant boundaries, migrations, agent execution, provider selection, or cost policy. Use it for independent Copilot PR review when the change crosses those boundaries or the maintainer requests it. Keep routine changes single-agent.

Preserve explicit task approvals and keep model output untrusted. Use synthetic test data. Keep credentials and corporate material outside prompts, logs, and GitHub. Deployments, live migrations, destructive operations, and paid infrastructure changes require explicit authorization.
