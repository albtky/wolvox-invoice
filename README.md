# WOLVOX Fatura Entegrasyonu

Kaynak sistemlerden (web sitesi, sipariş sistemi vb.) gelen faturaları doğrulayıp **AKINSOFT WOLVOX 9**'a yazan ve e-Arşiv/e-Fatura olarak **EDM**'ye ileten .NET 8 servisi.

- Cari (VKN → TCKN → cari kodu) ve stok (stok kodu) eşleştirmesi WOLVOX üzerinden, **salt okunur**.
- Tutarlar WOLVOX'un hesapladığı şekilde, yalnızca `decimal` ile yeniden hesaplanır; kaynak toplamıyla kuruş düzeyinde karşılaştırılır.
- Aynı `external_id` hiçbir koşulda ikinci faturayı oluşturmaz.
- Fatura WOLVOX'a ancak **onaydan sonra** yazılır; tek transaction, ardından geri okuma doğrulaması.
- e-belge modunda fatura WOLVOX'a e-Arşiv/e-Fatura olarak yazılır, e-belge XML'i (UBL-TR) üretilir, **EDM web servisine** yüklenir ve EDM'nin verdiği numara WOLVOX'a geri yazılır.
- **Kolay Fatura web arayüzü:** faturayı tarayıcıdan 4 adımda ya da serbest bir mesajdan (yapay zekâ doldurur, kullanıcı onaylar) keser; WOLVOX'a yeni **cari ve stok kartı** açar; kesilen, WOLVOX'tan gönderilen ve **EDM'ye gelen** faturaları listeler.
- **Çok şirketli:** aynı site ve aynı kullanıcılarla birden fazla WOLVOX şirketi (şu an **001 Prodos Bilişim** ve **007 Yz Robotik**); sağ üstte şirket seçici. Her şirketin kendi veritabanı, EDM hesabı, sayaçları ve işlem kaydı vardır; ikinci şirket ayarları 001'den miras almaz ve yazma bayrağı verilmedikçe salt okunur çalışır ([docs/multi-company.md](docs/multi-company.md)).
- **WOLVOX'ta elle kesilen faturayı EDM'ye gönderme:** Faturalar sayfasında WOLVOX'ta kesilip gönderilmemiş faturalar listelenir; **"EDM'ye taslak gönder"** UBL'i üretip şirketin EDM'sine taslak yükler ve numarayı WOLVOX'a yazar (çift belge korumalı). WOLVOX'un kendi gönderimi çalışmadığı şirketler (007: lisans VKN'si farklı) için.

> **Durum (2026-10-12): canlıda.** Kolay Fatura (PHP sürümü) `https://fatura.prodos.com.tr` adresinde; faturalar Cloudflare Tunnel üzerinden WOLVOX sunucusundaki servise gider ve **production WOLVOX'a (şirket 001, ve 007 yazma açıldıktan sonra)** yazılır. EDM'ye **numaralı taslak** yüklenir; GİB'e gönderim EDM portalından yapılır. Kalan production işleri (kısıtlı Firebird kullanıcısı, yedek provası, Firebird portunun kapatılması): [docs/production-readiness.md](docs/production-readiness.md). EDM ayrıntıları: [docs/edm-integration.md](docs/edm-integration.md).

## Nasıl çalışır?

```
[Kaynak sistem] ── HTTP/JSON, X-Api-Key (localhost) ──────────────────────────┐
[Tarayıcı] ─ HTTPS ─▶ [Kolay Fatura PHP, hosting] ─ HTTPS + geçit anahtarı ─┐  │
                        (giriş + 2FA)               ─▶ Cloudflare Tunnel ───┴──┴─▶ [WolvoxInvoiceApi servisi]
                                                                                 ├── Firebird ─────▶ [WOLVOX DB]
                                                                                 ├── HTTPS/SOAP ───▶ [EDM e-belge]
                                                                                 └── HTTPS ────────▶ [Yapay zekâ, OpenAI uyumlu]
```

