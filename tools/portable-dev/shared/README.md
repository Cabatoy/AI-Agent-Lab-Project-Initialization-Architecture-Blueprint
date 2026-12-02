# Paylaşılan geliştirme koordinasyonu

Bu ayrı servis model sağlayıcısı seçmez ve ajan çalıştırmaz. Ürün çalışma
zamanını, mevcut onay kapılarını veya scheduler politikasını değiştirmez.
Servis izole bir prototiptir. Üretim dağıtımı, canlı migration ve paylaşılan
koordinatörün etkinleştirilmesi bu değişiklikle onaylanmaz.
`contracts/development/automation-policy.v1.yaml` içindeki
`durable_shared_claim_store: unverified` bayrağı durur.

## Güvenlik sınırı

- HTTPS karşılıklı TLS gerektirir. Sunucu, CA tarafından doğrulanan sertifikanın
  SHA-256 DER fingerprint değerini dışarıdan sağlanan principal dosyasıyla
  eşleştirir. Her principal yalnızca belirtilen issue numaralarına erişir;
  sağlayıcı adı yetki vermez. Değişen principal veya sertifika yapılandırması
  için servis yeniden başlatılmalıdır.
- `recoverBlocked` alanı yoksa veya `false` ise principal blocked görev
  açamaz. Yalnızca aynı issue kapsamına sahip ve `recoverBlocked: true` olan
  bir principal `POST /v1/tasks/{issue}/recover` çağırabilir. Bu, sıradan claim
  yetkisinden ayrı bir operatör onayıdır. SQLite referansındaki
  `reopen_blocked()` operatörü doğrulamaz; blocked görev bu HTTPS servisi
  dışında açılmamalıdır.
- Principal dosyası, sertifikalar, anahtarlar ve veritabanı bağlantısı Git
  dışında yönetilir. PostgreSQL bağlantısında tek TCP host,
  `sslmode=verify-full` ve `sslrootcert` zorunludur. Servis şema oluşturmaz
  veya migration çalıştırmaz. `schema.sql` yalnızca `hic_coord_test_` önekli,
  bu iş için açılmış ve iş bitince silinen bir veritabanına uygulanır.
- Lease değeri istemci tarafından `CoordinationAdapter.new_lease()` ile
  üretilir. Sunucu yalnızca SHA-256 özetini saklar; bu özet fencing token
  olarak karşılaştırılır ve istemciye geri verilmez. Hata gövdesi, istemci
  istisnasının metni ve servis logu lease değerini veya bu özeti içermez.
  Beklenmeyen bir hata istemciye `coordination request failed` olarak döner;
  veritabanı hatasının metni aktarılmaz.
- Handover metni ve `evidenceReference` aynı istekteki lease değerini veya
  fencing özetini taşıyamaz. Evidence referansı 8–256 karakterdir, yalnızca
  `A-Za-z0-9._:/-` içerir ve secret, password, token, bearer, credential veya
  api key parçası barındıramaz. Sunucu serbest metindeki bütün sırları tespit
  etmez; gönderilen handover ve kanıt referansı redakte edilmiş olmalıdır.

Principal dosyası örneği (fingerprint yer tutucudur):

```json
{
  "<64-lowercase-hex-certificate-fingerprint>": {
    "agentId": "agent-a",
    "issues": [243]
  },
  "<operator-certificate-fingerprint>": {
    "agentId": "operator-1",
    "issues": [243],
    "recoverBlocked": true
  }
}
```

`HIC_COORDINATION_PRINCIPALS`, `HIC_COORDINATION_CERT`,
`HIC_COORDINATION_KEY`, `HIC_COORDINATION_CLIENT_CA` dosya yollarını;
`HIC_COORDINATION_DATABASE` TLS doğrulamalı libpq bağlantısını belirtir.
İsteğe bağlı `HIC_COORDINATION_HOST` ve `HIC_COORDINATION_PORT` varsayılan
olarak `127.0.0.1:8443` değerindedir. `Containerfile` OCI imajını üretir;
altyapı kurmaz. `disposable_postgres.sh` yalnızca kendi
`hic-shared-coord-pg` konteynerini ve `hic_coord_test_ci` veritabanını
oluşturur, sonra siler.

