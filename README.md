# WOLVOX Fatura Entegrasyonu

Kaynak sistemlerden (web sitesi, sipariş sistemi vb.) gelen faturaları doğrulayıp **AKINSOFT WOLVOX 9**'a yazan .NET 8 servisi.

- Cari (VKN → TCKN → cari kodu) ve stok (stok kodu) eşleştirmesi WOLVOX üzerinden, **salt okunur**.
- Tutarlar WOLVOX'un hesapladığı şekilde, yalnızca `decimal` ile yeniden hesaplanır; kaynak toplamıyla kuruş düzeyinde karşılaştırılır.
- Aynı `external_id` hiçbir koşulda ikinci faturayı oluşturmaz.
- Fatura WOLVOX'a ancak **onaydan sonra** yazılır; tek transaction, ardından geri okuma doğrulaması.
- e-Fatura/e-Arşiv gönderimini WOLVOX yapar; servis faturayı "gönderilecek" durumunda bırakır.

> **Durum:** WEB test şirketinde uçtan uca doğrulandı. **Production'a yazma henüz kapalı**; engeller ve hazırlık adımları [docs/production-readiness.md](docs/production-readiness.md) içinde.

## Nasıl çalışır?

```
[Kaynak sistem]  ⇄  HTTP/JSON (X-Api-Key)  ⇄  [WolvoxInvoiceApi servisi]  ⇄  Firebird  ⇄  [WOLVOX DB]
```

1. Kaynak sistem faturayı `POST /api/v1/invoices` ile gönderir → doğrulanır, eşleştirilir, hesaplanır → **onay bekler**.
2. Gerekirse `PUT` ile revize edilir veya `cancel` ile iptal edilir (WOLVOX'a yazılmadıysa).
3. `approve` → WOLVOX'a yazılır → yanıtta WOLVOX fatura kimliği ve numarası döner.

Ayrıntı: [docs/api.md](docs/api.md) (uç noktalar, hata kodları, PHP örneği).

## Desteklenen fatura özellikleri

Satış faturası · çok satır · KDV %0/1/10/20 · kuruşlu tutar ve ondalıklı miktar · satır iskontosu **veya** fatura yüzde iskontosu · dolar takipli ya da dövizsiz · fatura notu · kapalı fatura (kasa tahsilatı) · e-Fatura senaryosu (temel/ticari) · kamu harcama birimi VKN.

Henüz yok: e-Fatura/e-Arşiv sayacının otomatik seçimi, banka/POS tahsilatı, iade faturası, döviz cinsinden fatura, cari/stok otomatik oluşturma, e-belge durum takibi.

## Geliştirici için hızlı başlangıç

Gereksinimler: Windows, .NET 8 SDK, WOLVOX Firebird sunucusuna ağ erişimi. `.env.example` dosyasını `.env` olarak kopyalayıp doldurun. `.env` **Git'e girmez**; gerçek şifre/anahtar hiçbir dosyaya yazılmaz.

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

Tüm CLI komutları, referans fatura ile doğrulama yöntemi, test yazımı prosedürü ve bilinen tuzaklar: [docs/development.md](docs/development.md).

## Sunucuya kurulum

Paket (runtime gömülü, sunucuya .NET kurmak gerekmez):

```bash
powershell -ExecutionPolicy Bypass -File scripts\deploy\publish.ps1
```

Sunucuda Windows servisi olarak kurulum, güncelleme ve kaldırma: [docs/deployment-windows-service.md](docs/deployment-windows-service.md).

## Proje yapısı

```text
src/Wolvox.Invoice.Core/              WOLVOX'tan bağımsız çekirdek: model, doğrulama, eşleştirme, hesap, depo
src/Wolvox.Invoice.Adapters.Wolvox/   Firebird: salt okunur aramalar, yazma planı, yazıcı, karşılaştırma
src/Wolvox.Invoice.Api/               HTTP API v1 + Windows servisi
src/Wolvox.Invoice.Cli/               geliştirme ve doğrulama araçları
tests/Wolvox.Invoice.Tests/           birim testleri
scripts/                              keşif, DB diff, API duman testi, dağıtım betikleri
config/                               WOLVOX varsayılan değer profili
docs/                                 mimari, API, kurulum, production hazırlığı, WOLVOX yazma modeli
```

Mimari: [docs/architecture.md](docs/architecture.md) · WOLVOX veri modeli ve kanıtlar: [docs/wolvox-invoice-write-model.md](docs/wolvox-invoice-write-model.md) · Şema: [docs/wolvox-schema.md](docs/wolvox-schema.md)
