# Worker service credential (status ve claim) — ADR ve runbook

**Status:** Implemented in PR #270 (fixes #268). Owner decisions of 2 December 2026: the Worker uses its own
non-expiring, status-only service identity (separate from operator sessions), and `POST /tasks/{id}/retry` and all
`/plans*` endpoints are removed.

#278 kapsamında aynı credential artık execution claim için de zorunludur; operator yetkisi verilmez.

## Decision

| Endpoint | Accepted credential |
|---|---|
| `POST /tasks/{id}/approve` | Operator session only (`/local-runner/session` exchange of `HIC_LOCAL_OPERATOR_TOKEN`) |
| `POST /tasks/{id}/status` | **Worker service credential only** (`HIC_WORKER_SERVICE_TOKEN`); operator sessions are rejected |
| `POST /tasks/{id}/executions/claim` | **Yalnız Worker service credential** (`HIC_WORKER_SERVICE_TOKEN`); operator session kabul edilmez |
| `POST /tasks/{id}/retry`, `GET /plans`, `POST /plans/generate`, `POST /plans/{id}/approve` | Removed — `404` |

The Worker service credential authorizes nothing else. It is not an operator session, cannot approve tasks, cannot
open a Local Runner session and is ignored by `/personal/*`. The `execution_plans` table is intentionally left in
place (no destructive schema change); only the HTTP surface and its dead code were removed.

## Why not an operator session for the Worker

Operator session bellekte tutulur ve 15 dakika geçerlidir. Süre dolunca veya Control Plane yeniden
başlatılınca Worker `401` alıyor, görevler ilerlemiyordu. Uzun ömürlü operator session Worker'a onay
yetkisi de verirdi. Ayrı, süresiz credential yeniden başlatmalardan etkilenmez; yalnızca status yazımı
ve execution claim yetkisi verir.

## Configuration

* `HIC_WORKER_SERVICE_TOKEN` — base64 of 32 random bytes (`openssl rand -base64 32`), set identically on the Control
  Plane and the Worker through the environment (local `.env` is git-ignored). Never commit a real value, never write
  it to logs, issues or PRs.
* Control Plane: only a SHA-256 digest is held in memory; comparison is constant-time
  (`CryptographicOperations.FixedTimeEquals`). Değer eksik veya hatalıysa hem `POST /tasks/{id}/status` hem
  `POST /tasks/{id}/executions/claim` fail-closed olarak `503` döndürür; başlangıç logu yalnızca değişken adını içerir.
  Yapılandırma geçerliyken eksik veya yanlış servis token’ı iki endpoint'te de `401` döndürür; store çağrılmaz.
* Worker: değeri yalnızca status ve claim isteklerinde `Authorization` başlığına `Bearer` şemasıyla ekler;
  başka isteklere veya HttpClient varsayılan başlıklarına eklemez. Değer eksikse başlangıçta değişken
  adını içeren bir yapılandırma hatası loglanır. Reddedilen status yazımları (`503`: Control Plane
  yapılandırılmamış; `401`: Worker token'ı eksik veya yanlış) yapılandırma hatası olarak loglanır.
  Claim reddedilirse HTTP kodu loglanır; model çalıştırılmaz ve claim otomatik yeniden denenmez.
* `docker-compose.yml` passes the variable to `control-plane` and `agent-worker` (empty default ⇒ fail-closed);
  `deploy/hic-managed/compose.yaml` passes it to the Control Plane only (the managed stack has no Worker);
  `deploy/hic-runtime-test/compose.json` contains only dedicated environment references. The harness generates
  independent 32-byte random Base64 Worker/operator tokens on each invocation and passes them temporarily through
  the Compose process environment, restoring previous values afterwards. Separate staged invocations reuse the
  owned Control Plane container's credentials only after ownership, network and configuration checks; an existing
  Worker's credential must match. Values are never logged or written to state/generated Compose files; container
  environment metadata still contains them. Existing projects with the old fixed-token configuration are rejected;
  use a fresh isolated project rather than adopting those credentials.

## Rotation

Yeni bir değer üretin, iki serviste de ayarlayın ve ikisini yeniden başlatın. Tek aktif değer vardır;
süre dolmadığı için şüpheli ifşa durumunda değiştirin. Rotasyon sırasında status veya claim isteği `401`/`503` ile reddedilebilir;
claim reddedilirse model çalıştırılmaz ve claim otomatik yeniden denenmez.

## Çözülen R2 notu

#278 kapsamında `POST /tasks/{id}/executions/claim` artık status ile aynı `WorkerServiceCredential`
denetimini kullanır; kimlik doğrulamasız claim açığı kapatılmıştır. Bu denetim mevcut ownership,
generation ve `newlyClaimed` kapılarının yerine geçmez.
