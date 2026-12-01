# HIC Web UI — Yerel kontrol paneli

## Yönetici özeti

Giriş yapan kullanıcı, sunucu oturumuna bağlı kişisel taslak görevlerini
oluşturabilir, listeleyebilir ve açabilir. Bu görevler çalıştırılmaz ve aşağıda
anlatılan, hesaba bağlı olmayan geliştirici önizlemesiyle paylaşılmaz.
Oturum kapatıldığında veya kişisel istek ya da periyodik oturum kontrolü
oturumun sona erdiğini belirlediğinde ekrandaki kişisel veriler temizlenir.

Bu yerel HIC ekranı, mevcut Control Plane'in task ve plan bilgilerini gösterir.
**Command Center** ekranından doğal dilde iş tanımı yazılarak yalnızca **Draft**
durumunda task oluşturulur. **Local Runner**, yapılandırılmış yerel operatör
oturumu ve manuel schema v4 kurulumu mevcutsa, Draft task için yalnızca sabit
`system.health` eylemini gösterir, açık onay alır ve güvenli sonucu aynı ekranda
gösterir. Task Worker kuyruğuna girmez; Worker, model, shell veya repository
değişikliği kullanılmaz. Control Plane tek task ve run otoritesidir; bu UI
ayrı bir task deposu ya da scheduler eklemez. Bu dar akış tam P9 approval
workflow veya production readiness değildir. **Planning** ekranı Native Host'un tek yapılandırılmış
workspace'ini salt okunur kontrol eder ve yalnız tarayıcı belleğinde sürümlü plan
önizlemesi üretir; bu plan Control Plane'e yazılmaz ve çalıştırılamaz. Genel
plan için kimliği doğrulanmış onay ve kalıcı audit uygulanmamıştır; yalnız
sabit `system.health` için dar local runner otoritesi vardır. R3/R4 recovery ve
tam P9 approval workflow hâlâ açıktır.

## Teknik ek

### Önkoşullar ve çalıştırma

- Node.js 20.19+ veya 22.12+ ve npm.
- Ayrı olarak, önceden çalıştırılmış ve yalnız yerel erişime uygun biçimde
  yapılandırılmış Control Plane. UI mevcut stack'i başlatmaz veya değiştirmez.
- Control Plane erişilemiyorsa UI yine açılır ve hataları gösterir.

Bu klasörde Windows PowerShell, macOS veya Linux terminalinden:

```text
npm ci
npm run dev
```

Tarayıcı: **http://127.0.0.1:5173**. Port kullanımda ise sunucu otomatik başka
porta geçmek yerine hata verir. Durdurmak için terminalde Ctrl+C kullanın.
Geliştirme sunucusu yalnız `127.0.0.1` adresine bağlanır.

### API yapılandırması

Varsayılan API adresi `http://127.0.0.1:8080`'dir. Başka bir yerel port için
sunucu başlamadan önce `HIC_API_URL` ayarlayın:

```powershell
$env:HIC_API_URL = 'http://127.0.0.1:18080'
npm run dev
```

```bash
HIC_API_URL=http://127.0.0.1:18080 npm run dev
```

Yalnız HTTP, tam IPv4 loopback adresi `127.0.0.1` ve port kabul edilir;
credential, path, query, hostname ve uzak adresler reddedilir. Bu ayar yalnız
Vite geliştirme sürecinde kullanılır, browser bundle'ına konmaz. Podman
machine IP'si veya uzak bir API bu sürümde desteklenmez; güvenli bir loopback
erişimi ayrıca mevcut değilse altyapıyı değiştirmeden API erişimi kullanılamaz.

Geliştirme proxy'si yalnız allowlist edilmiş GET yollarını (`/health`, `/tasks`,
`/tasks/{guid}`, `/plans`, `/auth/csrf`, `/auth/session`, `/account/me`) ve
`POST /api/tasks` yolunu iletir. `/api/personal/tasks` için oturuma bağlı GET
ve CSRF korumalı POST, `/api/personal/tasks/{id}` için yalnız GET iletilir;
yalnız user session ve antiforgery cookie'leri aktarılır. Kişisel görev
oluşturma body sınırı 16 KiB'dır. Local Runner için yalnız session açma,
capability/intent/run okuma, exact intent onayı ve allowlist edilmiş run
başlatma yolları eklenmiştir. HIC user session akışı `/auth`, `/account/me` ve kişisel görevler için ayrıca allowlist edilmiştir; bu akışta yalnız
`hic-user-session` ve `hic-antiforgery` cookie'leri iletilir. Local Runner'a ve
diğer yollara cookie aktarılmaz. Diğer yöntemler, yollar (ör. Worker
`/approve` ve `/retry`) ve query string'ler reddedilir. Tüm `/api` isteklerinde
`Host` başlığı `127.0.0.1:<port>` olmalıdır (DNS rebinding koruması); başka bir
`Origin` ile gelen GET'ler reddedilir.

