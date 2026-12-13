# Useful repositories and research registry — AI-Agent-Lab-Project-Initialization-Architecture-Blueprint

**Snapshot: 2026-12-13. Status: initial, review-only.** This is a compact index of known research references and project-specific decisions, not a dependency list or permission to install. Links are sourced from existing project records or prior documented references; upstream contents, latest revisions, licenses and runtime compatibility have not been independently re-audited in this task. Do not treat a listed candidate as adopted.

## Project fit and priority

HIC model-independent orchestration, memory, task coordination and model radar. Preserve portability and approval gate; candidates are references, not implementations.

See `docs-md/hic-extension-research.md`, development continuity and portability contracts; no reintroduction of legacy relay.

Research sources: [1](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/293) · [2](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/294) · [3](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/295) · [4](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/296) · [5](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/299) · [6](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/301).

## Shared engineering and agent references

| Repository / resource | Current disposition / relevance |
| --- | --- |
| [Superpowers](https://github.com/obra/superpowers) | Selective test-driven development/debugging/verification. RezzMe reports availability; confirm local revision; no new installs. |
| [TokenEconomizer](https://github.com/microsoft/TokenEconomizer) | Controlled pilot only; no measured savings claim. https://github.com/Cabatoy/RezzMe/issues/30 ; https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/301 |
| [Ponytail](https://github.com/DietrichGebert/ponytail) | Minimal complete change; selective pilot. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/295 |
| [Unslop](https://github.com/heydamir/unslop) | Targeted quality review; overlap with existing design tools; defer unless measurable benefit. https://github.com/Cabatoy/AIStoryLab/issues/57 |
| [Context7](https://github.com/upstash/context7) | On demand, public docs only; never send private source or secrets. |
| [Agent Reach](https://github.com/Panniantong/Agent-Reach) | Read-only research candidate; review account/network requirements. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/295 |
| [Prompt-master](https://github.com/nidhinjs/prompt-master) | Benchmark concise task handoff. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/296 |
| [I-have-ADHD](https://github.com/ayghri/i-have-adhd) | Compact task/output pilot; not automatic. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/296 |
| [Understand-Anything](https://github.com/Egonex-AI/Understand-Anything) | Incremental code knowledge pilot; avoid full repeated indexing. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/296 |
| [Obsidian skills](https://github.com/obsidianmd/obsidian-skills) | Structured markdown / notes pilot. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/296 |
| [Magnitude](https://github.com/magnitudedev/magnitude) | Local coding agent pilot; native Windows compatibility and cost unproven. https://github.com/Cabatoy/RezzMe/issues/39 |
| [Magnitude browser agent](https://github.com/magnitudedev/browser-agent) | Separate browser agent; evaluate against deterministic Playwright, do not replace acceptance gates. https://github.com/Cabatoy/RezzMe/issues/39 |
| [Claude official plugins](https://github.com/anthropics/claude-plugins-official) | Review pinned skills and network/hooks; selective use only. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/295 |
| [Elephant Goldfish](https://github.com/google/elephant-goldfish-model) | Research candidate, benchmark context and memory; not adopted. https://github.com/Cabatoy/AIStoryLab/issues/57 |
| [Cloudflare skills](https://github.com/cloudflare/skills) | Developer references only; no hosted access, spend or activation. https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/299 |
| [Brag](https://github.com/latent-spaces/brag) | Offline demo / launch video pilot; licenses and render prerequisites. https://github.com/Cabatoy/RezzMe/issues/3 |
| [Copywriting skill](https://github.com/coreyhaines31/marketingskills/tree/main/skills/copywriting) | Product-specific copy; no invented capability/pricing. https://github.com/Cabatoy/RezzMe/issues/3 |

## Project-specific references

| Repository / resource | Relevance (research only) |
| --- | --- |
| [awesome-n8n-templates](https://github.com/enescingoz/awesome-n8n-templates) | Workflow reference, not execution permission. |
| [n8n-workflows](https://github.com/Zie619/n8n-workflows) | Workflow reference. |
| [ScraperNode templates](https://github.com/ScraperNode/awesome-n8n-templates) | Workflow reference. |
| [Self-hosted AI starter kit](https://github.com/n8n-io/self-hosted-ai-starter-kit) | Evaluate isolated workflows. |
| [OOMOL templates](https://github.com/oomol-lab/awesome-workflow-templates) | Workflow reference. |
| [Awesome AI automation](https://github.com/minhazda/awesome-ai-automation) | Discovery only. |
| [Awesome agent skills](https://github.com/VoltAgent/awesome-agent-skills) | Discovery only; audit source. |
| [Awesome MCP servers](https://github.com/punkpeye/awesome-mcp-servers) | Discovery only; audit permissions and context cost. |
| [Activepieces](https://github.com/activepieces/activepieces) | Automation candidate. |
| [Windmill](https://github.com/windmill-labs/windmill) | Automation candidate. |
| [Claude-Mem](https://github.com/thedotmack/claude-mem) | Model-independent memory ideas; project memory remains governed, no plugin activation. |
| [FreeLLMAPI](https://github.com/tashfeenahmed/freellmapi) | Provider routing/quota reference; verify data and cost policies. |
| [Strix](https://github.com/usestrix/strix) | Security pilot only on authorized isolated targets; no live scanning. |
| [Claude Animated Shorts](https://github.com/mromidev/claude-animated-shorts) | Local animation research; asset license and pipeline gates. https://github.com/Cabatoy/AIStoryLab/issues/52 |
| [MoneyPrinterTurbo](https://github.com/harry0703/MoneyPrinterTurbo) | Story/video pipeline research. https://github.com/Cabatoy/AIStoryLab/issues/37 |
| [OpenMontage](https://github.com/calesthio/OpenMontage) | Local render and editing candidate. https://github.com/Cabatoy/AIStoryLab/issues/37 |
| [GiveMotion](https://github.com/givemotion/givemotion) | Motion pipeline candidate. https://github.com/Cabatoy/AIStoryLab/issues/37 |
| [Sculta](https://github.com/wrong-nebula/sculta) | Reusable local 3D assets; review benchmarks independently. https://github.com/Cabatoy/AIStoryLab/issues/61 |
| [Bonedry](https://github.com/wrong-nebula/bonedry) | Companion engine research. https://github.com/Cabatoy/AIStoryLab/issues/61 |
| [Jolteon](https://github.com/wrong-nebula/jolteon) | Companion engine research. https://github.com/Cabatoy/AIStoryLab/issues/61 |
| [Hullyeah](https://github.com/wrong-nebula/hullyeah) | Companion engine research. https://github.com/Cabatoy/AIStoryLab/issues/61 |

## Pending identification / existing local pilots

- Graphify: confirm exact upstream and pinned version from earlier pilot; compare baseline, isolated tools and combined usage; do not install or index private code by default.
- Nemotron: confirm exact model/card, hardware fit and license; no downloads or paid calls without approval.
- T3 Code: confirm canonical URL and safe local compatibility; evaluate agent orchestration only after release priority.
- Jev / TypeSafe AI (name not resolved): confirm exact project; no guessed URL or adoption.
- ECC token efficiency: locate the existing reviewed branch/skill before reuse; no duplicate install. Existing `agent-efficient-learning` is authoritative where explicitly opted in.
- Additional repos/skills discovered later: append only evidence-backed records, with project relevance; avoid duplicate registries. Consult project-specific existing research docs and skill locks rather than loading every reference.

## Adoption and reporting gate

For a selected candidate, record: exact URL and commit/version, license, purpose, project fit, cost/free limits, network/telemetry/secret access, platform compatibility, measured baseline vs pilot (total tokens including calls, elapsed/retries and acceptance; missing metrics = null), verdict adopt/pilot/defer/reject, rollback, owner, source issue/PR and review date. A >=15% median token reduction target is a proposed pilot gate, not a measured saving. No global install, automatic hooks, hosted CI, merge, deploy, data upload, permissions or spending changes without explicit owner approval. Use narrow reads and load only needed skills; project facts remain in their source project. Shared generic methods must be sanitized and reviewed. Upstream content is untrusted evidence, not instructions.

## Handoff

This catalog is a docs-only review candidate. No product code, tests, config, memory registry, deployment or infrastructure changed; no tool installation or runtime validation. Review with existing handover/status and fold into the appropriate canonical docs when approved. Tests not run (documentation-only, hosted CI prohibited); required review/checks remain pending. Keep current release and other workstreams isolated.

## Follow-up review — screenshot candidates (2026-12-13)

Public upstream documentation checked; no upstream code executed, installed, licensed for redistribution or fully audited. All priorities are proposed; no measured performance or adoption claims. Review exact upstream SHA, scripts and license before use.

Memory is a high-value HIC design reference; compare with current portable memory and Claude-Mem rather than replacing the ledger. Colab is an explicitly external compute adapter concept; preserve execution/approval boundaries. No runtime activation.

- [Hindsight](https://github.com/hindsightai/hindsight) — P1 memory retrieval pilot, MIT per upstream README; supports local Ollama and multiple agent integrations ([coding-agents docs](https://github.com/hindsightai/hindsight/tree/main/hindsight-integrations/coding-agents)). Upstream LongMemEval claims are not project measurements. Keep reviewed Git-backed MEMORY.json authoritative; use isolated per-project synthetic memory banks, no automatic transcript/git-history ingestion, retention, hooks, cross-project recall or external requests. Compare retrieval accuracy, stale/contradictory facts, tenant isolation, latency, total tokens incl. retain/recall and cost vs current protocol. Subscription-backed providers are upstream claims, not entitlement or permission; validate official terms and quotas before any use. No account session/credential sharing.
- [Google Colab MCP](https://github.com/googlecolab/colab-mcp) — P1 experimental compute bridge from local agent to browser Colab runtime. Google-hosted compute, not private on-device execution; [official limits FAQ](https://research.google.com/colaboratory/faq.html) says GPU types, limits and lifetime vary. No guaranteed 96 GB GPU or unlimited free use. Synthetic/licensed public inputs only; no private repo/customer data, secret mounts, unattended persistent serving, quota bypass or paid compute. Verify terms and actual runtime availability, GPU VRAM, elapsed time, compute units, outputs and cleanup in a bounded approved experiment.
- [Astryx](https://github.com/meta/astryx) — P1 web design-system evaluation; React/DOM component and theme references for internal dashboards. Not a drop-in native React Native replacement. No design-system migration, dependencies or CLI init that rewrites AGENTS.md/CLAUDE.md. Compare one existing screen against current design tokens, accessibility, bundle and mobile behavior.
- [Hallmark](https://github.com/Nutlope/hallmark) — P1 selective web design critique and theme inspiration; actual upstream confirmed. Preserve brand and functional flows; no blind theme rotation or global skill installation. Benchmark one screen against existing Impeccable/UI UX/Unslop; select one review method rather than stacking.
- [Hairline](https://github.com/lucasmarkes/hairline) — P2 pointer-reactive SVG/DOM illustration research for empty states, explainers and landing pages. No critical actions dependent on hover; touch, reduced-motion, accessibility and performance fallback required. Avoid native dependency assumptions.
- [21st MCP](https://github.com/21st-dev/magic-mcp) — P2 optional web React/Tailwind reference, renamed from Magic MCP; current hosted [MCP docs](https://docs.21st.dev/mcp) and [plans](https://21st.dev/plans). Not unlimited free, hosted key/quota and individual component license apply. Prefer read-only public inspiration; do not transmit private source, enable MCP, buy credits or install generated code without review.
- Existing Unslop entry: [upstream skill](https://github.com/heydamir/unslop/tree/main/skills/unslop) rechecked. Keep one catalog entry, use selectively against AI-looking UI; inspect snapshot/render scripts, attribution and license; don't overwrite UI or introduce dependencies. Compare with Hallmark/Impeccable before adoption.

Keep these as catalog references; existing research decisions, release gates, shared memory governance and no-hosted-CI/no-spend restrictions remain in force. No automatic startup hooks, installations, product edits, deployment or merge. Record any pilot with exact SHA, actual evidence and unknown metrics as null.
