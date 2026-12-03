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
`/tasks/{guid}`, `/auth/csrf`, `/auth/session`, `/account/me`) ve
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
User session ASP.NET Core korumalı, HttpOnly, SameSite=Lax kalıcı cookie kullanır;
`Expires` ve sunucu oturumu 15 dakika sabit ömürlüdür; sliding renewal yoktur.
Cookie tarayıcı yeniden açıldığında yalnız kalan ömrü boyunca kullanılabilir.
Oturum DB'de kullanıcı UUID'sine bağlanır; her istekte aktif DB kaydı yeniden
doğrulanır ve DB erişim hatasında kapalı kalır. Logout DB kaydını revoke eder:
process yeniden başlatılsa bile eski cookie ile `/account/me` ve kişisel
endpoint'ler 401 döner. Eksik, bozuk, süresi dolmuş veya DB'de bulunmayan/revoke
edilmiş oturumlar da aynı şekilde reddedilir. Proxy/UI uyumluluğu için
`/auth/session` anonim veya geçersiz oturumda bilinçli olarak HTTP 200 ve
`authenticated:false` döner; bu yanıt yetki vermez.
Antiforgery cookie SameSite=Strict kalır; login/logout için origin ve CSRF
cookie/header doğrulaması gevşetilmemiştir.
Login throttling mevcut uygulama process'inde tutulur; çoklu
instance dağıtımında bu koruma global değildir ve ayrıca dağıtık/edge rate limit
gerekir. HTTPS dışı Secure cookie yalnız Development ortamında
loopback geliştirme akışı için devre dışıdır; diğer ortamlarda Secure zorunludur.

### Oturum kalıcılığı: yönetici özeti

Kapsam yalnız aynı OS kullanıcısı ve aynı disk keyring'iyle **Control Plane
process restart** ve **tarayıcıyı kapatıp yeniden açma**dır; container recreation,
volume oluşturma, paylaşılan keyring veya çoklu replica kurulumu bu değişiklikte
yoktur. Cookie'nin ve DB kaydının son kullanma süresi restart ile uzamaz.
Keyring kaybolur veya değiştirilirse mevcut cookie'ler geçersiz olur ve yeniden
giriş gerekir. Önceki örtük Data Protection konumu/uygulama kimliğinden bu açık
konum/sabit kimliğe geçişte de bir defalık yeniden giriş beklenmelidir; eski
anahtarlar kopyalanmaz veya dışa aktarılmaz.

### Oturum kalıcılığı: teknik ek ve tekrar kontrolü

Control Plane Data Protection anahtarlarını açıkça diske yazar. Varsayılan,
çalıştıran OS kullanıcısının `Environment.SpecialFolder.LocalApplicationData`
dizini altında `HIC/ControlPlane/DataProtection-Keys` konumudur (örneğin Linux'ta
`~/.local/share/HIC/ControlPlane/DataProtection-Keys`).
Sabit, yalnız bu uygulamaya ait discriminator
`HIC.ControlPlane.Authentication.v1` değeridir. Gerekiyorsa
`HIC_AUTH_KEYRING_DIRECTORY` tam/absolute dizin yoluyla konumu değiştirir;
relative/boş değer başlangıçta reddedilir. Operatör bu dizini checkout, kaynak
kontrolü ve diğer uygulamaların keyring'leri dışında tutmalıdır; başka servisle
paylaşım yapılandırılmaz. Yol ve OS kullanıcı kimliği process restart boyunca
aynı kalmalıdır. Container'ın yazılabilir katmanının silinmesi halinde kalıcılık
garantisi yoktur; burada volume/provisioning eklenmemiştir.

Unix'te keyring dizini uygulama tarafından `0700` yapılır; Windows'ta OS kullanıcı
profilinin ACL'leri geçerlidir ve operatör erişimi ayrıca denetlemelidir.
Açık disk repository kullanıldığından uygulama anahtarları varsayılan olarak
diskte şifrelenmez; bulut KMS/şifreleme sağlayıcısı seçilmemiştir. OS yöneticisi,
aynı OS kullanıcısı veya disk/yedek erişimi olan kişiler anahtarları okuyabilir;
OS erişim ve yedekleme politikaları ayrıca korunmalıdır. Anahtarları repoya,
yanıta veya loga koymayın. Data Protection log kategorileri, Debug/Trace
yapılandırılsa bile key XML sızıntısını önlemek için uygulamada kapatılmıştır.

Tekrar edilebilir tarayıcı kontrolü (gerçek hesap/sır yerine onaylı test
ortamında 3–5 ayrı sentetik hesap):

1. Her hesap için ayrı normal tarayıcı profili kullanın (private/incognito değil).
   Giriş yapıp `/account/me` kimliğini ve yalnız o hesabın kişisel verilerini
   doğrulayın. DevTools'ta session cookie'nin HttpOnly, SameSite=Lax, sonlu
   yaklaşık 15 dakikalık Expires ve HTTPS'te Secure olduğunu kontrol edin;
   cookie değerini kopyalamayın/loglamayın.
2. Tüm tarayıcı process'lerini kapatıp aynı profilleri 15 dakika dolmadan yeniden
   açın. OS kullanıcısını/keyring'i değiştirmeden yalnız Control Plane process'ini
   de yeniden başlatın (container recreate değil). Hesapların kendi kimliği ve
   kişisel verileri korunmalı; hesaplar birbirine karışmamalıdır.