Aynı ekranın .NET sürümü servisin içinde ayrı portta da çalışabilir (`WEB_ENABLED`); canlıda kullanılan PHP sürümü.

1. Kaynak sistem faturayı `POST /api/v1/invoices` ile gönderir → doğrulanır, eşleştirilir, hesaplanır → **onay bekler**.
2. Gerekirse `PUT` ile revize edilir veya `cancel` ile iptal edilir (WOLVOX'a yazılmadıysa).
3. `approve` → WOLVOX'a yazılır → (e-belge modunda) UBL üretilir → EDM'ye yüklenir → numara WOLVOX'a geri yazılır.
4. EDM adımı başarısız olursa fatura WOLVOX'ta kalır, kayıt `E_INVOICE_PENDING` olur; `POST /api/v1/invoices/{id}/e-invoice/retry` aynı UUID ile yeniden dener (çift belge oluşmaz).

Ayrıntı: [docs/api.md](docs/api.md) (uç noktalar, hata kodları, internet satışı alanları, PHP örneği).

## Web arayüzü (4 adımda kolay fatura)

- **Adımlar:** cari → ürünler → fatura bilgileri → kontrol ve kes. Fatura, API'yle aynı onay akışından geçer (aynı doğrulama, idempotency, yazma kilidi).
- **Mesajdan doldurma:** "ABC Ltd'ye 3 adet X, KDV dahil 1.200 TL, dünkü tarihle" gibi bir mesajdan cari, ürün, adet, fiyat (KDV hariç/dahil, TL/$) ve tarih çıkarılır. KDV dahil fiyat KDV hariçe çevrilir. Yapay zekâ yalnızca formu doldurur; faturayı kullanıcı kontrol edip keser.
- **Cari/stok arama:** Türkçe harf duyarsız; cari adı, kodu, VKN/TCKN; stok adı ve kodu. Bulunamazsa **"Bunu mu demek istediniz?"** önerileri çıkar (yazım hatası, fazladan kelime, şirket eki). Öneriler hiçbir zaman otomatik seçilmez.
- **Dolar:** dolar fiyatla TL fatura ya da USD belge (yalnızca $ takipli caride). **Kur:** önerilen kur **TCMB döviz satış** (günlük bülten, tarihiyle); altında bilgi olarak **İş Bankası satış** kuru, ikisi de tek tıkla seçilir, kur elle de düzeltilebilir. WOLVOX'un kendi kuru (döviz kartındaki eski değeri yeniden yazdığı için) arayüzde kullanılmaz; dolar takipli caride kur girilmeden fatura kesilmez.
- **Seçenek çubuğu:** "EDM'ye taslak" anahtarı (kapalıyken fatura yalnızca WOLVOX'a yazılır, WOLVOX'tan gönderilir), tek tıkla `Fatura ₺ TL / $ USD`, kesilen faturanın EDM'deki **PDF**'ini önizleme ve indirme.
- **Faturalar sayfası:** Kolay Fatura'dan kesilen faturalar, tarih aralığıyla (Bugün / Bu hafta / Bu ay / Geçen ay / Son 30 gün); WOLVOX'taki güncel durumla (silinmiş, WOLVOX'tan gönderilmiş) ve PDF'iyle. **"WOLVOX'taki faturalar"** düğmesi WOLVOX'ta kesilen faturaları da listeye ekler: EDM'ye gönderilenler ve henüz **gönderilmemişler** (gönderilmemiş satırda "EDM'ye taslak gönder"; EDM'de elle kesilmiş olabilir, göndermeden kontrol edin). Yan panelde son 5 fatura.
- **Şirket seçici ve satır adı:** çok şirketli kurulumda sağ üstte şirket seçici (varsayılan dışı şirkette turuncu bant); ürün satırında isteğe bağlı **"Faturada görünecek ad"** (stok kartı adı yer tutucu olan şirketler için; boşsa stok kartı adı).
- **Periyodik faturalar:** aylık bakım anlaşması, yıllık hosting, aylık VDS kirası gibi tekrarlayan faturalar için plan (cari, kalemler, periyot, dönem tarihi) ve hatırlatma; dönemi gelen plan üst çubukta ve ana sayfada görünür, "Fatura hazırla" sihirbazı doldurur, faturayı siz onaylarsınız; kesilince plan sıradaki döneme ilerler, aynı dönem iki kez faturalanamaz (`docs/web-ui.md`).
- **Gelen Faturalar:** EDM'ye gelen e-faturalar (gönderen, tutar, profil/tip, kabul/red durumu, PDF); yalnızca görüntüleme, EDM'deki okundu bilgisi değişmez. **"Alışa işle":** gelen e-faturayı WOLVOX'ta tedarikçi carisine alış faturası olarak yazar (tedarikçi VKN'den, satırlar stok kartlarına eşlenir ve seçim hatırlanır, mükerrer kontrolü, e-faturayla toplam karşılaştırması, sayfa içi onay). Ayrı yazma izniyle (`WOLVOX_ALLOW_PURCHASE_WRITE`) açılır; kapalıyken yalnızca önizleme. Tedarikçinin WOLVOX'ta carisi yoksa **"Cari ekle ile aç"** formu e-faturadan doldurur (ünvan, vergi no, vergi dairesi, adres, il, ilçe; varsa telefon ve e-posta; UBL'de eksikse EDM'nin HTML/PDF görünümünden). Satır adı yalnızca satıcı koduysa ürün adı açıklamadan alınır ve stok önerileri buna göre aranır; ürün adındaki/seri alanındaki **seri numaraları (`SN: …`) alış faturasının notuna** yazılır.
- **Cari ekle / Stok ekle:** WOLVOX'a yeni cari (ünvan, VKN/TCKN, vergi dairesi, adres, il/ilçe, telefon, e-posta; e-Fatura/e-Arşiv GİB listesinden) ve stok (ad, barkod, KDV, $/TL satış fiyatı, KDV dahil/hariç; TL fiyat TCMB kuruyla dolara çevrilebilir) kartı. Kodu WOLVOX'un sayacı verir; önce "Kontrol et" (mükerrer VKN/barkod/ad, sıradaki kod), sonra sayfa içi onayla "Kaydet". Ayrı yazma izniyle (`WOLVOX_ALLOW_CARD_WRITE`) açılır.
- **Ekran düzeni:** masaüstü, dar pencere ve telefonda çalışır; ürün kalemleri alan genişliğine göre düzen değiştirir.
- **Güvenlik:** HTTPS zorunlu (.pfx ya da encryptssl/Let's Encrypt PEM), şifre + TOTP iki adımlı doğrulama, hesap kilidi, deneme sınırı, CSRF/CSP. Çok kullanıcı; kullanıcılar `web-user` komutuyla yönetilir, işlemler denetim kaydına yazılır.

Ayrıntı, kurulum ve SSL: [docs/web-ui.md](docs/web-ui.md).

**PHP sürümü (paylaşımlı hosting, canlıda kullanılan):** aynı ekran, PHP 8.1+ ile cPanel gibi bir hosting'de çalışır.
- PHP yalnızca giriş, 2FA ve oturumu yönetir.
- Arama, mesajdan doldurma, önizleme, kesme, fatura listesi ve PDF WOLVOX sunucusundaki servisin **PHP geçidinden** yapılır (`/gateway/v1`: ayrı port, ayrı anahtar). Canlıda geçide Cloudflare Tunnel ile ulaşılır (sunucuda port açılmaz; Cloudflare Access service token ek kilit).
- PHP WOLVOX'a ve EDM'ye bağlanmaz.

Paket: `scripts\php\package.ps1`. Kurulum (Cloudflare Tunnel dahil): [php/kolay-fatura/README.md](php/kolay-fatura/README.md).

## Desteklenen fatura özellikleri

Satış faturası · çok satır · KDV %0/1/10/20 · kuruşlu tutar ve ondalıklı miktar · satır iskontosu **veya** fatura yüzde iskontosu · dolar takipli ya da dövizsiz · **USD belge** (e-Fatura/e-Arşiv; kur elle verilebilir) · fatura notu · kapalı fatura (kasa tahsilatı) · geriye tarihli fatura (en fazla 7 gün) · e-Fatura senaryosu (temel/ticari) · **e-Arşiv / e-Fatura** (sayaç cariye göre, WOLVOX e-belge yuvarlaması) · **internet satışı** (web adresi, ödeme, kargo) · **alıştan iade** · **KAMU faturası** (harcama birimi = carinin VKN'si) · barkodlu stok (satır barkodu) · cari mükellefiyet kontrolü (GİB listesi).

GİB'e gönderim: entegrasyon numaralı taslağı EDM'ye yükler, gönderim EDM portalından yapılır.

Henüz yok: otomatik GİB gönderimi (`SendInvoice`), satıştan iade, harcama birimi carisinden farklı KAMU faturası, USD dışı döviz belge, USD faturada iskonto/KAMU/internet satışı/iade, tutar bazlı fatura iskontosu (e-belgede), banka/POS tahsilatı, EDM tarafında e-belge durum takibi (taslak / gönderildi / silindi; WOLVOX tarafındaki durum Faturalar sayfasında), gelen faturayı alış faturası olarak işleme (yazma modeli hazır, ekran ve yazım yok), gelen ticari faturaya kabul/red yanıtı.

## Geliştirici için hızlı başlangıç

Gereksinimler: Windows, .NET 8 SDK, WOLVOX Firebird sunucusuna ağ erişimi. `.env.example` dosyasını `.env` olarak kopyalayıp doldurun. `.env` **Git'e girmez**; gerçek şifre/anahtar hiçbir dosyaya yazılmaz (`.env.example` dahil — o dosya Git'e girer).

```bash
dotnet build WolvoxInvoice.sln
```

```bash
dotnet test WolvoxInvoice.sln
```

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- check-connection --target test
```

```bash
dotnet run --project src/Wolvox.Invoice.Api
```

e-belge için ayrıca: `.env`'de `EDM_API_URL`, `EDM_API_USER`, `EDM_API_PASSWORD`; firma bilgisi, görsel şablon ve KAMU faturasındaki firma IBAN'ı bir kez EDM'den okunan referans faturadan çıkarılır (`edm-get`, `edm-extract-config [--supplier] [--kamu]`; dosyalar git dışı `config/` altında, sunucuya ayrıca kopyalanır).

Web arayüzü için ayrıca: `.env`'de `WEB_ENABLED=true`, `WEB_URLS` (yerelde `http://localhost:8090`; dışarıya açıkken HTTPS ve `WEB_CERT_*`), mesajdan doldurma için `AI_API_KEY`, `AI_BASE_URL`, `AI_MODEL`. İlk kullanıcı (şifre ekranda gizli sorulur; 2FA anahtarı yalnızca bir kez gösterilir):

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- web-user add muhasebe --name "Muhasebe"
```

Tüm CLI komutları (`plan`, `compare-golden`, `golden-request`, `write-test`, `ubl-build`, `edm-get`, `edm-list`, `edm-incoming`, `edm-incoming-get`, `edm-load-draft`, `show-card`, `card-plan`, `card-golden-request`, `capture-card-defaults`, `card-write-test`, `web-user`, `search-eval` …), referans fatura ile doğrulama yöntemi, test yazımı prosedürü ve bilinen tuzaklar: [docs/development.md](docs/development.md), [docs/edm-integration.md](docs/edm-integration.md).

## Sunucuya kurulum

Paket (runtime gömülü, sunucuya .NET kurmak gerekmez):

```bash
powershell -ExecutionPolicy Bypass -File scripts\deploy\publish.ps1
```

Sunucuda Windows servisi olarak kurulum, güncelleme ve kaldırma: [docs/deployment-windows-service.md](docs/deployment-windows-service.md). Güncelleme özetle: paketi sunucuda açıp yönetici PowerShell'de `scripts\update-service.ps1` (yedek alır; `.env`, `data`, `logs` korunur; servis yanıt vermezse eski sürüme döner). Hosting'deki PHP dosyaları servisten **sonra** güncellenir.

İkinci şirket (007) için sunucu `.env`'ine blok: `scripts\add-company-007.ps1 -EnvPath C:\WolvoxInvoiceApi\.env [-EnableWrite]` (yedek alır; yalnızca anahtar adlarını yazar). Şirkete özel gerçek firma verisi (`companies/<kod>/config/`: satıcı bilgisi, XSLT) git dışıdır; ayrı zip ile sunucuya taşınır.

**Geliştirme bilgisayarı (2026-10-12):** .NET 8 SDK, PHP 8.1+ (tek bağımlılıksız test: `php php/kolay-fatura/tests/run.php`) ve git gerekir. Paket üretimi: `scripts\deploy\publish.ps1` (testlerle birlikte) ve `scripts\php\package.ps1`; hosting zip'inde yollar ileri bölü (`/`) olmalıdır (cPanel).

## Proje yapısı

```text
src/Wolvox.Invoice.Core/              WOLVOX'tan bağımsız çekirdek: model, doğrulama, eşleştirme, hesap, depo,
                                      web kullanıcıları (şifre, TOTP), Türkçe arama
src/Wolvox.Invoice.Adapters.Wolvox/   Firebird: salt okunur aramalar, yazma planı, yazıcı, e-belge durum yazıcı,
                                      karşılaştırma; EInvoice/: WOLVOX kaydı → UBL, EDM taslak + geri yazım
src/Wolvox.Invoice.Edm/               EDM web servisi istemcisi (WSDL'den üretildi; giden + gelen fatura okuma, taslak yükleme),
                                      UBL-TR üretici/karşılaştırıcı, gelen e-fatura okuyucu (IncomingInvoiceParser)
src/Wolvox.Invoice.Api/               HTTP API v1 + Windows servisi; Web/: Kolay Fatura arayüzü (giriş, yapay zekâ,
                                      sertifika, kart servisi, TCMB/İş Bankası kurları) ve PHP geçidi,
                                      wwwroot/: sayfalar (.NET ve PHP ortak)
                                      Api/CompanyRuntime.cs + Core/Config/CompanyCatalog.cs: çok şirketli çalışma
php/kolay-fatura/                     Kolay Fatura PHP sürümü (paylaşımlı hosting ön yüzü)
companies/<kod>/                      şirkete özel yerel yapılandırma (git dışı: satıcı bilgisi, XSLT, docs/diff)
src/Wolvox.Invoice.Cli/               geliştirme ve doğrulama araçları
tests/Wolvox.Invoice.Tests/           birim testleri
scripts/                              keşif (salt okunur SQL), DB diff, API testleri, dağıtım betikleri
config/                               WOLVOX varsayılan değer profili (+ git dışı firma bilgisi ve e-belge şablonları)
docs/                                 mimari, API, kurulum, production hazırlığı, WOLVOX yazma modeli, EDM entegrasyonu
```

Mimari: [docs/architecture.md](docs/architecture.md) · Web arayüzü: [docs/web-ui.md](docs/web-ui.md) · WOLVOX veri modeli ve kanıtlar: [docs/wolvox-invoice-write-model.md](docs/wolvox-invoice-write-model.md) · EDM ve e-belge: [docs/edm-integration.md](docs/edm-integration.md) · Şema: [docs/wolvox-schema.md](docs/wolvox-schema.md)