## Protokol

`GET /v1/tasks/{issue}` durumu ve son handover belgesini döndürür. `active`
yalnızca state `claimed` ve lease süresi dolmamışsa `true` olur. `released`,
`blocked` ve `completed` hiçbiri aktif sayılmaz; süresi dolmuş claim de aktif
değildir.
`POST /v1/tasks/{issue}/claim` ve `/heartbeat`, `leaseId` ile `leaseSeconds`
(1–3600) alır. Aktif sahibi aynı lease ile claim'i yenileyebilir. Başka sahip,
süresi dolmuş lease veya daha önce kullanılmış bir lease `409` alır.
`POST /v1/tasks/{issue}/handover` `released`, `blocked` veya `completed`
yazabilir. Aynı `eventId` ve aynı istek özeti idempotenttir. Aynı `eventId`
farklı gövdeyle gelirse `409` döner ve kayıt değişmez; sessiz tekrar yoktur.
`released` görev yeni bir lease ile alınabilir. `blocked` ve `completed`
sıradan claim ile açılmaz.
`POST /v1/tasks/{issue}/recover` yalnız yetkili principal ile, blocked görevde,
yeni bir lease, `recoveryId` ve redakte `evidenceReference` ile çalışır.
Aynı kimlik ve aynı kanıt referansı, yeni lease hâlâ aktifken lease süresini
uzatmadan tekrarlanabilir. Completed görev terminaldir. Recovery yanıtı lease
değerini içermez.

## Doğrulama

`python3 -m unittest tests.shared_coordination_tests` sertifika, kapsam,
recovery yetkisi ve hata metnini sahte store ile sınar. PostgreSQL kanıtı
değildir.
`tests.shared_coordination_integration_tests` yalnızca `hic_coord_test_`
önekli, `sslmode=verify-full` bağlantıda geçici şema açar. `HIC_COORDINATION_TEST_REQUIRED=1`
iken DSN yoksa test atlanmaz, hata verir. Atlanan test başarı sayılmaz.
`bash tools/portable-dev/shared/disposable_postgres.sh start|test|image|stop`
ayrılmış PostgreSQL 16 konteynerini kurar, entegrasyon testini çalıştırır,
OCI imajını build edip bir claim dener ve konteyneri siler.

## Devir teslim — 2026-12-02

Bu not PR #248 (`p0/shared-coordination-service`) içindir. Yığın
#244 → #245 → #246 → #247 → #248 olarak kalır. #249'un dalına ve #247'nin
dalına bu değişiklik yazılmadı.

Yerel kanıt, üretim veya paylaşılan bir veritabanına bağlanmadan alındı:

- `python3 -m unittest tests.shared_coordination_tests tests.portability_contract_tests tests.portable_dev_coordination_tests`:
  38 test, 1.568 saniye, `OK`. `expectedFailure` yoktur. Test CA sertifikası
  `keyUsage=keyCertSign` taşır; GitHub Actions üzerindeki OpenSSL bu uzantı
  olmadan doğrulamayı reddeder.
- İlk PostgreSQL kanıtı, bu VM'de `initdb` ile açılan PostgreSQL 16.15
  kümesidir. Adres `127.0.0.1:54329`, veritabanı `hic_coord_test_local`,
  rol `hic_coord_runner` (superuser değil), `sslmode=verify-full`.
  `python3 -m unittest -v tests.shared_coordination_integration_tests`:
  6 test, 4.428 saniye, `OK`. Atlanan test yoktur.
- Aynı test, `postgres:16-alpine` (sunucu 16.16) konteynerinde
  `127.0.0.1:54331` ve `hic_coord_test_ci` ile tekrarlandı:
  6 test, 4.346 saniye, `OK`. Kapsam: atomik claim, lease bitiminde ikinci
  istemcinin devralması, eski sahibin reddi, fencing özetinin saklanması,
  terminal görevde `active=false`, farklı event gövdesinin `409` alması,
  yetkisiz recovery'nin `403` alması ve yetkili recovery.
- `bash tools/portable-dev/shared/disposable_postgres.sh image` imajı
  `hic-coord:ci` olarak build etti. Konteyner `GET /v1/tasks/243` için 404
  döndü, ardından bir claim kabul etti ve aktif claim'i okudu. Logda parola
  veya lease değeri yoktu.

