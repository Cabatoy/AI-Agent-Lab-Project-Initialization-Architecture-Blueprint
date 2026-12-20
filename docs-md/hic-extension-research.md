# HIC eklenti araştırması ve geliştirme planı

**9 Kasım 2026 · Değerlendirilecek özellikler**

HIC için hedef, modeli değiştirdiğimizde bağlamı korumak, günlük model keşfini kullanıcının ortamına uyarlamak ve harici araçları kullanıcının izinleriyle mevcut görev akışına bağlamak.

| Sıra | Referans ve araştırma çıktısı | Ne zaman tekrar açılacak? | HIC kapsamı ve ilk kabul ölçütü |
| --- | --- | --- | --- |
| 1 | Claude-Mem, araç etkinliğini kısa gözlemlere dönüştürüp yeni oturuma bir indeks veriyor. Ayrıntılar ihtiyaç halinde getiriliyor. | Proje bağlamı, kalıcı hafıza veya model değiştirme iterasyonu başladığında. | Sürümlü HIC mimari/yetenek dokümanlarını, çalışma ortamı bilgisini ve proje kapsamındaki karar/devir kayıtlarını modelden bağımsız sakla. Yerel modelle başlatılan bir görevi başka model sürdürebilmeli. Amaç, karar, son test sonucu ve sıradaki adım kaynaklarıyla bulunabilmeli. İlk özetleme yerelde çalışmalı. |
| 2 | Agent Reach, web ve platform erişimini ortak bir arayüzde topluyor. Kaynak başına durum ve alternatif erişim yolları sağlıyor. Bazı sosyal kaynaklar oturum gerektiriyor. | Açılış ekranındaki günlük LLM önerileri iterasyonu başladığında. | Salt okunur kaynaklarla başla. Resmî doküman, model kartı ve GitHub release verilerini kaynak URL’si ve doğrulama tarihiyle kaydet. Aynı kaynak bağlantılarını ileride diğer araştırma görevlerine aç. |
| 2 | FreeLLMAPI, sağlayıcıları ortak API arkasına alıyor. Model ve anahtar bazında kota takibi, görev profilleri ve sağlayıcı geçişi sunuyor. Bulut istekleri etkin sağlayıcıya gidiyor. | Önce Model Radar kataloğu ve bağlantı testi, ardından model yönlendirme iterasyonu. | Yerel, ücretsiz API ve ücretli API ayrı görünsün. Öneri kartı donanım uyumu, görev türü, gerekli yetenekler, bağlantı ve bilinen kota durumunu göstersin. Bilinmeyen kota açıkça işaretlensin. Otomatik bulut geçişi veri paylaşım iznine, ücretli geçiş bütçe politikasına bağlı olsun. |
| 3 | Strix, kod ve çalışan web/API hedeflerinde aktif güvenlik testi yapıyor. Bulguları kanıt ve yeniden üretim adımlarıyla raporlayabiliyor. | Harici araç görevleri ve izole hedef yürütme hazır olduğunda. | İsteğe bağlı pilot. İzinli bir test uygulaması, tanımlı hedef kapsamı ve model bütçesiyle çalıştır. Bir bulgu yeniden üretilebilmeli. Kullanıcı düzeltme istediğinde mevcut HIC görev ve draft PR akışı kullanılmalı. |

## Günlük Model Radar ilk dilimi

1. Kullanıcının donanımı, görev tercihleri ve bağlı sağlayıcılarına göre yerel, ücretsiz API ve ücretli API adaylarını seç.
2. Kaynak verisini günlük yenile ve kartlarda son doğrulama tarihini göster.
3. Kartta hangi işe uygun olduğunu, kurulum veya bağlantı gereksinimlerini ve bilinen kısıtları açıkla.
4. İlk sürüm öneri ve bağlantı testiyle başlasın. Model yönlendirmesi, kota takibi ve veri paylaşım politikaları daha sonraki iterasyonda devreye girsin.

## Referanslar

- [Claude-Mem](https://github.com/thedotmack/claude-mem)
- [Agent Reach](https://github.com/Panniantong/Agent-Reach/blob/main/docs/README_en.md)
- [FreeLLMAPI](https://github.com/tashfeenahmed/freellmapi)
- [Strix](https://github.com/usestrix/strix)

İsim eşleştirmesinde FreeLLM API için `tashfeenahmed/freellmapi`, Strix için `usestrix/strix` esas alındı. Bulgular proje dokümanlarından geliyor. HIC üzerinde kurulum ve çalıştırma doğrulaması bekliyor.

## External repository research — 2026-12-20 (candidate only)
**Kaynak incelemesi; çalışma zamanı denenmedi, benimsenmedi.** #306. Aşağıdaki kamuya açık referanslar ürün mimarisi için adaydır; mevcut HIC kontrol düzlemi, Worker, AgentBridge ve onay sözleşmeleri değişmez.

| Referans | Potansiyel katkı / sınır |
|---|---|
| [OpenHands Agent Canvas](https://github.com/OpenHands/OpenHands/tree/5bb24e7224c01e45eea0449a5e04b71b2ea3718a) ve [Software Agent SDK](https://github.com/OpenHands/software-agent-sdk/tree/e677905b39d15d3a112caa5f046aa98a39c72a1a) (MIT) | Çeşitli agent backend'leri, oturum/workspace ve durum API'leri için güçlü karşılaştırma. Canvas UI ile Agent Server ve otomasyon servisinin sorumluluğu ayrı; doğrudan host erişimi potansiyel risk. HIC onay/deny, portability ve provider-neutral arayüzlerini koru. Ayrı yetkilendirme sonrası sentetik issue ve izole sahte backend ile sözleşme testi; gerçek agent, token, otomatik dispatch veya legacy Relay yeniden etkinleşmez. |
| [Maxun](https://github.com/getmaxun/maxun/tree/c20573d94c0c2aaca551941d2ade4d9bcd9f8b86) (AGPL v3) | İzinli kamu kaynaklarında model/release radar araştırmasını yapılandırma; kaydedilmiş robot, kaynak/tarih, API/SDK/MCP. OSS/cloud kapsamı farklı. Lisans ve yükseltilmiş tarayıcı yetkileri incelenmeden kurma; veri paylaşımı, source access, rate limit, manuel onay sınırları korunur; fixture dışında veri çekilmez. |
| [Coolify](https://github.com/coollabsio/coolify/tree/19f2c79ef0721d009be0e516eb0140167f6e130c) (Apache-2.0) | Docker tabanlı staging/operasyon referansı; HIC mevcut host veya AWS mimarisi göçü değildir. Yeni altyapı, harcama ve deploy yok. |

Tekrar değerlendirme: sabitlenmiş revizyon, güvenlik/lisans, çalışma ortamı, gerçek provider yetenekleri ve maliyet onayından sonra; önce sentetik veriyle en küçük pilot. Bu araştırma Markdown notudur; yayın dokümanı/ürün veya sözleşme değişikliği değildir.
