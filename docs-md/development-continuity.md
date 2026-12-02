# HIC development continuity — provider-neutral baseline

Status: initial owner-directed portability work, 2026-12-01. This is a development-process contract, not a product runtime permission. See issues #242 and #243.

## Product context and priority

HIC is a multi-user, model-independent AI workspace. The MVP must demonstrate login, password reset, multiple test accounts, isolated per-user workspaces and visible model choices (free, paid and local where supported). User memory must be durable and isolated. Long-term, users may personalize their workspace and propose private improvements for integration into the shared product. Product runtime execution is governed by explicit approval, isolation and evidence. Preserve the existing Control Plane, Worker, AgentBridge and safety boundaries.

The current owner priority is portable development before unrelated MVP work. Legacy local Developer Relay is retired; no local workstation or specific AI subscription is a required dependency. RunWithHIC marketing site and unrelated projects are outside this repository's scope.

## Canonical state and evidence

Use the current default branch and live GitHub issues, PRs, checks, and commit SHAs for progress. Use the existing vision, decision, architecture and handoff documents linked from AGENTS.md for context. Do not duplicate the entire backlog or claim that a draft PR is merged. Record important decisions and evidence through versioned PRs. Historical AWS, local runtime and identity claims must be reverified, not assumed. The baseline read on 2026-12-01 found 22 open PRs before this change, including draft PRs #241, #238, #237, #234 and #231. This is a snapshot only, not evidence of running agents. #242 tracks Relay retirement; #243 tracks portability.

## Portable automation policy (contract, not installed scheduler)

- On startup, issue/PR change, merge, CI completion, or periodic reconciliation, inspect the live queue, active claims, PR heads and required checks. Treat duplicate or stale events as no-ops.
- During portability freeze, only #242/#243 and explicitly scoped child tasks are eligible for new assignment. Preserve unrelated in-flight work without starting new work or assuming existing jobs have stopped.
- After the owner approves the portability gate, select the highest-priority ready independent work. At most two concurrent coding tasks across providers until an owner-approved policy changes that limit. No duplicate claims. A worker must hold an exclusive durable task lease before editing; renew it and release it with final evidence. Missing or ambiguous lease state means no assignment.
- Use bounded retries (2–3 attempts for a recoverable failure); record blockers and move to a separate eligible task. Do not spin or silently discard work.
- Review exact PR head, diff, safety, scope, dependencies, unresolved review and required checks before merge. Missing/running/failed checks mean no merge. Preserve branch protection and owner approval boundaries. Never merge solely because an agent says it is complete.
- Record issue/PR/commit links, test evidence, unresolved blockers and next eligible work. Important updates in Turkish; suppress routine notices between 00:00 and 08:59 Europe/Istanbul.
- No automatic deployment, live migration, external data deletion or corporate access. Existing authorizations are not transferable secrets.

A future scheduler implementation must enforce these rules and persist event deduplication, lease and task state across process restarts. This document does not claim that those mechanisms or event triggers are implemented. Until proven, use manual reconciliation and avoid competing schedulers.

## Provider-neutral onboarding contract

1. Connect to the personal repository with least privilege. Configure credentials in the platform's approved secret store, never in Git.
2. Read AGENTS.md and linked canonical sources. Check the current repository state and approval boundaries.
3. Declare capabilities: repository read/write, isolated checkout, command execution, test/build, branch/PR creation, CI reads, review, merge permission, task lease and event scheduling. Missing capabilities must be explicit and must not be emulated by bypassing permission gates.
4. Verify identity, scopes, allowed repository, sandbox and required actions with non-destructive checks. A chat-only agent can plan/review but cannot claim coding or scheduling execution.
5. Reconcile existing tasks/PRs and acquire a durable exclusive claim before automated execution. Never run overlapping automation without a shared claim mechanism.
6. Perform bounded work in a branch, test and open a PR. Publish evidence and release the task claim. A handoff must record incomplete work and any blockers.

The first implementation slice defines the versioned machine-readable
capability, task, status, heartbeat, handover, secret-reference, lease,
idempotency, and automation-policy contract in
[`contracts/development`](../contracts/development/README.md), with offline
tests in `tests/portability_contract_tests.py`. This validates repository
contracts only; it does not claim that a scheduler, durable claim store,
provider adapter, or external integration is operational.

