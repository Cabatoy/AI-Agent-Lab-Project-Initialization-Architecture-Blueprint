# HIC AWS sandbox devir rehberi

**2 Aralık 2026 · Kişisel HIC geliştirme ortamı**

Bu dosya, Windows’tan kişisel AWS sandbox’a nasıl bağlandığımızı, VS Code ile HIC’i nerede çalıştırdığımızı ve son testte neyi doğruladığımızı kaydeder. Son canlı test kaydı 1–2 Aralık 2026 gecesine ait. Yeni oturumda EC2, Git ve servis durumunu yeniden kontrol et.

## Kurulumun amacı ve bileşenleri

Windows 11/WSL2 üzerindeki rootless Podman ve cgroup delegasyonu kısıtları nedeniyle çalışma zamanı doğrulamalarını mevcut kişisel EC2’ye taşıdık. Windows’ta PowerShell, VS Code ve tarayıcı açık. VS Code Remote‑SSH penceresindeki terminal Ubuntu’da çalışıyor. Tarayıcı Windows’ta `localhost` adresini açsa da son sandbox testinde UI ve arka uç EC2’de çalışıyordu.

| Bileşen | Bilinen kurulum |
| --- | --- |
| Kişisel AWS CLI profili | `hic-personal`, bölge `eu-north-1` (Stockholm) |
| EC2 | Ubuntu 24.04, kayıtlı instance `<HIC_EC2_INSTANCE_ID>`. Hesap ve hedefi AWS Console ile doğrula. |
| EC2 üzerindeki araçlar | Rootless Podman, Compose sağlayıcısı, Git. SSM Agent bağlantıyı sağlar. |
| Tarihsel VS Code çalışma dizini | `/home/ubuntu/hic-sandbox-144`, SSH alias `hic-aws`. Son izole testin checkout dizini kayıtlı çıktıdan kesinleşmedi. |
| SSH tüneli | Windows `127.0.0.1:10022` → EC2 `22`. Remote‑SSH bu tüneli kullanır. |
| Web UI tüneli | Windows `http://127.0.0.1:19482/` → EC2 `19482`. Windows tarayıcısında açılır. |
| Control Plane | EC2 `127.0.0.1:19480`. UI vekili bu API’ye bağlanabilir. Eski yerel Vite akışında Windows’a ayrı API tüneli açılmıştı. |
| Staging Probe | Tarihsel EC2 portu `18765`. Önceki gözlemde `executionAllowed=false`. |
| PostgreSQL ve Redis | Sandbox’ta ayrılmış ağ/veri kaynaklarında. Managed Compose PostgreSQL `5432` ve Redis `6379` için host portu yayımlamaz. |
| Worker | Son sandbox oturumunda kapalıydı, Redis kuyruğu 0’dı. |
| Windows Native Host | `19481` yerel önizleme varsayılanıdır. İki SSM tünelinin kurulumu bu porta bağlı değildir. |

Ürün reposu `Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint`. İlk olarak `main` dalındaki `AGENTS.md` ve geliştirme sürekliliği belgesini oku. Bu EC2 ürün sandbox’ı. `runwithhic.com` tanıtım sitesinin S3/CloudFront kurulumu ayrı. VS Code Remote‑SSH akışı, emekliye ayrılan Developer Relay’den bağımsız.

## 1. Windows PowerShell · kimliği ve EC2 durumunu kontrol et

Önkoşullar Windows’ta AWS CLI v2, AWS Session Manager eklentisi, OpenSSH istemcisi, `code` komutu ve VS Code Remote‑SSH eklentisi. Daha önce `default` ve `saml` profilleri de görünüyordu. Her AWS komutunda kişisel profili açıkça ver. Komutlardaki `<HIC_EC2_INSTANCE_ID>` yerine kişisel AWS Console’da doğruladığın instance kimliğini yaz.

```powershell
Get-Command aws, session-manager-plugin, ssh, code -ErrorAction Stop
aws configure list-profiles
aws sts get-caller-identity --profile hic-personal --query Account --output text
```

Oturum süresi dolduysa `aws login --profile hic-personal` çalıştır. Tarayıcıda kişisel hesabı kullan, sonra STS komutunu tekrarla. Çıkan hesap numarasını kişisel AWS Console ile yerel olarak karşılaştır. Eski launcher bunu beklenen hesap numarasıyla otomatik karşılaştırıyordu. Tarayıcı kurumsal hesabı gösterirse kişisel oturumu düzeltmeden ilerleme. AWS kimlik çıktısını, özel anahtarı, parolayı, token’ı ve `.env` içeriğini Grok’a veya GitHub’a aktarma.

