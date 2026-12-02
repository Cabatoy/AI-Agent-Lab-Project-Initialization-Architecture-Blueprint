# ADR-002 — İlk demoda ücretsiz barındırılan sağlayıcı seçimi

- Tarih: 2 Aralık 2026
- Durum: Onaylandı
- Onay sahibi: Çağatay

## Bağlam

Kişisel bir iş, kullanıcı bir sağlayıcı seçmeden başlarsa ya `Draft` kalıyor ya da Worker'ın `MODEL_PROVIDER=disabled` varsayılanına düşüyordu. Bu varsayılan bir seçim değildir.

## Karar

İlk demoda seçilebilir sağlayıcılar Groq, Google Gemini API ve OpenRouter `:free` rotasıdır. Üçü de seçilebilir. Varsayılan sağlayıcı yoktur. Kullanıcı birini açıkça seçmeden iş başlamaz. `disabled` hiçbir seçimin yerine geçmez.

Anahtar depoda, veritabanında, Redis'te ve logda tutulmaz. Ücretli katman varsayılmaz. Operatör anahtarı ve isteğe bağlı kullanıcı anahtarı aşağıdaki bölümdedir.

Çevrimdışı doğrulama sağlayıcısı testler için kalır. Ollama ve kullanıcının kendi barındırdığı uç faz 2'dir (#49): listede görünür, seçilemez.

## Değerlendirilen alternatifler

Tek bir sağlayıcıyı varsayılan yapmak, kullanıcının seçimini gizler. Yerel modeli ilk demoya almak, 2 Aralık 2026 kararının tersidir.

## Sonuçlar

Kişisel çalıştırma seçilen allowlist profilini kullanır. Anahtarsız çalıştırma Worker kuyruğuna yalnız sağlayıcı kimliğiyle gider. Kullanıcının girdiği anahtar kuyruğa yazılmaz; o istek Control Plane içinde biter. Bu kayıt #243 geliştirme sözleşmelerini ve PR #244–#249 dosyalarını değiştirmez.

## Operatör anahtarı ve isteğe bağlı kullanıcı anahtarı

2 Aralık 2026, Çağatay: Barındırılan bir çalıştırma, kullanıcı anahtar girmezse HIC operatör anahtarını kullanır. Operatör anahtarı Worker sürecinin `HIC_PROVIDER_KEY_GROQ`, `HIC_PROVIDER_KEY_GEMINI` ve `HIC_PROVIDER_KEY_OPENROUTER` değişkenlerindedir. Kullanıcı anahtar girerse yalnız o istek bu anahtarı kullanır. Anahtar Redis'e, PostgreSQL'e ve loga yazılmaz ve istek bitince tutulmaz. Kullanıcı başına limit ayrı bir izlemedir.
