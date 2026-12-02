# ADR-002 — İlk demoda ücretsiz barındırılan sağlayıcı seçimi

- Tarih: 2 Aralık 2026
- Durum: Onaylandı
- Onay sahibi: Çağatay

## Bağlam

Kişisel bir iş, kullanıcı bir sağlayıcı seçmeden başlarsa ya `Draft` kalıyor ya da Worker'ın `MODEL_PROVIDER=disabled` varsayılanına düşüyordu. Bu varsayılan bir seçim değildir.

## Karar

İlk demoda seçilebilir sağlayıcılar Groq, Google Gemini API ve OpenRouter `:free` rotasıdır. Üçü de seçilebilir. Varsayılan sağlayıcı yoktur. Kullanıcı birini açıkça seçmeden iş başlamaz. `disabled` hiçbir seçimin yerine geçmez.

Anahtar depoda, veritabanında, Redis'te ve logda tutulmaz. Ücretli katman varsayılmaz. Operatör anahtarı ve isteğe bağlı kullanıcı anahtarı aşağıdaki bölümdedir. Operatör anahtarıyla çalışan işler için Control Plane, kuyruğa eklemeden önce hesap başına UTC takvim günü sınırında PostgreSQL sayacını atomik artırır. Varsayılan sınır hesap başına günde 5 iştir; `ProviderQuota:DailyOperatorKeyJobLimit` ile yapılandırılır. Limit doluysa iş kuyruğa alınmaz ve `provider-quota-exceeded` koduyla reddedilir. Kullanıcının kendi anahtarıyla eşzamanlı çalışan istek sayaca dahil değildir.

Çevrimdışı doğrulama sağlayıcısı testler için kalır. Ollama ve kullanıcının kendi barındırdığı uç faz 2'dir (#49): listede görünür, seçilemez.

## Değerlendirilen alternatifler

Tek bir sağlayıcıyı varsayılan yapmak, kullanıcının seçimini gizler. Yerel modeli ilk demoya almak, 2 Aralık 2026 kararının tersidir.

## Sonuçlar

Kişisel çalıştırma seçilen allowlist profilini kullanır. Anahtarsız çalıştırma Worker kuyruğuna yalnız sağlayıcı kimliğiyle gider. Kullanıcının girdiği anahtar kuyruğa yazılmaz; o istek Control Plane içinde biter. Günlük sayaç yalnız hesap kimliği, UTC günü ve adet bilgisini tutar; sağlayıcı anahtarı hiçbir yere yazılmaz. `019-operator-key-daily-quota.sql`, #265 kapsamında ürün migration'larını uygulayan sürümlü ileri-yönlü runner tarafından otomatik uygulanır; ayrı `psql` adımı gerekmez. Bu kayıt #243 geliştirme sözleşmelerini ve PR #244–#249 dosyalarını değiştirmez.

## Operatör anahtarı ve isteğe bağlı kullanıcı anahtarı

2 Aralık 2026, Çağatay: Barındırılan bir çalıştırma, kullanıcı anahtar girmezse HIC operatör anahtarını kullanır. Operatör anahtarı Worker sürecinin `HIC_PROVIDER_KEY_GROQ`, `HIC_PROVIDER_KEY_GEMINI` ve `HIC_PROVIDER_KEY_OPENROUTER` değişkenlerindedir. Kullanıcı anahtar girerse yalnız o istek bu anahtarı kullanır. Anahtar Redis'e, PostgreSQL'e ve loga yazılmaz ve istek bitince tutulmaz.

2 Aralık 2026, #261: Operatör anahtarıyla kuyruğa gidecek işler için hesap başına günlük 5 iş varsayılan sınır uygulanır; `ProviderQuota:DailyOperatorKeyJobLimit` bu değeri değiştirir. Gün sınırı UTC'dir. Control Plane sayaç artışını PostgreSQL'de atomik olarak ve Redis kuyruğuna eklemeden önce yapar; sınır doluysa `provider-quota-exceeded` döndürür. Kullanıcı anahtarıyla Control Plane'de eşzamanlı tamamlanan işler bu sayaca dahil edilmez. Sayaç anahtarsız kota korumasıdır; credential saklamaz.

2 Aralık 2026, #264: Kota tüketiminden sonra iş kaydı veya Redis enqueue başarısız olursa aynı hesap ve UTC günü için sayaç atomik olarak iade edilir; başarılı enqueue sonrasında Worker'da `Failed` olan işler iade edilmez.
