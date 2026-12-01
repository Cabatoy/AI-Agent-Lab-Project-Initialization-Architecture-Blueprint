# HIC MVP release acceptance

Decision on 2026-12-01: **BLOCKED**. Baseline `29150771a16961386d2e77df4d000e6bc0382f83` on main. This record tracks #151.

| Required journey | Status | Evidence still needed |
| --- | --- | --- |
| Registration and 3–5 independent sessions | BLOCKED | #232 registration API and UI, synthetic invite redemption, login, refresh, expiry, invalid credentials and logout. [#236 CI](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/actions/runs/46523181451) covers draft backend storage and existing flows. |
| Password recovery | BLOCKED | #148 and #164 approved configured delivery, browser reset, one-time expiry and prior-session revocation. CI fixtures count as regression coverage. |
| User isolation and restart persistence | BLOCKED | #149 A/B/C checks for conversations, tasks, runs, context and artifacts before and after restart. #231 and #235 are draft changes. |
| Approved agent round trip | BLOCKED | #150 and #144 supervised plan approval, isolated edit and test, commit, branch push, draft PR and no duplicate dispatch. |
| Execution boundaries and recovery | BLOCKED | Review unattended execution settings and capture failure recovery, rollback and redacted evidence from the release candidate. |

## Record each acceptance run

- Record the exact candidate SHA, environment, date and applicable CI run links.
- Use a clean local test environment with synthetic accounts and no production credentials. Record the journey, expected outcome and observed result. Keep secrets and tokens out of attachments.
- Record failed or missing cases as BLOCKED with the issue, next verification and rollback. Mark PASS only after the whole journey is observed at the candidate revision.
- For registration, use the existing browser CI for repeatable checks. When #232 exposes the UI, run one isolated loopback smoke using #237 if available. Record the browser result independently of MCP tool discovery.