```powershell
$instanceId = '<HIC_EC2_INSTANCE_ID>'

aws ec2 describe-instances --profile hic-personal --region eu-north-1 --instance-ids $instanceId --query 'Reservations[0].Instances[0].{State:State.Name,Type:InstanceType}' --output table
aws ssm describe-instance-information --profile hic-personal --region eu-north-1 --filters "Key=InstanceIds,Values=$instanceId" --query 'InstanceInformationList[0].PingStatus' --output text
```

EC2 duruyorsa Operatör kişisel AWS Console’dan mevcut instance’ı başlatır. EC2 `running` olduktan sonra SSM `Online` yanıtını bekle. SSM envanter komutu yetki nedeniyle erişilemiyorsa kişisel Console’dan managed node durumunu kontrol et. Yalnız durum ve bağlantı için yeni EC2, IAM veya güvenlik grubu oluşturma. Test sonunda tünelleri kapat. Operatör, devam eden işi ve durdurmanın etkisini kontrol ederek EC2’yi kişisel Console’dan durdurabilir.

## 2. Windows PowerShell · SSH tüneli ve VS Code

Windows’taki mevcut `%USERPROFILE%\.ssh\config` dosyasında beklenen kayıt. Kendi mevcut bağlamını koru ve bu bloğu aynı adla ikinci kez ekleme. Özel anahtarın değeri bu dosyada yer almıyor.

```sshconfig
Host hic-aws
    HostName 127.0.0.1
    Port 10022
    User ubuntu
    IdentityFile ~/.ssh/hic-aws-ec2
    IdentitiesOnly yes
```

**Mevcut launcher yolu.** `hic-connect.ps1` bilinen kişisel profili, hesap numarasını, EC2 ve SSH durumunu denetler. SSM tünelini ayrı PowerShell penceresinde tutar ve VS Code’u açar. Script’in mevcut yerel kopyasının bulunduğu dizinde çalıştır.

```powershell
.\hic-connect.ps1 -Workspace sandbox-144 -LocalPort 10022
```

**Manuel yol.** İlk PowerShell penceresini tünel boyunca açık bırak.

```powershell
$instanceId = '<HIC_EC2_INSTANCE_ID>'
aws ssm start-session --profile hic-personal --region eu-north-1 --target $instanceId --document-name AWS-StartPortForwardingSession --parameters 'portNumber=22,localPortNumber=10022'
```

İkinci Windows PowerShell penceresinde bağlantıyı doğrula ve bilinen çalışma alanını aç.

```powershell
ssh -o BatchMode=no -o StrictHostKeyChecking=yes hic-aws 'hostname; whoami'
code --folder-uri 'vscode-remote://ssh-remote+hic-aws/home/ubuntu/hic-sandbox-144'
```

SSH özel anahtarı parola sorabilir. İlk kullanımda veya host fingerprint değişiminde güvenilir AWS/EC2 kaynağından fingerprint’i doğrula, sonra bilinen host kaydını güncelle. `10022` boş görünmüyorsa önce mevcut dinleyiciyi ve SSH hedefini tanı. VS Code’un sol alt köşesinde `SSH: hic-aws` görünür. Yeni terminaldeki Linux komutları EC2’de çalışır. `hic-up.ps1` ve `hic-remote-startup.sh` da geçmişte kullanıldı. `hic-up.ps1` varsayılan `check` modunda mevcut isimleri inceler. `-StartServices` eski `agentlab-*` container’larına yönelik ayrı bir davranıştır. İzole son test stack’ini bununla açtığımız doğrulanmadı.

## 3. VS Code Remote‑SSH terminali · EC2’de mevcut durumu tanı

İlk komutlar salt okunur. `git status` ve commit’i gördükten sonra hangi checkout’un çalıştırılacağını seç. Tarihsel dizinin adı tek başına doğru branch olduğunu göstermez.

```bash
hostname
whoami
pwd
git status --short --branch
git rev-parse --short HEAD
podman --version
podman compose version
podman ps -a --format '{{.Names}} {{.Status}} {{.Ports}}'
podman volume ls
ss -lnt
curl -fsS --max-time 5 http://127.0.0.1:19480/health
curl -fsS --max-time 5 http://127.0.0.1:18765/health
```

Portta yanıt yoksa hangi servis ve checkout’un o porta ait olduğunu belirle. Tarihsel container isimleri `agentlab-postgres`, `agentlab-redis`, `agentlab-control-plane` ve `hic-staging-probe`. Son testin container/network/volume adları kayıttan doğrulanmadı. Env değerlerini döken `podman inspect` çıktısı yerine yalnız isim, durum, port ve gerekiyorsa mount adlarını incele.

### Stack’i yeniden ayağa kaldırırken

