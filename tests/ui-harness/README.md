# Üretim ekranı deneme düzeneği (Firebird'siz uçtan uca)

**Amaç:** Üretim modülünün arayüzünü, gerçek sunucu koduyla birlikte tarayıcıda denemek. WOLVOX / Firebird / EDM olmadan çalışır.

| Parça | Gerçek mi? |
|---|---|
| `ProductionEndpoints`, `ProductionService`, `DocumentService` (teklif / sipariş), `SubmissionStore` (SQLite, bellekte), JSON seçenekleri | **gerçek** (üretim kodu) |
| Arayüz (`src/Wolvox.Invoice.Api/wwwroot`: `index.html`, `app.js`, `app.css`) | **gerçek** |
| WOLVOX cari / stok kartları ve stok bakiyesi | **sahte** (`Program.cs` içinde 2 cari, 3 stok; bakiye `POST /web/api/__test/balance`) |
| Fatura sihirbazının etkisi, tahsilat kaydı | `POST /web/api/__test/invoice`, `/__test/collection` kancaları (gerçek akışın belge / tahsilat durumuna etkisini taklit eder) |
| Oturum / CSRF / kullanıcı | Yok; kullanıcı adı `X-Test-User` başlığından (varsayılan `admin`; yetkili listesi yalnızca `admin`) |

Bu klasör `WolvoxInvoice.sln` içinde **değildir**: `publish.ps1` ve `dotnet test` onu derlemez.

## Çalıştırma

```bash
dotnet build tests/ui-harness -c Release -o /tmp/ui-harness-out
dotnet /tmp/ui-harness-out/UiHarness.dll "$(pwd)/src/Wolvox.Invoice.Api/wwwroot" 8777 &   # her koşudan önce TAZE başlatın (veri bellekte kalır)
node tests/ui-harness/production-smoke.js                                                # Playwright gerekir
```

`production-smoke.js` (65 denetim): reddedilen teklif · kabul → sipariş + iş emri (tek kayıt) · malzeme eksik → satın alma → kısmi kabul → üretim ·
tüketim / üretim / ara + final kalite (uygunsuzlukta neden zorunlu) · sevkiyat onayı ve sevkiyat sınırları · kısmi sevkiyatta fatura sihirbazının sevk edilen miktarla dolması ·
fatura kapısı · tahsilat bağlama · kısmi tahsilatta yetkili kapanışı · yetkisiz kullanıcı · durum filtreleri · 390 px taşma · ekrana ham değer ("null") sızmaması.
Playwright depoda bağımlılık değildir: bulut oturumlarında hazırdır; yerelde `npm i -D playwright` + `npx playwright install chromium`.
Ekran görüntüleri `KF_SHOTS` (varsayılan: geçici klasör) altına yazılır.
