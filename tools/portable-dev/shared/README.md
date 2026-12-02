# Paylaşılan geliştirme koordinasyonu

Bu ayrı servis, model sağlayıcısı seçmez ve ajan çalıştırmaz. Ürün çalışma
zamanını, mevcut onay kapılarını veya scheduler politikasını değiştirmez.
Uygulama yalnızca incelemeye yönelik bir prototiptir; üretim dağıtımı,
operasyonel güvenlik ve bağımsız PostgreSQL entegrasyonu henüz doğrulanmamıştır.
Blocked görevlerin yetkili operatör tarafından yeniden açılması henüz
uygulanmamıştır; bu görevler fail-closed kalır.
Bilinen hata: `GET` yanıtındaki `active`, `released`, `blocked` veya
`completed` durumda lease süresi henüz dolmadıysa yanlışlıkla `true` olabilir.
Bu hata giderilip gerçek veritabanı üzerinde doğrulanmadan servis kullanılmamalıdır.

## Güvenlik sınırı

- HTTPS karşılıklı TLS gerektirir. Sunucu CA tarafından doğrulanan sertifikanın
  SHA-256 DER fingerprint değerini dışarıdan sağlanan principal dosyasıyla
  eşleştirir. Her principal yalnızca belirtilen issue numaralarına erişir;
  sağlayıcı adı yetki vermez. Değişen principal/sertifika yapılandırması için
  servis yeniden başlatılmalıdır.
- Principal dosyası, sertifikalar, anahtarlar ve veritabanı bağlantısı Git
  dışında yönetilir. PostgreSQL bağlantısında TCP host, `sslmode=verify-full`
  ve `sslrootcert` zorunludur. DB kullanıcısına yalnızca ilgili tablolarda
  gerekli yetkiler verilmelidir. Servis şema oluşturmaz veya migration çalıştırmaz.
- Handover içeriği bu sınırdaki yetkili ajanlarca okunabilir. Yalnızca
  redakte edilmiş, sır içermeyen bilgi ve kanıt referansları gönderin; sunucu
  sırları otomatik tespit etmez. Ağ sınırlandırması, kaynak limitleri, sertifika
  yaşam döngüsü ve bağımsız güvenlik incelemesi dağıtım öncesi gereklidir.
- Lease değeri istemci tarafından `CoordinationAdapter.new_lease()` ile
  üretilmeli ve dış sır depolama sınırında korunmalıdır. Sunucu yalnızca
  SHA-256 özetini saklar; süresi dolan veya serbest bırakılan değer tekrar
  kullanılamaz. İşlem başına süre 1–3600 saniyedir.

Principal dosyası örneği (fingerprint yer tutucudur):

```json
{
  "<64-lowercase-hex-certificate-fingerprint>": {
    "agentId": "agent-a",
    "issues": [243]
  }
}
```

`HIC_COORDINATION_PRINCIPALS`, `HIC_COORDINATION_CERT`,
`HIC_COORDINATION_KEY`, `HIC_COORDINATION_CLIENT_CA` dosya yollarını;
`HIC_COORDINATION_DATABASE` TLS doğrulamalı libpq bağlantısını belirtir.
İsteğe bağlı `HIC_COORDINATION_HOST` ve `HIC_COORDINATION_PORT` varsayılan
olarak `127.0.0.1:8443` değerindedir. Container dışından erişim için ağ
politikasına uygun bind adresi ayrıca ayarlanmalıdır. `Containerfile`, OCI
uyumlu bir container oluşturmak içindir; altyapı kurmaz veya başlatmaz.
`schema.sql` yalnızca açıkça yetkilendirilmiş, ayrılmış test veritabanına
uygulanmalıdır.

## Protokol

`GET /v1/tasks/{issue}` mevcut durumu ve son handover'ı döndürür.
`POST /v1/tasks/{issue}/claim` ve `/heartbeat`, `leaseId` ve `leaseSeconds`
alanlarını kabul eder. Claim, aktif lease sahibi tarafından aynı değerle
tekrarlanabilir; başka sahip veya eski lease `409` alır.
`POST /v1/tasks/{issue}/handover`, `leaseId`, `eventId`, `state` ve
`handover` alanlarını kabul eder; `state` yalnızca `released`, `blocked` veya
`completed` olabilir. `handover` nesnesi `sourceAgentId`,
`targetRequirements`, `incompleteWork`, `blockers`, `lastVerifiedHead`
alanlarını içerir. Aynı event ve içerik idempotenttir; farklı içerikle event
tekrarı reddedilir. `released` görev yeni lease ile alınabilir; `blocked` ve
`completed` sıradan claim ile açılamaz.

## Doğrulama

`python -m unittest tests.shared_coordination_tests` sertifika, kimlik, scope ve
istemci HTTPS sınırlarını sahte store ile sınar; PostgreSQL doğrulaması
değildir. `tests.shared_coordination_integration_tests` yalnızca açık
`HIC_COORDINATION_TEST_DSN` ile çalışan, `hic_coord_test_` önekli ayrılmış
veritabanında geçici bir şema oluşturur ve kaldırır. Python adapter ve bağımsız
curl istemcisiyle gerçek PostgreSQL üzerinde handover'ı sınar. Bu test
veritabanı sağlanmadıkça atlanır; atlama başarı kanıtı değildir.