`POST /api/tasks` yalnız şu koşullarda iletilir:

- `Origin` tam olarak `http://127.0.0.1:<port>`, `Sec-Fetch-Site` yok veya
  `same-origin` ve `X-HIC-Request: command-center` başlığı mevcut (CSRF
  koruması).
- `Authorization`/`Proxy-Authorization` yok; `Content-Type: application/json`,
  sıkıştırılmamış gövde, en fazla 64 KiB, geçerli UTF-8 JSON.
- Gövde yalnız `title` (zorunlu, en fazla 200 karakter) ve `description`
  (zorunlu, en fazla 8.000 karakter) alanlarını içerir; proxy bu iki alanı
  yeniden serialize ederek iletir.
- Ret yanıtları `text/plain` ve `X-HIC-Proxy-Error: rejected` başlığıyla döner;
  kullanıcı girdisi yanıtta tekrarlanmaz.

Upstream ve gövde okuma zaman aşımı 8 saniyedir; bağlantı kurulamazsa 502
(`unreachable`), bağlantı yarıda kesilirse 502 (`interrupted`), zaman aşımında
504 döner. `/auth/csrf` sunucu antiforgery request token'ı ve HttpOnly cookie
sağlar. Login ve logout, yapılandırılmış origin, aynı-origin fetch sinyali ve
CSRF cookie/header çifti olmadan proxy'den geçirilmez. Login kimlik bilgileri
yalnız normalize edilmiş e-posta/kullanıcı adı ve parola alanlarıdır; istek
4 KiB ile sınırlıdır. Yanlış parola ve bilinmeyen hesap aynı genel 401
yanıtını alır; login denemeleri IP başına 15 dakikada beş istekle sınırlıdır.
User session ASP.NET Core korumalı, HttpOnly, SameSite=Strict cookie kullanır;
oturum 15 dakika sabit ömürlüdür, DB'de kullanıcı UUID'sine bağlanır ve logout
ile revoke edilir. Login throttling mevcut uygulama process'inde tutulur; çoklu
instance dağıtımında bu koruma global değildir ve ayrıca dağıtık/edge rate limit
gerekir. HTTPS dışı Secure cookie yalnız Development ortamında
loopback geliştirme akışı için devre dışıdır; diğer ortamlarda Secure zorunludur.

Control Plane için `HIC_AUTH_TRUSTED_ORIGIN` tam UI origin'ine ayarlanmalıdır
(ör. Development'ta `http://127.0.0.1:19482` — `HIC_WEB_PORT` değiştirilirse o
port; diğer ortamlarda HTTPS). Local Compose bunu `.env` dosyasındaki
`HIC_AUTH_TRUSTED_ORIGIN` ile Control Plane'e aktarır; UI portu değiştirilirse
bu değeri de güncelleyin.
Değer eksik veya geçersizse login/logout fail-closed olarak devre dışıdır.
`012-hic-user-sessions.sql`, `010-user-identities.sql` ve
`011-local-credentials.sql` sonrasında yalnız elle uygulanacak additive
migration'dır; Control Plane başlangıcında otomatik çalışmaz. Bu login
kontratı için Web UI login ekranı ve kişisel görev entegrasyonu vardır.
Kişisel görevler için `010-user-identities.sql` sonrasında
`014-personal-tasks.sql` gereklidir; uygulama migration'ı otomatik çalıştırmaz.

Kişisel konuşma mesajları için mevcut bir veritabanında, yeni mesaj endpoint'i
istek kabul etmeden önce schema'nın hazır olduğunu doğrulayın:

1. `010-user-identities.sql` uygulanmış olmalıdır. Konuşma tabloları henüz
   yoksa, ardından `015-personal-conversations.sql` uygulanır.
2. `015` sonrasında, henüz uygulanmamışsa
   [016-personal-conversation-messages.sql](../ControlPlane/Migrations/016-personal-conversation-messages.sql)
   uygulanır. `017-registration-invites.sql` davetli kayıt içindir ve mesaj
   tablosunun önkoşulu değildir.
