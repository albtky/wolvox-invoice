# Arayüz deneme düzeneği (Firebird'siz uçtan uca)

**Amaç:** Üretim modülünün, Teklif / Sipariş çıktısının (PDF + Yazdır) ve Modül Ayarları'nın arayüzünü, gerçek sunucu koduyla birlikte tarayıcıda denemek. WOLVOX / Firebird / EDM olmadan çalışır.

| Parça | Gerçek mi? |
|---|---|
| `ProductionEndpoints`, `ProductionService`, `DocumentService` (teklif / sipariş), `DocumentPdfService` + `DocumentPrintTemplate` (PDF), `CompanyProfileService`, `ModuleService` + `ModuleGuard` (423), `SubmissionStore` (SQLite, bellekte), JSON seçenekleri | **gerçek** (üretim kodu) |
| Arayüz (`src/Wolvox.Invoice.Api/wwwroot`: `index.html`, `app.js`, `app.css`) | **gerçek** |
| WOLVOX cari / stok kartları ve stok bakiyesi | **sahte** (`Program.cs` içinde 2 cari, 3 stok; bakiye `POST /web/api/__test/balance`) |
| Fatura sihirbazının etkisi, tahsilat kaydı | `POST /web/api/__test/invoice`, `/__test/collection` kancaları (gerçek akışın belge / tahsilat durumuna etkisini taklit eder) |
| Oturum / CSRF / kullanıcı | Yok; kullanıcı adı `X-Test-User` başlığından (varsayılan `admin`; yetkili listesi yalnızca `admin`) |
| Ayarlar (Şirket bilgileri, Modül Ayarları) uçları | PHP sitesindeki yönetici akışının karşılığı: yönetici = `admin`, şifre **`pw-ok`** (PHP'de gerçek şifre doğrulanır — `tests/real-stack`) |
| Satır fiyatı (`/documents/price`) | **sahte** (MAMUL1 100, HAM1 12,5; WOLVOX satış fiyatı 1 yerine) |

Bu klasör `WolvoxInvoice.sln` içinde **değildir**: `publish.ps1` ve `dotnet test` onu derlemez.

## Çalıştırma

```bash
dotnet build tests/ui-harness -c Release -o /tmp/ui-harness-out
dotnet /tmp/ui-harness-out/UiHarness.dll "$(pwd)/src/Wolvox.Invoice.Api/wwwroot" 8777 &   # her koşudan önce TAZE başlatın (veri bellekte kalır)
node tests/ui-harness/production-smoke.js                                                # Playwright gerekir
```

(KALDIRILDI 2026-11-07: eski talep / iş emri arayüzü Atölye lehine kaldırıldı; sunucu tarafı `ProductionServiceTests` ile sürüyor) eski `production-smoke.js` (65 denetim): reddedilen teklif · kabul → sipariş + iş emri (tek kayıt) · malzeme eksik → satın alma → kısmi kabul → üretim ·
tüketim / üretim / ara + final kalite (uygunsuzlukta neden zorunlu) · sevkiyat onayı ve sevkiyat sınırları · kısmi sevkiyatta fatura sihirbazının sevk edilen miktarla dolması ·
fatura kapısı · tahsilat bağlama · kısmi tahsilatta yetkili kapanışı · yetkisiz kullanıcı · durum filtreleri · 390 px taşma · ekrana ham değer ("null") sızmaması.
`documents-modules-smoke.js` (92 denetim; poppler araçları gerekir): teklif / sipariş **satır iskontosu + toplamlar**, **Yazdır** (gizli çerçeve `print()`; aynı PDF'in birebir görünümü) ve **PDF İndir** (dosya adı `Teklif_<No>_<Müşteri>.pdf`, içerik), liste satırı düğmeleri, hata iletileri (kayıt yok / PDF üretilemedi), **70 satırlı çok sayfalı sipariş** (tablo başlığı tekrarı, "Sayfa x/N"), sipariş **teslim tarihi**, **Şirket bilgileri + logo** (yanlış şifre, geçersiz IBAN, PNG/JPEG dışı dosya; boş alanlar çıktıda görünmez), **Modül Ayarları** (menü anında kalkar — sayfa yenilenmeden —, pasif adres açıklama paneli, API 423, bağımlılık zinciri + onay penceresi, "geri al", yeniden aktifte veri geri gelir, başka oturumdaki değişiklik 423 ile öğrenilir, ana sayfa pasifken ilk aktif modüle yönlenir), yönetici olmayan kullanıcı. Her koşudan önce harness'i taze başlatın:
```bash
node tests/ui-harness/documents-modules-smoke.js
```
Gerçek PHP sitesi + gerçek geçit + iki şirket için: `tests/real-stack/` (`bash tests/real-stack/run.sh`).

Playwright depoda bağımlılık değildir: bulut oturumlarında hazırdır; yerelde `npm i -D playwright` + `npx playwright install chromium`.
Ekran görüntüleri `KF_SHOTS` (varsayılan: geçici klasör) altına yazılır.