- Son test kaydı ayrılmış PostgreSQL ve Redis kaynaklarında `hic_main_e842ff_test` adlı test veritabanını, `main` üzerindeki `e842ff7` commit’ini ve Worker kapalı durumunu gösteriyor. Komutların tamamı, özel Compose override dosyası ve son checkout dizini kayıtta yok. Eski testin birebir yeniden üretildiğini söylemeden bunları EC2’de doğrula.
- Repository’deki referans manifest `deploy/hic-managed/compose.yaml`. İçindeki sıra `postgres` ve `redis` → yalnız yeni ve boş DB için tek seferlik `schema-init` → tek seferlik `migrate` → `control-plane` şeklindedir. `schema-init` yalnız yeni volume dalında çalışır ve mevcut şemayı reddeder; `migrate` hem yeni kurulumda hem resume'da çalışır ve ikinci çalıştırmada no-op olur. Control Plane başlangıcında da varsayılan açık olan aynı runner kullanılır; böylece kök Compose ve `dotnet run` için ayrıca `psql` adımı gerekmez. Otomatik ürün kümesi `010`–`015`, `017`–`019`'dur; `003`/`004` bu kapsama girmez. Manifest varsayılan `hic` veritabanını ve sabit container/volume isimlerini kullanıyor. Yalnız `--project-name` değiştirmek bu isimleri izole etmez. Ayrıca Control Plane build’i seçilen checkout’taki Dockerfile’dan gelir.
- Ayrılmış test stack’i zaten varsa önce Git SHA, container, ağ, volume, DB ve port eşleşmesini denetle. Yeniden oluşturma gerekiyorsa önce izole checkout, benzersiz container/ağ/volume adları, boş sentetik DB ve çakışmayan loopback portları belirlenmeli. Mevcut DB veya volume’lere şema, reset veya silme işlemi uygulama. `podman compose down -v`, `prune` ve geniş kapsamlı `up` bu akışta kullanılmaz.
- Control Plane doğrulandıktan sonra, ilgili checkout ve ortam hazırsa EC2’de UI çalıştırmanın repo temelli örneği aşağıda. Bu, önceki oturumun birebir terminal kaydı değil. API veya UI farklı porttaysa önce doğrulanmış değerleri kullan. UI zaten açıksa ikinci Vite süreci başlatma.

```bash
cd src/WebUI
npm ci
HIC_API_URL=http://127.0.0.1:19480 HIC_WEB_PORT=19482 npm run dev -- --host 127.0.0.1 --strictPort
```

Worker, ajan yürütmesi ve canlı sağlayıcı çağrıları bu UI smoke akışında kapalı kalır. Kapsam bunları gerektiriyorsa ilgili issue ve yetkiyle ayrı test planı kullan.

## 4. Windows tarayıcısı · UI’ı aç ve doğrula

Ayrı Windows PowerShell penceresiyle Web UI’a doğrudan SSM tüneli açabilirsin. Bu, kayıtlı SSH tünelinden ayrı bir bağlantı. Alternatif olarak Remote‑SSH penceresindeki **Ports → Forward a Port** üzerinden EC2 `19482` portunu ilet ve VS Code’un gösterdiği yerel adresi kullan. Aynı yerel port için tek yöntem seç. Aşağıdaki doğrudan SSM komutu AWS’nin port forwarding mekanizmasını kullanır. Son test kaydı SSM ile erişimi doğruluyor, kullanılan komutun tam metnini vermiyor.

```powershell
$instanceId = '<HIC_EC2_INSTANCE_ID>'
aws ssm start-session --profile hic-personal --region eu-north-1 --target $instanceId --document-name AWS-StartPortForwardingSession --parameters 'portNumber=19482,localPortNumber=19482'
```

Başka bir Windows PowerShell penceresinde:

```powershell
Test-NetConnection 127.0.0.1 -Port 19482
(Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:19482/' -TimeoutSec 10).StatusCode
Start-Process 'http://127.0.0.1:19482/'
```

Sentetik hesapla tarayıcıda giriş yap. Önceki testte VS Code’un iç tarayıcısında oturum açıkken Windows tarayıcısı ayrı oturum kullanabiliyordu. Hesap verileri ve test parolaları yalnız operatörün cihazında kalır. UI açılıp API hatası veriyorsa tünel, EC2’deki API health ve Vite vekil hedefini ayrı ayrı kontrol et.

**Tarihsel alternatif · Windows’ta Vite, EC2’de API.** Kasım’daki PR #138 denemesinde API için `19480 → 19480` ayrı SSM tüneli, Windows worktree’sinde ise `$env:HIC_API_URL = 'http://127.0.0.1:19480'` ve `npm run dev` kullanıldı. Bu akışta `19482` yerel Vite’a aittir. Son izole main testinde Web UI EC2’den erişildi.