3. Migration'lar manuel, opt-in ve otomatik başlangıç işleminin dışındadır;
   dosyalar tekrar çalıştırılabilir değildir. Önce mevcut schema durumunu
   doğrulayın; uygulanmış migration'ı yeniden çalıştırmayın. `016` eksikse
   mesaj okuma ve gönderme uçları veritabanı hatası verir.

Önce yalnız ayrı, disposable PostgreSQL üzerinde doğrulama yapın. Mevcut bir
veritabanına uygulama veya servisi yeniden başlatma için ayrıca açık onay
gerekir; bu not uygulama ya da deployment izni değildir.

Bu sınırlı auth işi genel authentication veya authorization tamamlandı demek
değildir ve Control Plane'i doğrudan erişime karşı korumaz. `/account/me`
yalnız sunucunun cookie principal'ından gelen HIC UUID'sine bağlanır. `/health`,
`/diagnostics/local`, `/tasks` altındaki listeleme/oluşturma/okuma/onay/retry/
status/execution işlemleri ve `/plans` altındaki listeleme/oluşturma/onay
işlemleri hâlâ bu user policy ile korunmuyor; Worker çağrıları da aynı yüzeyin
parçasıdır. Local Runner'a özel API ayrı olarak `HIC_LOCAL_OPERATOR_TOKEN` ile
açılan 15 dakikalık
operator session'ı ister ve actor kimliğini `HIC_LOCAL_OPERATOR_ID` üzerinden
bağlar. Bootstrap token yalnız yerel proxy üzerinden gönderilir, browser
storage'a veya task/audit kayıtlarına yazılmaz. Session token yalnız sayfa
belleğinde tutulur.

Local Runner için Control Plane ortamında en az 32 kriptografik rastgele
byte'ın Base64 değeri olan `HIC_LOCAL_OPERATOR_TOKEN` ve sabit, boş olmayan
GUID `HIC_LOCAL_OPERATOR_ID` ayrıca yapılandırılmalıdır. Bu token'ı repoya,
terminal kaydına veya issue'lara yazmayın. Control Plane schema v4'ü otomatik
uygulamaz; [004-local-health-runner.sql](../../src/ControlPlane/Migrations/004-local-health-runner.sql)
yalnız açıkça onaylanmış disposable test veritabanında ve
`psql --single-transaction --set ON_ERROR_STOP=1 --file ...` ile atomik olarak
uygulanmalıdır. v4 yoksa
session ve runner endpoint'leri fail-closed şekilde kullanılamaz. Çalışan
Control Plane'i yeniden başlatmak veya herhangi bir mevcut veritabanına
migration uygulamak için ayrı açık onay gerekir.

Run onayı task ID, `updated_at_utc` sürümü, `system.health` action'ı,
`control-plane:health:read` scope'u ve SHA-256 intent hash'ine bağlanır. DB'de
tek task için tek run, queued -> running claim'i ve append-only audit event'leri
vardır; tekrar onayı aynı run'ı döndürür ve tekrar çalıştırmaz. Audit, yalnız
actor/run ID, sabit event kodu ve zaman tutar; tamamlanmış veya başka nedenle
çalıştırılamayan run'ı yeniden çalıştırma girişimi `rejected` event'i ekler.
Sonuçta yalnız Control Plane,
PostgreSQL, Redis ve Worker için güvenli durum kategorileri saklanır; ham
exception, connection string, prompt veya credential tutulmaz. Run sırasında
Worker kuyruğu kullanılmaz.

**Güvenlik sınırı:** Bu yerel geliştirme aracı production için değildir.
Kullanılan Control Plane portunun ayrıca yalnız loopback'e bağlı ve yetkisiz
ağ erişiminden korunmuş olması gerekir. Depodaki genel Compose port mapping'i
bu güvenceyi tek başına sağlamayabilir; bu UI onu değiştirmez. Geliştirme
sunucusunu `--host 0.0.0.0` ile açmayın, ters proxy ile internete sunmayın ve
tarayıcıya secret koymayın. Güvenilmeyen yerel kullanıcılar ve tarayıcı
eklentileri de yerel verilere erişebilir. Production veya geniş kapsamlı kullanım için kalan route'larda authentication,
kaynak sahipliği/tenant authorization, TLS, izolasyon ve audit ayrıca
tasarlanmalıdır.

### Kontroller