The durable coordination reference implementation is now in
`tools/portable-dev/coordination.py`, with restart, expiry, competing-claim,
heartbeat, release, and duplicate-event tests in
`tests/portable_dev_coordination_tests.py`. It is offline reference code, not
a deployed scheduler or production coordination service. No particular vendor
is required. A provider lacking a needed API or agent runtime may require a
separate supported adapter or may be ineligible.
Claims require the matching agent and lease token to renew; expired or
reassigned tokens cannot be reused. `released` tasks can be reclaimed with a
new token. Completed tasks are terminal. Blocked tasks require explicit recovery
with a fresh token and a recorded evidence reference.

The SQLite reference does not decide who may recover a task. Its
`evidence_reference` is only an audit string. The same event id with the same
canonical payload and issue is an idempotent no-op. The same event id with a
different payload or issue raises `EventConflict`, the offline equivalent of
HTTP 409, and does not change the stored event. Lease identifiers and fencing
material stay out of that reference's error text. The shared
HTTPS service in `tools/portable-dev/shared/` is the authorization boundary:
mutual TLS identifies the principal, issue scope limits the task, and
`recoverBlocked: true` is required before `POST /v1/tasks/{issue}/recover`.
That call checks a redacted evidence reference, stores only the lease hash,
and refuses to put the lease identifier or fencing token in a client response.
It is an isolated prototype, not an approved production coordinator. The
policy flag `durable_shared_claim_store: unverified` stays in force until the
owner approves a shared deployment. Cold-start write decisions remain a
separate mock; do not treat this service as permission to create branches,
pull requests, or assignments.

## Portability acceptance gate

- A fresh authorized agent with no chat history can discover the current state and identify the next eligible task using only repository sources and live GitHub.
- Legacy Relay is not an operational dependency; #242 disposition is evidenced.
- The shared policy, capability schema, durable task claim, retry and event deduplication pass offline tests, including duplicate delivery, competing agents, interrupted handover and denied capabilities.
- Provider credentials can be replaced externally without changing project policy or losing state. No secrets in source/logs.
- Reconcile outdated platform-specific onboarding instructions and document precedence while preserving safety. Published document snapshots are not automatically current.
- Verify at least one cold-start development handoff in a safe isolated environment; report which capabilities were actually tested. External integrations not available for testing remain explicitly unverified.
- Owner approves resumption of unrelated MVP assignments.

This baseline does not implement the scheduler, durable task leases, provider
adapters, or full cold-start acceptance test. Track remaining work in #243;
use small reviewed PRs.

## Devir teslim — SQLite koordinasyon referansı, 2026-12-02

Bu not yalnızca `tools/portable-dev/coordination.py` içindir. Paylaşılan HTTPS
servisi, #249 ve ürün çalışma zamanı bu değişiklikle yazılmadı. Scheduler
açılmadı. Üretim veritabanı, canlı migration, Developer Relay, #229 ve
RunWithHIC kapsam dışıdır.

- Aynı `event_id`, aynı kanonik payload ve aynı issue yeniden gelirse
  `record_event` `False` döner ve satırı değiştirmez.