## Son testte hangi sonuçlar görüldü?

| Kontrol | Tarihsel kayıt |
| --- | --- |
| Ortam | `e842ff7`, izole `hic_main_e842ff_test`, ayrılmış PostgreSQL/Redis, SSM üzerinden Windows `127.0.0.1:19482`. Eski DB/volume’lere migration uygulanmadığı raporlandı; bu kayıt #265 öncesidir ve güncel otomatik migration davranışının doğrulaması değildir. |
| Testler | 479 .NET ve 172 UI testi geçtiği raporlandı. Bu dosya hazırlanırken yeniden çalıştırılmadı. |
| Tarayıcı | Giriş/çıkış, davetle kayıt ve davetin yeniden kullanımının reddi, hesap izolasyonu, kişisel görev ve konuşmalar, dashboard. |
| Açık kalanlar | Parola sıfırlama kısmen doğrulandı. Onay kontrolü salt okunur kaldı. Mesaj geçmişi, model seçimi, ajan yönetimi ve hafıza bu testte tamamlanmış sayılmadı. |
| Yürütme | Worker kapalı, kuyruk 0. Bu sonuçlar Draft’tan gerçek çıktı üretildiğini doğrulamıyor. |

Daha eski AWS PoC’sinde geçici Worker ve Ollama ile terminalden onaylanan tek kısa görev `Completed` oldu ve `42` sonucu raporlandı. Bu, tarayıcıdan uçtan uca onay veya güncel ücretsiz barındırılan sağlayıcı demosu için kabul kanıtı olarak kullanılmaz. Yeni ürün hedefi #251/#254, seçilen sağlayıcının Worker üzerinden çalıştırılması #252. Geliştirme ajanının platformdan bağımsız devralması #243.

## Grok’a dosyayla birlikte gönderilecek mesaj

> Bu dosyayı HIC’in kişisel AWS sandbox çalışma rehberi olarak kullan. Bana Windows PowerShell, EC2 üzerindeki VS Code Remote‑SSH terminali ve Windows tarayıcısında yapılacakları ayrı ayrı söyle. Önce `hic-personal` hesabı, EC2/SSM durumu, checkout SHA’sı ve portları doğrula. EC2 kapalıysa ben kişisel Console’dan açarım. Erişimim sağlanınca önce mevcut izole stack’i bul. Tarihsel kayıtla canlı durumu birbirine karıştırma. Eksik olan izole Compose komutlarını tahminle çalıştırma, çalışan servislerin ve checkout’un ne olduğunu belirle. Bir ürün testi seçerken #243 geliştirme devrini ve #251/#254/#252 ürün yürütmesini ayrı değerlendir. Sonuçta hangi URL’yi açacağımı, sentetik hesapla hangi adımları deneyeceğimi ve neyin canlı doğrulandığını yaz. Gerekirse VS Code Agent’a uygulanabilir tek bir test görevi hazırla. Hesap bilgisi, anahtar, parola veya token paylaşmamı isteme.

## Kaynaklar

- [HIC geliştirme giriş noktası](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/blob/main/AGENTS.md) ve [geliştirme sürekliliği](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/blob/main/docs-md/development-continuity.md).
- [Test commit’indeki Managed Stack rehberi](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/blob/e842ff7/docs/human-in-control/MANAGED_STACK.md), [Compose manifesti](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/blob/e842ff7/deploy/hic-managed/compose.yaml) ve [managed runtime smoke workflow](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/blob/e842ff7/.github/workflows/hic-managed-runtime-smoke.yml).
- [#243 geliştirme sürekliliği](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/243), [#251 ürün demosu](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/251), [#254 sağlayıcı seçimi PR’ı](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/pull/254), [#252 Worker yürütmesi](https://github.com/Cabatoy/AI-Agent-Lab-Project-Initialization-Architecture-Blueprint/issues/252).
- [AWS CLI kişisel oturum](https://docs.aws.amazon.com/cli/latest/userguide/cli-configure-sign-in.html), [AWS Session Manager tüneli](https://docs.aws.amazon.com/systems-manager/latest/userguide/session-manager-working-with-sessions-start.html) ve [VS Code Remote‑SSH](https://code.visualstudio.com/docs/remote/ssh).
- Tarihsel kurulum kayıtları: `hic-connect.ps1`, `hic-up.ps1`, `hic-remote-startup.sh`, `HIC_AWS_Uygulama_Plani.md` ve 1–2 Aralık AWS Sandbox Test Plan oturumunun tamamlanma çıktısı.
