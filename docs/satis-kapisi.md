# Satış kapısı (Mila yönetim paneli → Mila fatura)

Mila yönetim paneli (YP) bir satışı Mila'ya **onay bekleyen satış kaydı** olarak bırakır. Kayıt Mila'da elle onaylanır ya da reddedilir; YP durumu Mila'dan okur. WOLVOX'a ve EDM'ye dokunan tek yer Mila'dır. Onay yeni bir yazma yolu açmaz: mevcut kaydet → onayla akışı çağrılır (aynı `WriteGuard`, `DRY_RUN`, `AUTO_INVOICE=false`). Uzaktan Destek kapısının (`docs/uzaktan-destek-entegrasyonu.md`) durum türetme ve çift fatura korumaları ortak kullanılır.

**Durum (2026-12-15):** arka uç ve arayüz kodlandı (`claude/satis-kapisi-mila-yp` dalı). Canlıya kurulmadı.

- .NET testleri: 975 / 975 geçti (yeni `SaleTests`: 21 test).
- PHP testleri: 186 / 186 geçti (`/sales` yönlendirmesini kapsamaz).
- Gerçek servis denemesi (iki şirket, sahte WOLVOX adresi, `DRY_RUN`, tarayıcısız): kapı ve personel uçlarında 13 denetim geçti.
- `tests/real-stack/e2e.js` satış kapısı bölümü yazıldı; tarayıcı kurulamadığı için **çalıştırılmadı**.
- **Gerçek WOLVOX, EDM ve YP ile hiç denenmedi.**

## Parçalar

| Dosya | İçerik |
|---|---|
| `Core/Partner/SaleContract.cs` | Gövde modeli, `external_id` biçimi, doğrulama, iç fatura isteğine dönüştürme, fatura notu |
| `Core/Idempotency/SubmissionStore.Sales.cs` | `sat_records` (satış kaydı), `sat_product_map` (ürün → stok kartı); tablolar kendiliğinden oluşur |
| `Api/Partner/SaleService.cs` | Alım, durum, onay, ret, cari seçimi / açma, ürün eşlemesi (şirket başına) |
| `Api/Partner/SaleHub.cs` | Şirket seçimi, şirketler arası revizyon koruması |
| `Api/Partner/SaleSetup.cs` | Kapı uçları (ayrı port, kaynak anahtarı) ve personel uçları |
| `wwwroot/js/sales.js` | "Satış kapısı" ekranı: liste, ayrıntı, onay / ret, cari, ürün eşlemesi |
| `php/kolay-fatura/public/api.php` | `/sales/*` yönlendirmesi (oturum, CSRF, istek sınırı) |

Modül kodu `satis-kapisi` (Fatura modülüne bağlı). Menü yalnızca kapı açık ve modül etkinse görünür.

## Sunucu ayarları (`.env`; değerler depoya yazılmaz)

| Anahtar | Anlamı |
|---|---|
| `PARTNER_ENABLED` | `true` olmadıkça kapı kapalı |
| `PARTNER_URLS` | Varsayılan `http://localhost:9092`; yalnızca localhost, dışarıya tünel + erişim kontrolüyle |
| `PARTNER_SALES_KEY_<KAYNAK>` | Kaynak başına anahtar (YP için `PARTNER_SALES_KEY_MYP`). En az 32 karakter, `API_KEY` / `GATEWAY_API_KEY`'den farklı. Anahtar yalnızca kendi kaynağının kaydını bırakır |
| `PARTNER_SALES_COMPANIES` | Satış alan şirketler (ör. `001,007`) |
| `SALES_ADMINS` | Ürün eşlemesini değiştirebilen kullanıcılar. Onay / ret oturum açmış her kullanıcıdadır |

## Kapı uçları

Başlıklar: `X-Partner-Key` (anahtar), `X-Sent-At` (ISO 8601 gönderim zamanı; yoksa ya da saat farkı büyükse 400). Hata gövdesi `{"error":{"code","message","details"}}`.

### `POST /partner/v1/sales`

```json
{
  "external_id": "MYP-ABN-000123-R1",
  "source": "MYP",
  "company": "001",
  "customer": { "tax_id": "1234567890", "name": "Deneme Müşteri A.Ş.", "musteri_no": "PRD-00042", "wolvox_code": null },
  "lines": [{ "product_code": "ABN-AYLIK", "description": "Mila aylık abonelik", "quantity": 1,
              "unit_price_kurus": 150000, "period": "2026-12-01/2026-12-31", "source_ref": null }],
  "net_total_kurus": 150000,
  "currency": "TRY",
  "note": null
}
```

