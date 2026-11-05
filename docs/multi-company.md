# Çok şirketli çalışma (001 + 007 …)

Kullanıcı isteği 2026-10-11: aynı Kolay Fatura sitesinden birden fazla WOLVOX şirketi yönetilir (001 Prodos Bilişim – Yaşar Yolasığmaz,
007 Yz Robotik – Emrullah Yolasığmaz). Kullanıcılar ve giriş aynıdır; arayüzde **sağ üstte şirket seçici** vardır. Her şirketin
kendi WOLVOX veritabanı, EDM hesabı, sayaçları ve işlem kaydı vardır.

## Nasıl çalışır

```
tarayıcı ──X-Company: 007──▶ PHP (api.php) ──X-Company──▶ geçit / API (.NET)
                                                          │ UseCompany ara katmanı
                                                          ├─ 001 → ana DI (hiçbir şey değişmez)
                                                          └─ 007 → o şirketin servis sağlayıcısı
                                                               (kendi WolvoxReadOnlyDb, SubmissionStore, EDM/yazma ayarları)
```

- Seçili şirket tarayıcıda saklanır (`localStorage kf-company`), her istekte `X-Company` başlığı gider. Başlık yoksa **varsayılan şirket**
  (001) kullanılır: eski hosting/istemciler bozulmaz, API (`/api/v1`) çağıranları da.
- Varsayılan şirket ana DI'dır; ara katman onun için hiçbir şeyi değiştirmez. Diğer şirketler için ayrı bir servis sağlayıcısı kurulur
  (tembel, ilk istekte). **Bir şirketin yapılandırma hatası yalnızca o şirketin isteklerini düşürür** (`503 COMPANY_UNAVAILABLE`);
  001 ve servisin açılışı etkilenmez. Bilinmeyen şirket kodu → `400 UNKNOWN_COMPANY`.
- `GET /gateway/v1/companies` (PHP: `GET api.php?r=/companies`, .NET web: `/web/api/companies`, API: `/api/v1/companies`) şirket listesini verir
  (kod, ad, varsayılan mı, **salt okunur mu**, kullanılabilir mi). Şirket başlığından bağımsızdır.
- Arayüz: varsayılan dışı şirkette üst çubuğun altında turuncu bant + turuncu seçici; 4. adım özetinde "Şirket" satırı; salt okunur şirkette
  mevcut "Prova modu · WOLVOX'a yazılmaz" rozeti. Şirket değişince sayfa yenilenir (durum sıfırlanır).
- İşlem kaydı (`web_audit`) şirket kodunu da yazar (`company` sütunu; eski kayıtlar boş = varsayılan şirket).
- **Şirket başına tutulan ayarlar (2026-11-05):** modül durumu (`module_settings`), şirket bilgileri + logo (`company_profile`), mali müşavir (`accountant_settings`) ve teklif / sipariş belgeleri şirketin **kendi** `submissions*.db` dosyasındadır; Ayarlar'daki ilgili sekmeler üstteki şirket seçicideki şirketi değiştirir. PDF çıktısı da kaydın ait olduğu şirketin deposundan ve profilinden üretilir (başka şirketin belge kimliği 404). Servisler `WebSetup` **ve** `CompanyRuntime`'a kayıtlıdır. Gerçek yığında iki şirketle deneme: `tests/real-stack/`.

## .env

Varsayılan şirket **eski, önekli olmayan** anahtarları kullanır (`WOLVOX_*`, `EDM_*` …). Diğer şirketler `COMPANY_<kod>_` önekiyle verilir:

```
COMPANIES=001,007
DEFAULT_COMPANY=001
COMPANY_001_NAME=Prodos Bilişim - Yaşar Yolasığmaz
COMPANY_007_NAME=Yz Robotik - Emrullah Yolasığmaz
COMPANY_007_WOLVOX_API_TARGET=prod
COMPANY_007_WOLVOX_HOST=localhost
COMPANY_007_WOLVOX_PORT=3050
COMPANY_007_WOLVOX_DATABASE=C:\AKINSOFT\Wolvox9\Database_FB\007\2022\WOLVOX.FDB
COMPANY_007_WOLVOX_USER=...
COMPANY_007_WOLVOX_PASSWORD=...
COMPANY_007_EDM_API_USER=...
COMPANY_007_EDM_API_PASSWORD=...
```

Güvenlik kuralları (kodda zorunlu, `CompanyCatalog`):

