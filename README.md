# WOLVOX Fatura Entegrasyonu

Kaynak sistemlerden (web sitesi, sipariş sistemi vb.) gelen faturaları doğrulayıp **AKINSOFT WOLVOX 9**'a yazan ve e-Arşiv/e-Fatura olarak **EDM**'ye ileten .NET 8 servisi.

- Cari (VKN → TCKN → cari kodu) ve stok (stok kodu) eşleştirmesi WOLVOX üzerinden, **salt okunur**.
- Tutarlar WOLVOX'un hesapladığı şekilde, yalnızca `decimal` ile yeniden hesaplanır; kaynak toplamıyla kuruş düzeyinde karşılaştırılır.
- Aynı `external_id` hiçbir koşulda ikinci faturayı oluşturmaz.
- Fatura WOLVOX'a ancak **onaydan sonra** yazılır; tek transaction, ardından geri okuma doğrulaması.
- e-belge modunda fatura WOLVOX'a e-Arşiv/e-Fatura olarak yazılır, e-belge XML'i (UBL-TR) üretilir, **EDM web servisine** yüklenir ve EDM'nin verdiği numara WOLVOX'a geri yazılır.

> **Durum:** WEB test şirketinde uçtan uca doğrulandı. EDM'ye şu an **yalnızca taslak** yüklenir; gerçek (GİB'e) gönderim henüz kodda yok. **Production'a yazma kapalı**; engeller [docs/production-readiness.md](docs/production-readiness.md), EDM ayrıntıları [docs/edm-integration.md](docs/edm-integration.md).

## Nasıl çalışır?

```
[Kaynak sistem] ⇄ HTTP/JSON (X-Api-Key) ⇄ [WolvoxInvoiceApi servisi] ⇄ Firebird ⇄ [WOLVOX DB]
                                                     ⇅ HTTPS/SOAP
                                                   [EDM e-belge]
```

1. Kaynak sistem faturayı `POST /api/v1/invoices` ile gönderir → doğrulanır, eşleştirilir, hesaplanır → **onay bekler**.
2. Gerekirse `PUT` ile revize edilir veya `cancel` ile iptal edilir (WOLVOX'a yazılmadıysa).
3. `approve` → WOLVOX'a yazılır → (e-belge modunda) UBL üretilir → EDM'ye yüklenir → numara WOLVOX'a geri yazılır.
4. EDM adımı başarısız olursa fatura WOLVOX'ta kalır, kayıt `E_INVOICE_PENDING` olur; `POST /api/v1/invoices/{id}/e-invoice/retry` aynı UUID ile yeniden dener (çift belge oluşmaz).

Ayrıntı: [docs/api.md](docs/api.md) (uç noktalar, hata kodları, internet satışı alanları, PHP örneği).

**Web arayüzü (4 adımda kolay fatura):** giriş + iki adımlı doğrulama, cari → ürünler → fatura bilgileri → kontrol ve kes; serbest mesajdan yapay zekâ ile doldurma (kesmeden önce kullanıcı onaylar). Ayrıntı ve kurulum: [docs/web-ui.md](docs/web-ui.md).

## Desteklenen fatura özellikleri

Satış faturası · çok satır · KDV %0/1/10/20 · kuruşlu tutar ve ondalıklı miktar · satır iskontosu **veya** fatura yüzde iskontosu · dolar takipli ya da dövizsiz · fatura notu · kapalı fatura (kasa tahsilatı) · geriye tarihli fatura (en fazla 7 gün) · e-Fatura senaryosu (temel/ticari) · **e-Arşiv / e-Fatura** (sayaç cariye göre, WOLVOX e-belge yuvarlaması) · **internet satışı** (web adresi, ödeme, kargo) · **alıştan iade** · **KAMU faturası** (harcama birimi = carinin VKN'si) · barkodlu stok (satır barkodu) · cari mükellefiyet kontrolü (GİB listesi).

GİB'e gönderim: entegrasyon numaralı taslağı EDM'ye yükler, gönderim EDM portalından yapılır.

Henüz yok: otomatik GİB gönderimi (`SendInvoice`), satıştan iade, harcama birimi carisinden farklı KAMU faturası, banka/POS tahsilatı, döviz cinsinden belge, cari/stok otomatik oluşturma, e-belge durum takibi.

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

Tüm CLI komutları (`plan`, `compare-golden`, `write-test`, `ubl-build`, `edm-get`, `edm-list`, `edm-load-draft` …), referans fatura ile doğrulama yöntemi, test yazımı prosedürü ve bilinen tuzaklar: [docs/development.md](docs/development.md), [docs/edm-integration.md](docs/edm-integration.md).

## Sunucuya kurulum

Paket (runtime gömülü, sunucuya .NET kurmak gerekmez):

```bash
powershell -ExecutionPolicy Bypass -File scripts\deploy\publish.ps1
```

Sunucuda Windows servisi olarak kurulum, güncelleme ve kaldırma: [docs/deployment-windows-service.md](docs/deployment-windows-service.md).

## Proje yapısı

```text
src/Wolvox.Invoice.Core/              WOLVOX'tan bağımsız çekirdek: model, doğrulama, eşleştirme, hesap, depo
src/Wolvox.Invoice.Adapters.Wolvox/   Firebird: salt okunur aramalar, yazma planı, yazıcı, e-belge durum yazıcı,
                                      karşılaştırma; EInvoice/: WOLVOX kaydı → UBL, EDM taslak + geri yazım
src/Wolvox.Invoice.Edm/               EDM web servisi istemcisi (WSDL'den üretildi) ve UBL-TR üretici/karşılaştırıcı
src/Wolvox.Invoice.Api/               HTTP API v1 + Windows servisi
src/Wolvox.Invoice.Cli/               geliştirme ve doğrulama araçları
tests/Wolvox.Invoice.Tests/           birim testleri
scripts/                              keşif (salt okunur SQL), DB diff, API testleri, dağıtım betikleri
config/                               WOLVOX varsayılan değer profili (+ git dışı firma bilgisi ve e-belge şablonları)
docs/                                 mimari, API, kurulum, production hazırlığı, WOLVOX yazma modeli, EDM entegrasyonu
```

Mimari: [docs/architecture.md](docs/architecture.md) · WOLVOX veri modeli ve kanıtlar: [docs/wolvox-invoice-write-model.md](docs/wolvox-invoice-write-model.md) · EDM ve e-belge: [docs/edm-integration.md](docs/edm-integration.md) · Şema: [docs/wolvox-schema.md](docs/wolvox-schema.md)
