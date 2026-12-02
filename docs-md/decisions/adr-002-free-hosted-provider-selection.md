# ADR-002 — İlk demoda ücretsiz barındırılan sağlayıcı seçimi

- Tarih: 2 Aralık 2026
- Durum: Onaylandı
- Onay sahibi: Çağatay

## Bağlam

Kişisel bir iş, kullanıcı bir sağlayıcı seçmeden başlarsa ya `Draft` kalıyor ya da Worker'ın `MODEL_PROVIDER=disabled` varsayılanına düşüyordu. Bu varsayılan bir seçim değildir.

## Karar

İlk demoda seçilebilir sağlayıcılar Groq, Google Gemini API ve OpenRouter `:free` rotasıdır. Üçü de seçilebilir. Varsayılan sağlayıcı yoktur. Kullanıcı birini açıkça seçmeden iş başlamaz. `disabled` hiçbir seçimin yerine geçmez.

Anahtar kullanıcının kendi anahtarıdır. Depoda, veritabanında, Redis'te ve logda tutulmaz. Ücretli katman varsayılmaz.

Çevrimdışı doğrulama sağlayıcısı testler için kalır. Ollama ve kullanıcının kendi barındırdığı uç faz 2'dir (#49): listede görünür, seçilemez.

## Değerlendirilen alternatifler

Tek bir sağlayıcıyı varsayılan yapmak, kullanıcının seçimini gizler. Yerel modeli ilk demoya almak, 2 Aralık 2026 kararının tersidir.

## Sonuçlar

Kişisel çalıştırma seçilen allowlist profilini kullanır. Worker'ın seçilen profili anahtarı kuyruğa yazmadan yürütmesi #252'de kalır. Bu kayıt #243 geliştirme sözleşmelerini ve PR #244–#249 dosyalarını değiştirmez.
