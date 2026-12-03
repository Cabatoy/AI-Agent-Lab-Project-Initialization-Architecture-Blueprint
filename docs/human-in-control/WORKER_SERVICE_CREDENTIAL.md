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
* `HIC_WORKER_SERVICE_TOKEN_PREVIOUS` — yalnız Control Plane'de kullanılan, aynı biçimdeki isteğe bağlı önceki
  token. Ayarlanmamış veya boş olması önceki token'ın kabul edilmediği anlamına gelir; Worker'a verilmez.
* Control Plane: yalnız güncel ve varsa önceki token'ın SHA-256 özetleri bellekte tutulur; karşılaştırma sabit zamanlıdır
  (`CryptographicOperations.FixedTimeEquals`). Değer eksik veya hatalıysa hem `POST /tasks/{id}/status` hem
  `POST /tasks/{id}/executions/claim` fail-closed olarak `503` döndürür; başlangıç logu yalnızca değişken adını içerir.
  Güncel token zorunludur; önceki token tek başına yeterli değildir. Boş olmayan önceki değer hatalıysa da `503` döner.
  Yapılandırma geçerliyken eksik veya yanlış servis token’ı iki endpoint'te de `401` döndürür; store çağrılmaz.
* Worker: değeri yalnızca status ve claim isteklerinde `Authorization` başlığına `Bearer` şemasıyla ekler;
  başka isteklere veya HttpClient varsayılan başlıklarına eklemez. Değer eksikse başlangıçta değişken
  adını içeren bir yapılandırma hatası loglanır. Reddedilen status yazımları (`503`: Control Plane
  yapılandırılmamış; `401`: Worker token'ı eksik veya yanlış) yapılandırma hatası olarak loglanır.
  Claim reddedilirse HTTP kodu loglanır; model çalıştırılmaz ve claim otomatik yeniden denenmez.
* `docker-compose.yml` passes the variable to `control-plane` and `agent-worker` (empty default ⇒ fail-closed);
  `deploy/hic-managed/compose.yaml` passes it to the Control Plane only (the managed stack has no Worker);
  her iki Compose dosyası da `HIC_WORKER_SERVICE_TOKEN_PREVIOUS` değerini yalnız Control Plane'e aktarır;
  `deploy/hic-runtime-test/compose.json` contains only dedicated environment references. The harness generates
  independent 32-byte random Base64 Worker/operator tokens on each invocation and passes them temporarily through
  the Compose process environment, restoring previous values afterwards. Separate staged invocations reuse the
  owned Control Plane container's credentials only after ownership, network and configuration checks; an existing
  Worker's credential must match. Values are never logged or written to state/generated Compose files; container
  environment metadata still contains them. Existing projects with the old fixed-token configuration are rejected;
  use a fresh isolated project rather than adopting those credentials.

## Rotation

1. Yeni, bağımsız 32 rastgele byte'ın Base64 değerini güvenli ortamda üretin. Güncel/önceki değerleri
   repoya, komut çıktısına, loga, issue'ya veya PR'a yazmayın.
2. Worker'ları henüz değiştirmeden Control Plane'de `HIC_WORKER_SERVICE_TOKEN` değişkenine yeni değeri,
   `HIC_WORKER_SERVICE_TOKEN_PREVIOUS` değişkenine eski değeri verin. Onaylı lifecycle süreciyle
   Control Plane'i yeniden başlatın/yeniden oluşturun; birden fazla örnek varsa tümünün iki değeri
   kabul ettiğini doğrulamadan Worker'ları değiştirmeyin.
3. Worker'lardaki `HIC_WORKER_SERVICE_TOKEN` değerini yenisiyle değiştirip onaylı süreçle Worker'ları
   yeniden başlatın/yeniden oluşturun. Örtüşme boyunca her iki token da status ve claim için geçerlidir;
   endpoint yetkileri, ownership ve `newlyClaimed` kapıları değişmez.
4. Tüm Worker'ların yeni değere geçtiğini ve eski token'la yola çıkmış isteklerin tamamlandığını
   doğrulayın. Ardından Control Plane'den `HIC_WORKER_SERVICE_TOKEN_PREVIOUS` değişkenini kaldırın
   veya boşaltın ve tüm Control Plane örneklerini yeniden başlatın/yeniden oluşturun.
   Yeni token kabul edilmeye devam eder; eski token iki endpoint'te de `401` alır.

Yapılandırma başlangıçta okunur; çalışan sürecin ortamını değiştirmek digest'leri yenilemez.
Önceki token otomatik sona ermez: örtüşmeyi yalnız gerekli süre açık tutun. Eski token'ın ifşa
olduğundan şüpheleniliyorsa örtüşme onu da yetkili tutar; eski değeri hemen emekliye ayırın ve
geçişteki isteklerin reddedilebileceğini kabul edin. Örtüşme yalnız credential uyuşmazlığını önler;
yeniden başlatma/ağ kesintilerini ortadan kaldırmaz. Reddedilen claim model çalıştırmaz ve otomatik
yeniden denenmez. Bu prosedür üretim dağıtımı veya lifecycle işlemi için yeni bir izin vermez.

## Çözülen R2 notu

#278 kapsamında `POST /tasks/{id}/executions/claim` artık status ile aynı `WorkerServiceCredential`
denetimini kullanır; kimlik doğrulamasız claim açığı kapatılmıştır. Bu denetim mevcut ownership,
generation ve `newlyClaimed` kapılarının yerine geçmez.
