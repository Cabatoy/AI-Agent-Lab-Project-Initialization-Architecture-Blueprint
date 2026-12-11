# TokenEconomizer — controlled local pilot (2026-12-11)

Status: research reference only; not installed or enabled. Read on demand for token-efficiency evaluation; existing repository instructions, security, approval gates, required tests and ECC/Ponytail rules take precedence.

- Central research: https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/301
- Primary local pilot: https://github.com/Cabatoy/RezzMe/issues/30
- Upstream (MIT): https://github.com/microsoft/TokenEconomizer
- Research results: https://tokeneconomizer.github.io/
- Implementation/setup: https://github.com/microsoft/TokenEconomizer/blob/main/plugin/README.md ; https://github.com/microsoft/TokenEconomizer/blob/main/docs/PLUGIN.md ; https://github.com/microsoft/TokenEconomizer/blob/main/docs/ARCHITECTURE.md

## Why evaluate
The researchers report 18.4–30.9% lower mean cost across five agent/model combinations, with improved first-attempt success for four of five. These results are not our measured savings. The tool learns repository-specific facts, reduces unused tool schemas and detects repetitive failures. It can also add context and model-call overhead; savings from ECC, Graphify, Ponytail and TokenEconomizer must not be added together.

## Local PC pilot — only after owner authorization
1. Check Windows/Python (3.10+), exact agent versions, supported hooks, settings scope, licensing, scripts and dependencies. Pin an inspected upstream revision. Keep plugin checkout outside product repos. Back up agent settings; use an isolated test repository/worktree and test whether global installation affects other active sessions. No automatic hook trust or blind installer.
2. Start with Claude Code only. Verify status and enable only deterministic repeated-failure fact learning: `/tokeneconomizer:config set microskills=envfacts toolprune=off loopguard=off`. Confirm `history_import=off` and inspect effective settings before any trial; verify syntax against pinned version. Do not import historical transcripts, enable model-based learning/judges or send private code/data to new services.
3. Benchmark comparable fixed-revision tasks with identical model/configuration and tests: baseline, envfacts pilot, then only if approved add Graphify code-only or other mechanisms one at a time. Use separate training/evaluation tasks and comparable cold/warm cache state; count training and side-call costs as well as all retries. Record input/output/cache/reasoning tokens where available, billed cost/credits, duration, pass rate and rework. Unknown telemetry is not zero; subscription quotas are not token counts. Target >=15% median reduction per accepted passing task without quality/security regression; not a proven result.
4. Only if warranted, separately evaluate toolprune=propose; never apply deny lists without checking required GitHub, test, security and approval tools. Copilot can remove entire MCP servers; Codex and Claude have different granularity. Plugin loop alerts are not guaranteed automatic cancellation. Do not enable background runs, paid side calls or automatic pruning. Grok support is experimental; verify exact host/OS capabilities, do not assume remote/cloud agent support.
5. Demonstrate rollback: disable plugin, restore its own tool exclusions and local settings via version-specific upstream instructions, verify required tools and unchanged repo configuration. Do not delete unrelated settings or state. Keep local learning state, session logs, secrets, and raw transcripts out of Git. Share only sanitized metrics and reviewed reproducible facts. Record adopt/adapt/reject verdict in central issue; other repos reuse results, not duplicate full benchmarks.

## Project boundary
Central research: own adoption criteria and compare against HIC's existing agent contracts, memory, approval gates and #295. Reuse TimeMine results. Do not implement a second orchestration service or modify product runtime.

No install, code/runtime change, agent assignment, paid API, hosted Actions, merge or deployment is authorized by this document.