`9fa3ad9` bu dala merge edildikten sonra offline suite 41 test, 1.736 saniye,
`OK` verdi. `disposable_postgres.sh` ile `hic_coord_test_ci` üzerinde
entegrasyon 6 test, 4.212 saniye, `OK` verdi; atlanan test yoktur.

#247 başı `9fa3ad9`, force-push olmadan bu dala merge edildi. SQLite
referansında aynı event id ve aynı kanonik payload idempotenttir. Farklı
payload veya issue `EventConflict` yükseltir; bu, HTTP 409 karşılığıdır ve
saklanan satırı değiştirmez. Lease kimliği ve fencing özeti o referansın hata
metninde de yoktur. HTTPS servisi aynı sınırı request özetiyle uygular.

#249 (`cursor/cold-start-handover-mock-2061`, `b7a5fb2`) yeniden yazılmamalı
ve bu dala kopyalanmamalıdır. Dosyaları çakışmaz: `cold_start_mock.py`,
`COLD_START.md`, `tests/portable_dev_cold_start_tests.py` ve
`.github/workflows/hic-cold-start-mock.yml`. Önerilen sıra: #248 incelendikten
sonra #249 dalını `p0/shared-coordination-service` üzerine rebase edip PR
tabanını bu dal yapmak. Workflow şu an yalnız `main` için tetiklenir; rebase
sırasında yığın tabanını da kapsamalı ve `COLD_START.md` içindeki " #248
bitmedi" cümleleri güncellenmelidir.

Mock fixture'ları bu API'ye şöyle oturur:

- `unassigned-readonly`: yazma yetkisi yok. Claim veya recover çağrılmaz.
- `draft-pr-without-permission`: ikinci bir PR açılmaz. API'de aktif lease
  varken ikinci claim `409` döner; released veya süresi dolmuş görevde yeni
  lease ile claim serbesttir. PR açma kararı mock'ta kalır.
- `draft-pr-with-permission`: mevcut işe dönülür. Bu, `GET` sonrası aynı
  sahipse heartbeat, değilse yeni lease ile claim demektir. İkinci PR açılmaz.
- `lost-write-reread`: kayıp yanıtta aynı `eventId` tekrarlanır. Farklı gövde
  ikinci bir handover yazmaz.
- `stale-handover-head`: servis `lastVerifiedHead` saklar, canlı PR başıyla
  karşılaştırmaz. Eski doğrulamayı atma kararı mock'tadır.
- `unconfirmed-branch-rules`: dal kuralı bilinmiyorsa mock, claim, heartbeat,
  handover ve recover çağrısından önce durur. Serviste bu alan yoktur.

#247'deki event çakışması düzeltmesi bu dala alındı. Sıradaki iş, #249'u bu
dalın üzerine oturtmak, sonra canlı GitHub üzerinde salt okunur bir devir
provası ve sahibin portability onayıdır. #229 ve RunWithHIC bu kapsama girmedi.
Üretim veritabanı ve Developer Relay kullanılmadı.

## Sahip araçları

Süreç rehberi `docs-md/development-continuity.md` içindeki "Sahip araçları"
bölümündedir. Kısa hali: iş verirken issue veya PR, kapsam, kabul ölçütü ve
beklenen test çıktısı yazılır; süren işin talimatı kendi PR'ından gider.
Sağlayıcı erişim, maliyet ve uygunlukla seçilir. Ek ücretli abonelik veya API
harcaması varsayılmaz. Test çalışmadan iş bitmiş sayılmaz ve atlanan test
kanıt değildir. Hata yeniden üretilir, hipotez sınanır, aynı kontrol düzeltme
sonrası tekrarlanır. Geniş değişiklik ayrı dalda ve kısa planla yapılır. Merge
öncesi diff ve aynı başın CI sonucu incelenir. Raporda PR, commit, CI ve test
çıktısı bulunur. ChatGPT Sites, görüntü üretimi ve YouTube araçları HIC
bağımlılığı değildir. İlk gerçek demo ücretsiz barındırılan bir API
sağlayıcısıdır; yerel veya self-hosted sağlayıcılar faz 2'dir.