```text
npm run build
npm test
```

Build TypeScript kontrolünü ve Vite üretim bundle'ını oluşturur. Bundle tek
başına API proxy'si içermez; desteklenen yerel kullanım `npm run dev`'dir.
Testler sentetik yanıtlarla ve sahte upstream sunucusuyla çalışır; gerçek task\nveya altyapı oluşturmaz.

### Mevcut ekranlar ve sınırlar

- **Planning:** Native Host'tan yalnızca yapılandırılmış workspace için başarılı
  read-only Git checkout kontrolü alındıktan sonra bu tek repository seçilebilir.
  Plan, yerel deterministik bir şablondur; içerik, sürüm ve SHA-256 hash içerir.
  Provider/Worker durumları için probe yapılmaz; provider'lar doğrulanana kadar
  hazır sayılmaz. Plan önizleme olayları sadece sayfa belleğinde tutulur; bu
  güvenilir veya kalıcı audit değildir. Genel plan için authenticated actor ve
  hash'e bağlı approval receipt olmadığından Approve devre dışıdır. Local
  Runner onayı bu Planning önizlemesini yetkilendirmez.
- **Command Center:** Request (zorunlu) ve Title (isteğe bağlı) alanları.
  Title boşsa isteğin ilk dolu satırından en fazla 80 karakterlik başlık
  türetilir. Enter yeni satır ekler; Ctrl+Enter (macOS'ta ⌘+Enter) veya düğme
  gönderir. Gönderim tek seferliktir (çift tıklama korumalı), otomatik retry
  yoktur. Başarıda "Created as Draft — not executed" mesajı, task ID'si ve
  task detayına geçiş düğmesi gösterilir. Kesin hatalarda girilen metin
  korunur. Sonucu belirsiz durumlarda (zaman aşımı, bağlantı kesilmesi,
  Control Plane 5xx, beklenmeyen yanıt) task oluşmuş olabilir: yeni gönderim,
  Tasks listesi başarıyla yenilenene kadar kilitlenir.
- **Local Runner:** önce yerel operator bootstrap token ile kısa ömürlü session
  açılır, sonra Draft task seçilip server'ın sunduğu sabit action, scope,
  task-version ve hash incelenir. Açık `Approve and run system.health`
  onayından sonra bir defalık run kaydı oluşturulur; aynı ekran queued/running
  durumunu, kalıcı audit event'lerini ve kategorize edilmiş sonucu gösterir.
  Task status Draft kalır; Agent Worker, provider, model, shell ve arbitrary
  action çağrısı yoktur. Runner schema v4 yoksa endpoint'ler çalışmaz.
- **Overview:** `/health`, `/tasks`, `/plans`; durum sayıları, son task'lar ve
  üç isteğin tümünün son başarılı refresh zamanı. Health yalnız API'nin health
  yanıtıdır, PostgreSQL/Redis/Worker sağlık garantisi değildir.
- **Tasks:** `/tasks` ve `/tasks/{id}`; mevcut durum, deneme sayısı, sonuç ve
  hata alanları. Audit/execution geçmişi bu read API'de mevcut değildir.
- **Plans:** `/plans`; gerçek plan alanları. Plan–task ilişkileri ve dependency
  graph API tarafından sunulmaz.
- **Agents**, **Models & Providers**, **Approvals:** yalnız gelecek yetenekleri
  açıklayan placeholder ekranlar; onay/ret düğmesi veya model çağrısı yoktur.
- Local Runner'daki sabit, insan-onaylı `system.health` run'ı dışında task
  mutasyonu (Worker approve, retry, dispatch), LLM çağrısı, GitHub yazma
  işlemi, secret/token/maliyet ölçümü, repository editing, genel komut
  execution veya deployment yapılmaz.


## Offline unsent input

Command Center keeps **one unsent text buffer** in this browser profile's `localStorage` while typing, even if Control Plane/WSL is offline. It is not a persisted Control Plane task, not encrypted, and must not contain secrets. It does not sync or submit automatically; only the explicit `Create Draft task` click sends a request. On a confirmed 201 Draft creation the local text is cleared. When a POST outcome cannot be confirmed, an `uncertain` lock is saved across page reloads to prevent blind retry until the real task list is checked. Browser/profile clearing, private browsing, storage denial and simultaneous tabs may affect availability; the UI warns when local saving fails. To access this feature, a new built UI must actually be running; a pre-existing 5180 dev server does not automatically update until it serves the updated checkout.