3. Bir hesapta logout yapın, process'i yeniden başlatın ve aynı profili yeniden
   açın: giriş istenmeli; diğer hesapların süresi dolmamış oturumları çalışmalıdır.
4. 15 dakikalık sabit ömür dolunca ayrıcalıklı isteklerin 401, `/auth/session`
   kontrolünün 200/`authenticated:false` verdiğini ve UI'ın kişisel verileri
   temizlediğini doğrulayın. Eksik CSRF veya yanlış origin ile logout reddedilmelidir.

CI'daki `UserSessionRestartTests` gerçek Control Plane child-process'lerini
durdurup başlatır; kalıcı cookie header'ını, iki hesap izolasyonunu, logout ve
geçersiz DB kayıtlarını, keyring kaybını ve CSRF reddini doğrular.
`HIC_R1_TEST_POSTGRES` yalnız fixture'ın işaretli disposable test DB/rolünü,
`HIC_R1_TEST_REDIS=127.0.0.1:26379` yalnız disposable Redis'i göstermelidir.
Bu HTTP testleri gerçek tarayıcı process'ini kapatıp açtığımıza veya container
recreation dayanıklılığına kanıt değildir; tarayıcı adımları ayrıca uygulanır.

Control Plane için `HIC_AUTH_TRUSTED_ORIGIN` tam UI origin'ine ayarlanmalıdır
(ör. Development'ta `http://127.0.0.1:19482` — `HIC_WEB_PORT` değiştirilirse o
port; diğer ortamlarda HTTPS). Local Compose bunu `.env` dosyasındaki
`HIC_AUTH_TRUSTED_ORIGIN` ile Control Plane'e aktarır; UI portu değiştirilirse
bu değeri de güncelleyin.
Değer eksik veya geçersizse login/logout fail-closed olarak devre dışıdır.
Ürün migration'ları `010`–`015`, `017`–`019` Control Plane başlangıcında
varsayılan olarak otomatik uygulanır; managed stack bunları Control Plane'den
önce aynı runner ile çalıştırır. Bu login kontratı için Web UI login ekranı
ve kişisel görev entegrasyonu vardır.

Bu sınırlı auth işi genel authentication veya authorization tamamlandı demek
değildir ve Control Plane'i doğrudan erişime karşı korumaz. `/account/me`
yalnız sunucunun cookie principal'ından gelen HIC UUID'sine bağlanır. `/health`,
`/diagnostics/local`, `/tasks` altındaki listeleme/oluşturma/okuma/execution işlemleri bu user
policy ile korunmuyor; onay operatör oturumu, durum yazımı yalnız Worker servis
kimliği (`HIC_WORKER_SERVICE_TOKEN`) ile korunur. `/tasks/{id}/retry` ve `/plans*`
uçları kaldırıldı (PR #270). Local Runner'a özel API ayrı olarak `HIC_LOCAL_OPERATOR_TOKEN` ile
açılan 15 dakikalık
operator session'ı ister ve actor kimliğini `HIC_LOCAL_OPERATOR_ID` üzerinden
bağlar. Bootstrap token yalnız yerel proxy üzerinden gönderilir, browser
storage'a veya task/audit kayıtlarına yazılmaz. Session token yalnız sayfa
belleğinde tutulur.

Local Runner için Control Plane ortamında en az 32 kriptografik rastgele
byte'ın Base64 değeri olan `HIC_LOCAL_OPERATOR_TOKEN` ve sabit, boş olmayan
GUID `HIC_LOCAL_OPERATOR_ID` ayrıca yapılandırılmalıdır. Bu token'ı repoya,
terminal kaydına veya issue'lara yazmayın. Control Plane schema v4'ü otomatik
uygulamaz; `003` ve `004` ayrı onay gerektiren migration'lardır ve ürün
migration runner'ına dahil değildir. [004-local-health-runner.sql](../../src/ControlPlane/Migrations/004-local-health-runner.sql)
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
- **Overview:** `/health`, `/tasks`; durum sayıları, son task'lar ve
  iki isteğin tümünün son başarılı refresh zamanı. Health yalnız API'nin health
  yanıtıdır, PostgreSQL/Redis/Worker sağlık garantisi değildir.
- **Tasks:** `/tasks` ve `/tasks/{id}`; mevcut durum, deneme sayısı, sonuç ve
  hata alanları. Audit/execution geçmişi bu read API'de mevcut değildir.
- **Agents**, **Models & Providers**, **Approvals:** yalnız gelecek yetenekleri
  açıklayan placeholder ekranlar; onay/ret düğmesi veya model çağrısı yoktur.
- Local Runner'daki sabit, insan-onaylı `system.health` run'ı dışında task
  mutasyonu (Worker approve, retry, dispatch), LLM çağrısı, GitHub yazma
  işlemi, secret/token/maliyet ölçümü, repository editing, genel komut
  execution veya deployment yapılmaz.


## Offline unsent input

Command Center keeps **one unsent text buffer** in this browser profile's `localStorage` while typing, even if Control Plane/WSL is offline. It is not a persisted Control Plane task, not encrypted, and must not contain secrets. It does not sync or submit automatically; only the explicit `Create Draft task` click sends a request. On a confirmed 201 Draft creation the local text is cleared. When a POST outcome cannot be confirmed, an `uncertain` lock is saved across page reloads to prevent blind retry until the real task list is checked. Browser/profile clearing, private browsing, storage denial and simultaneous tabs may affect availability; the UI warns when local saving fails. To access this feature, a new built UI must actually be running; a pre-existing 5180 dev server does not automatically update until it serves the updated checkout.