- `external_id`: `{KAYNAK}-{kayıt}-R{revizyon}`; öneki `source` ile aynı.
- `company` zorunlu; `PARTNER_SALES_COMPANIES`'te yoksa 422 `COMPANY_NOT_ALLOWED`. Kimlik ilk gittiği şirkete bağlı kalır.
- Fiyatlar **KDV hariç** kuruş; KDV oranı Mila'daki stok kartından alınır. Yalnızca `TRY`.
- Yanıt: yeni kayıt **201**, aynı içerikle tekrar **200** (aynı kayıt döner). Aynı kimlik farklı içerikle 409 `DUPLICATE_REQUEST`.
- Alınamayan (`failed`, WOLVOX'a yazılmamış) kaydın aynı kimlikle tekrarı yeniden değerlendirilir; yeni fatura açılmaz.

### `POST /partner/v1/sales/status`

Gövde `{"external_ids": [...]}` (en fazla 100). Yalnızca anahtarın kendi kaynağına ait bilinen kayıtlar döner; bilinmeyen kimlik listede yer almaz.

Kayıt biçimi (alım yanıtıyla aynı): `external_id`, `company`, `status`, `reason`, `releasable`, `official_no`, `invoice {date, net_kurus, gross_kurus}` (yazılmadıysa `null`), `payment` (yazılmadıysa `null`; fatura iptal / silinmişse `not_applicable`), `alerts`.

| `status` | Anlamı |
|---|---|
| `processing` | Alım sürüyor |
| `customer_pending` | Cari bulunamadı ya da birden fazla eşleşti; Mila'da cari seçilmesi / açılması bekleniyor |
| `pending_approval` | Mila'da onay bekliyor |
| `rejected` | Mila'da reddedildi (`reason` gerekçe) |
| `failed` | Alınamadı ya da yazım başarısız. Yeni revizyon yalnızca `releasable: true` iken gönderilir |
| `written_no_number` | WOLVOX'a yazıldı, resmi numara yok |
| `numbered_not_sent` | Resmi numara var, gönderim doğrulanmadı |
| `invoiced` | Fatura gönderildi |
| `voided` | Fatura iptal / silindi |

### Hata kodları

| Kod | HTTP | Gönderen ne yapar |
|---|---|---|
| `VALIDATION_ERROR` | 400 / 422 | Gövdeyi düzeltir |
| `UNAUTHORIZED` | 401 | Anahtarı denetler |
| `COMPANY_NOT_ALLOWED` | 422 | Şirket kodunu denetler |
| `UNKNOWN_PRODUCT` | 422 | Mila'da ürün eşlemesi yapılınca aynı kimlikle yeniden gönderir |
| `DUPLICATE_REQUEST`, `REVISION_ACTIVE` | 409 | Yeniden göndermez; önceki revizyon Mila'da sonuçlanmalı |
| `RATE_LIMITED` | 429 | `Retry-After` süresi kadar bekler |
| `UNAVAILABLE` | 503 | Sonra yeniden dener (kayıt "yok" sayılmaz) |

## Mila'daki iş akışı

1. Kayıt gelir; ürün kodları şirketin eşleme tablosundan stok kartına çevrilir. Eşleme yoksa kayıt `failed` + `UNKNOWN_PRODUCT` olur, WOLVOX'a gidilmez.
2. Cari vergi numarası (ya da `wolvox_code`) ile bulunur. Bulunamaz ya da birden fazla eşleşirse kayıt `customer_pending` olur; personel kart seçer ya da yeni kart açar.
3. Personel ayrıntıyı açar, onaylar ya da gerekçeyle reddeder. Döviz takipli caride onay için kur girilir. Önceki yazımı başarısız kayıtta yeniden denemeden önce WOLVOX'ta faturanın oluşmadığı onaylanır.
4. Onay mevcut fatura akışını çağırır; e-belge EDM'ye yalnızca taslak olarak yüklenir.

Personel uçları (PHP geçidi üzerinden): `GET /sales/summary`, `GET /sales/records`, `GET /sales/records/{id}`, `POST /sales/records/{id}/approve|reject|recheck|choose-customer|customer`, `GET|POST /sales/products`, `POST /sales/products/remove`.

## Çift fatura koruması

- Aynı `external_id` ikinci fatura oluşturmaz.
- Bir kaydın serbest olmayan (`releasable: false`) revizyonu herhangi bir şirkette varken yeni revizyon alınmaz (409 `REVISION_ACTIVE`).
- WOLVOX yazımı belirsiz biten kayıt serbest bırakılmaz; gönderen yeniden göndermez, kontrol Mila'da yapılır.

## Bilinen sınırlar

- Yenileme mantığı Uzaktan Destek kapısından kopyalandı; ortak bir parçaya taşınmadı.
- Yalnızca `TRY`; döviz satışı bu sürümde yok.