- Aynı `event_id` farklı payload veya farklı issue ile gelirse `EventConflict`
  yükselir. `status_code` 409'dur. Mesaj sabittir: `event id is already
  recorded with a different payload`. Gövde, lease kimliği ve fencing özeti
  mesaja girmez. Saklanan satır değişmez.
- Claim, heartbeat, release ve recovery hataları lease kimliğini veya onun
  SHA-256 özetini istisna metnine, standart çıktıya, standart hataya veya
  loga yazmaz. Referans, lease değerini yerel SQLite satırında tutmaya devam
  eder; bu satır bir log değildir. Özet saklama HTTPS servisinin işidir.

Yerel doğrulama, üretim veya paylaşılan bir veritabanına bağlanmadan alındı.
Kod değişikliği `de585de9d313a005563c0b4d478695fe9faace00` üzerindedir.
`python3 -m unittest tests/portability_contract_tests.py tests/portable_dev_coordination_tests.py`
20 test, `OK`. `python3 -m py_compile tools/portable-dev/coordination.py tests/portable_dev_coordination_tests.py`
ve `git diff --check` geçti.

#248 başı `9a4093c15068194380fe85621c85bcaa49abd85a` iken `git merge-tree`
metin çatışması göstermiyordu. Bu dal, `9fa3ad9` başını force-push olmadan
merge etti. Yukarıdaki "known follow-up" cümlesi o birleşmede düzeltildi.
`tools/portable-dev/shared/README.md` içindeki açık takip cümlesi de
düzeltildi. #249'un dalına yazılmadı.

Faz kararı: ilk gerçek demo ücretsiz barındırılan bir API sağlayıcısı kullanır; yerel veya self-hosted sağlayıcılar faz 2'dir.

## Çalışma Yöntemi ve Ajan Kullanımı — 2 Aralık 2026

Bu not, HIC geliştirme oturumlarında izlenecek araç ve yöntem tercihlerini kaydeder. Mimari karar değildir.

### GitHub ve kodlama ajanları
- Kod, issue, PR ve CI sonuçları GitHub’dadır. Kullanılan ajanlar: GitHub Copilot Cloud Agent, Cursor Agent, lokal geliştirme ve AWS sandbox doğrulaması için VS Code Agent.
- Bir işi başka bir ajana verirken şunları yaz: issue veya PR numarası, çalışma kapsamı, kabul kriterleri ve beklenen doğrulama çıktısı. Aynı iş üzerinde çalışan bir ajan varsa talimatı ona ilet; ilerlemeyi mevcut PR üzerinden takip et. Aynı işi iki ajana paralel verme.
- Sağlayıcı seçimini erişim, maliyet ve göreve uygunluğa göre yap. Ek ücretli abonelik veya API harcaması varsayma.

### Superpowers ve çalışma yöntemleri
- **verification-before-completion**: Değişiklikten sonra ilgili testleri gerçekten çalıştır. Hangi komutun hangi sonuçla bittiğini göster. Örnek: PostgreSQL entegrasyon testi atlandıysa bunu açıkça belirt ve entegrasyonu doğrulanmış sayma. Atlanan testleri geçmiş sayma.
- **systematic-debugging**: Sorunun kaynağı belirsizse önce hatayı yeniden gözlemle, olası nedeni test et, düzeltmeden sonra aynı kontrolü tekrar çalıştır. Düzeltme önermeden önce gözlemi tekrar et.
- Kapsamı geniş değişikliklerde kısa plan + bağımsız branch veya worktree kullan. Merge öncesi diff ve CI incelemesi yap. Küçük değişikliklerde akışı kısa tut.

### Diğer araçlar (HIC teknik bağımlılığı değil)
- Tanıtım sitesi (runwithhic.com) için Sites prototip ve özel önizleme kullanıldı. Tasarım, mobil görünüm ve tema değişiklikleri önizlemede değerlendirilir. Yayına alma kararı ve akışı ayrıdır.
- Görsel üretimi ve YouTube araçları HIC geliştirmesinden ayrı işlerdir. Ürünün teknik bağımlılığı olarak ele alma.

### Ajan ortamında uygulama
- İşe başlamadan önce hangi eklenti, skill ve aracın gerçekten erişilebilir olduğunu kontrol et. GitHub durumunu okuyabilmek, terminalde test çalıştırabilmek, ajana görev atayabilmek ve PR merge edebilmek ayrı yeteneklerdir. Gereken yeteneği işlem öncesi doğrula.
- Aynı isimli skill yoksa elindeki araçlarla aynı çalışma yöntemini uygula.
- Sonucu somut kanıtla bildir: PR bağlantısı, commit, CI sonucu veya çalıştırılmış test çıktısı. Doğrulanmamış durumu “tamamlandı” veya “çalışıyor” olarak bildirme.

Bu birleşmenin yerel doğrulaması ayrılmış veritabanındadır. Offline komut
`python3 -m unittest tests.shared_coordination_tests tests.portability_contract_tests tests.portable_dev_coordination_tests`:
41 test, 1.736 saniye, `OK`. PostgreSQL komutu
`bash tools/portable-dev/shared/disposable_postgres.sh start`, ardından
`bash tools/portable-dev/shared/disposable_postgres.sh test`, ardından `stop`.
Konteyner `postgres:16-alpine`, `127.0.0.1:54331`, veritabanı `hic_coord_test_ci`,
`sslmode=verify-full`. `tests.shared_coordination_integration_tests`: 6 test,
4.212 saniye, `OK`. Atlanan test yoktur. Konteyner komut sonunda silindi.

## CI on push to main

Product and contract workflows that already run for pull requests into `main` also run on `push` to `main`, with the same path filters and the same jobs. `workflow_dispatch` is unchanged. Push runs do not publish images, deploy, or use secrets that pull requests do not already use. `hic-coord:ci` stays a local image build inside the existing disposable PostgreSQL job. The retired Developer Proposal Relay workflow stays disabled and is not restored. Workflows that only target `develop`, reusable `workflow_call` layouts, and the experiment-branch cgroup probe are unchanged.