- Varsayılan olmayan şirkette **`WOLVOX_*` ile başlayan her anahtar** ve `EDM_API_USER/PASSWORD`, `EDM_SEND_ENABLED`, `EDM_DRAFT_ONLY`,
  `ALLOW_DIRECT_DB_WRITE`, `DRY_RUN`, `AUTO_INVOICE`, `SUBMISSION_DB_PATH` **001'den miras alınmaz**. Yapılandırma eksikliği, 007 işleminin
  001 veritabanına ya da EDM hesabına gitmesine yol açamaz.
- Hiçbir yazma bayrağı verilmezse şirket **salt okunur** çalışır (`DRY_RUN` varsayılanı true, `ALLOW_DIRECT_DB_WRITE` false). Yazmayı açmak
  için o şirketin `COMPANY_007_ALLOW_DIRECT_DB_WRITE=true`, `_DRY_RUN=false`, `_WOLVOX_WRITE_ALLOWED_DB`, `_WOLVOX_ALLOW_PRODUCTION_WRITE=true`
  ve sayaç/kasa/e-belge ayarları gerekir. **Bunlar ancak 007'de keşif + referans fatura karşılaştırması tamamlanınca, kullanıcı kararıyla açılır.**
- İki şirket aynı veritabanına (host + port + yol) ya da aynı işlem kaydı dosyasına bakamaz: açılışta `COMPANY_UNAVAILABLE`.
- Ortak anahtarlar (`EDM_API_URL`, `EDM_API_ENV`, yapay zekâ, web, geçit) tüm şirketlerde aynıdır.
- İşlem kaydı varsayılanı `data/submissions-007.db` (001'inki `data/submissions.db`). `external_id`'ler şirketler arası çakışmaz.

## Şirkete özel dosyalar (git dışı)

`companies/007/config/` altında: `edm-supplier.local.json` (satıcı bilgisi: **007'nin** firması), `edm-xslt/earsiv.xslt` / `efatura.xslt`,
`edm-kamu.local.json` (gerekirse), isteğe bağlı `wolvox-default-zeros.json` (yoksa ortak profil kullanılır; 007'nin WOLVOX şeması 001'le
aynı sürümse yeterli — keşifte doğrulanır). Bu dosyalar 001'inkilerden **kopyalanmaz**: 007'nin EDM'den gönderilmiş bir referans XML'inden çıkarılır:

```powershell
dotnet run --project src\Wolvox.Invoice.Cli -- edm-extract-config <referans.xml> --supplier --company 007
dotnet run --project src\Wolvox.Invoice.Cli -- check-connection --company 007 --target prod
```

CLI'da `--company <kod>` o şirketin .env görünümünü kullanır; `config/` ve `docs/diff/` çıktıları `companies/<kod>/` altına gider. CLI production'a yazmaz (değişmez kural).

## 007'yi devreye alma sırası

1. **Salt okunur açılış (yazma kapalı):** `.env`'e `COMPANIES` + `COMPANY_007_*` bağlantı ve EDM bilgileri; sunucu paketini kur; Kolay Fatura'da şirket seçici,
   cari/stok araması, Faturalar, Gelen Faturalar, Rapor 007'de denenir.
2. **Keşif (salt okunur):** 007 DB'sinde sayaçlar (`FATURAFISSAYAC`: satış/alış, e-Fatura/e-Arşiv), kasa adı, e-belge ayarları (`EFATURA_AYAR`), döviz,
   `AYAR` yuvarlama alanları; şema 001 ile aynı mı. `scripts/discovery/*.sql` 007'ye karşı çalıştırılır.
3. **Referans karşılaştırma:** 007'de WOLVOX'tan kesilmiş gerçek faturalarla `compare-golden --company 007`; UBL için 007'nin gönderilmiş XML'iyle
   `ubl-build --compare`. Fark çıkan davranış koda girmeden önce açıklanır.
4. **Yazma izni (kullanıcı kararı):** yukarıdaki `COMPANY_007_…` yazma anahtarları, ilk fatura birlikte incelenir.

## Dağıtım sırası

Önce sunucu paketi (X-Company'yi tanır; başlık yokken eskisi gibi çalışır), sonra hosting zip'i (şirket seçici + `X-Company` aktarımı). Hosting'de ek
yapılandırma gerekmez: şirket listesi geçitten gelir. Seçici yalnızca sunucuda `COMPANIES` içinde en az iki şirket varsa görünür.
