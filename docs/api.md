# WOLVOX Fatura Entegrasyon API (v1)

Kaynak sistemlerin (ör. PHP web sitesi) WOLVOX'a fatura göndermesi için HTTP/JSON servisi. Kod: `src/Wolvox.Invoice.Api`.

> Durum (2026-09-30): API çalışıyor ve yerelde 18 uç nokta senaryosuyla sınandı (`scripts/api/smoke-test.ps1`). Onay (`approve`) `DRY_RUN` / yazma izni kapalıyken **yalnızca plan döner**, WOLVOX'a yazmaz. Yazma yalnızca `.env` izinleri + WEB test DB'si için açılır (bkz. `WriteGuard`). Production yazımı henüz kapalı.
>
> **Uçtan uca yazım doğrulandı (WEB test şirketi):** `API-E2E-0001` → `POST /invoices` (202) → aynı istek tekrar (200 `replayed`) → `approve` → **`CREATED`, FATURA 16038 / 008699**, geri okuma temiz (401 eşleşme + 8 trigger) → ikinci `approve` 409. Yazma izni yalnızca test süresince açıldı.

## Mimari ve dağıtım

```
[PHP web sitesi] ⇄ HTTP/JSON ⇄ [.NET entegrasyon servisi] ⇄ Firebird ⇄ [WOLVOX DB]
 (mevcut sunucu)                (WOLVOX sunucusunda / aynı ağda)      (internete açılmaz)
```

- .NET servisi WOLVOX'un bulunduğu Windows sunucuda (veya aynı ağda) **Windows servisi** olarak çalışır. .NET Runtime ya da self-contained tek exe gerekir; IIS gerekmez. PHP tarafında yalnızca HTTP isteği atılır.
- Servis DB ile aynı ağda olursa Firebird portu (3050) internete kapatılabilir (keşifte **yüksek risk** olarak işaretlendi).
- **Bağlantı modelleri:**
  1. **Push:** PHP siparişi doğrudan `POST /api/v1/invoices` ile gönderir. Servisin PHP sunucusundan erişilebilir olması gerekir (HTTPS + API anahtarı veya VPN).
  2. **Pull (paylaşımlı hosting için önerilen, henüz yok):** Servis PHP sitesindeki bir uç noktadan bekleyen siparişleri periyodik olarak çeker, sonucu geri bildirir. WOLVOX tarafında dışarıya port açılmaz. Bu, API'nin kullandığı işleme katmanının üzerine bir "source adapter" olarak eklenecek.

## Kimlik doğrulama

Her istekte `X-Api-Key: <anahtar>` başlığı zorunludur (`.env` `API_KEY`, en az 24 karakter; sabit zamanlı karşılaştırma). Anahtar yoksa `401 {"error_code":"UNAUTHORIZED"}`. `GET /api/health` anahtarsızdır ve ayrıntı vermez. Varsayılan dinleme adresi `http://localhost:5080` (`API_URLS`). Dışarıya açılacaksa önüne HTTPS gerekir.

## Uç noktalar

| Metot | Yol | Açıklama | Başarılı |
|---|---|---|---|
| GET | `/api/health` | Depo + WOLVOX bağlantısı | 200 / 503 |
| POST | `/api/v1/invoices` | Yeni fatura isteği: doğrula, eşleştir, hesapla, onaya al | 202 `APPROVAL_REQUIRED`; aynı içerik tekrar → 200 `replayed:true` |
| PUT | `/api/v1/invoices/{external_id}` | **Revizyon:** WOLVOX'a yazılmamış kaydın isteğini değiştir, yeniden işle | 200 |
| GET | `/api/v1/invoices/{external_id}` | Kayıt: durum, WOLVOX fatura kimliği/numarası | 200 |
| GET | `/api/v1/invoices/{external_id}/status` | Kısa durum | 200 |
| POST | `/api/v1/invoices/{external_id}/approve` | Onay: güncel ana veriyle yeniden doğrular, yazma planını kurar; izin varsa WOLVOX'a yazar ve geri okuyup doğrular | 200 (`dry_run:true` veya `CREATED`) |
| POST | `/api/v1/invoices/{external_id}/cancel` | WOLVOX'a yazılmamış kaydı iptal | 200 `CANCELLED` |
| POST | `/api/v1/invoices/{external_id}/retry` | `FAILED` ve yazılmamış kaydı saklanan istekle yeniden işle | 202 |
| GET | `/api/v1/customers/search?tax_number=\|tc_number=\|code=` | Cari eşleştirme (VKN → TCKN → kod) | 200 / 404 / 409 |
| GET | `/api/v1/stocks/search?code=` | Stok (yalnızca stok kodu) | 200 / 404 |

### Hata kodları

| HTTP | `error_code` | Anlamı |
|---|---|---|
| 400 | `VALIDATION_ERROR` | JSON okunamadı: **tanınmayan alan**, yanlış tip (ör. tutar string) |
| 422 | `VALIDATION_ERROR`, `CUSTOMER_NOT_FOUND`, `DUPLICATE_CUSTOMER`, `CUSTOMER_MISMATCH`, `STOCK_NOT_FOUND`, `TOTAL_MISMATCH` | İş kuralı |
| 409 | `DUPLICATE_REQUEST` | Aynı `external_id` **farklı içerikle** geldi (değişiklik için PUT) |
| 409 | `REVISION_NOT_ALLOWED` | Kayıt WOLVOX'a yazılmış / iptal edilmiş; revizyon, iptal veya onay yapılamaz |
| 404 | `NOT_FOUND` | `external_id` yok |
| 503 | `WOLVOX_UNAVAILABLE`, `DB_UNAVAILABLE` | WOLVOX veya entegrasyon deposu erişilemiyor (tekrar denenebilir) |
| 502 | `WOLVOX_UNAVAILABLE` (approve) | Yazım başarısız, **rollback yapıldı**; kayıt `FAILED`, `retry` ile tekrar |
| 200 | (approve) durum `E_INVOICE_PENDING`, kayıtta `EDM_ERROR` | Fatura WOLVOX'a yazıldı ama EDM adımı başarısız; `POST /invoices/{id}/e-invoice/retry` (aynı UUID; EDM'de kayıt varsa `EDM_RECORD_EXISTS` 409) |
| 422 | `DOCUMENT_TYPE_MISMATCH` (approve) | Cari kartında e-Arşiv seçili ama VKN GİB e-Fatura listesinde, e-belge türü boş ya da sayaçla uyumsuz; KAMU tutarsızlığı (kamu kurumu carisinde `spending_unit_tax_number` yok / carinin VKN'si değil / cari e-Fatura temel değil, ya da kamu olmayan cariye harcama birimi); USD belge istenen cari dolar takipli değil. Yazılmaz; kayıt onay bekler, cari kartı düzeltilip yeniden onaylanır. |

### Durumlar

`RECEIVED → VALIDATING → CUSTOMER_CHECK → STOCK_CHECK → READY → APPROVAL_REQUIRED → APPROVED → SENDING_TO_WOLVOX → CREATED`. Ek durumlar: `FAILED`, `CANCELLED`. e-Belge gönderimini WOLVOX yapar; API faturayı "gönderilecek" (`EFATURA_DURUM=1`) bırakır.

## İstek modeli

Örnekler: `docs/examples/*.json`. Tutarlar **sayı** olmalı (string reddedilir). Tanınmayan alanlar reddedilir.

```json
{
  "external_id": "PRODOS-WEB-928392",
  "customer": { "tax_number": "", "tc_number": "", "code": "PBE1624", "name": "…" },
  "invoice": {
    "type": "SALE", "currency": "TRY", // SALE | PURCHASE_RETURN (alıştan iade; return_of zorunlu)
    "return_of": null,                // PURCHASE_RETURN: { "invoice_no": "YZA2026000000001", "invoice_date": "2026-09-28" }
    "invoice_date": "2026-09-28",     // boş: onay günü. En fazla 7 gün geriye (onay günü esas), ileri tarih yok.
                                      // Geriye tarihte saat = onay saati, kur o ana göre; yanıtta EDM seri uyarısı
    "description": "fatura notu (ACIKLAMA_2)",
    "discount_rate": 0,               // fatura yüzde iskontosu (cari iskontosu alanları); satır iskontosuyla birlikte kullanılamaz
    "closed": false,                  // kapalı fatura: kasaya tahsilat (WOLVOX_CASH_NAME)
    "currency_tracking": null,        // null: cari kartına göre ($), false: dövizsiz
    "document_currency": null,        // e-belge para birimi: "TRY" | "USD"; null → cari kartı (CARI.EFATURA_HESAP 2 = USD). USD yalnızca $ takipli caride
    "exchange_rate": null,            // kur (1 $ = ? ₺, ≤ 4 ondalık): verilirse alış = satış = bu kur; null → fatura anındaki WOLVOX kuru
    "scenario": null,                 // "TEMEL" | "TICARI" (boşsa cari kartındaki)
    "spending_unit_tax_number": null, // KAMU: kamu kurumu carisinde zorunlu, carinin VKN'si; diğer carilerde verilemez
    "internet_sale": {                // web siparişi (e-Arşiv internet satışı); verilmezse normal fatura
      "web_address": "https://www.prodos.com.tr",
      "payment_method": "KREDIKARTI/BANKAKARTI",   // | EFT/HAVALE | KAPIDAODEME | ODEMEARACISI | DIGER
      "payment_intermediary": null,   // ODEMEARACISI ise zorunlu (aracı adı)
      "payment_note": null,           // DIGER ise zorunlu
      "payment_date": "2026-10-01",   // fatura tarihinden sonra olamaz
      "shipment_date": "2026-10-01",  // kargoya veriliş
      "carrier": { "tax_number": "…", "name": "… KARGO A.Ş." }   // veya tc_number + ad soyad
    }
  },
  "items": [
    { "stock_code": "ST06042", "quantity": 1, "unit": "ADET", "unit_price": 100.00, "vat_rate": 20, "discount_rate": 0,
      "description": "isteğe bağlı: faturada görünecek ürün adı (FATURAHR.STOK_ADI); boşsa stok kartı adı, en fazla 250 karakter" }
  ],
  "totals": { "grand_total": 120.00 }   // kuruş düzeyinde karşılaştırılır; uyuşmazsa TOTAL_MISMATCH
}
```

## Revizyon ve alan ekleme süreci

**Faturanın revizyonu**

| Durum | Davranış |
|---|---|
| WOLVOX'a yazılmamış (`RECEIVED/READY/APPROVAL_REQUIRED/FAILED`) | `PUT` ile istek değiştirilir, yeniden doğrulanır ve onaya düşer. `cancel` ile iptal edilir. |
| WOLVOX'a yazılmış, e-belge gönderilmemiş | API revizyonu **reddeder** (409). Düzenleme WOLVOX ekranından yapılır (bizim yazdığımız faturada doğrulandı). API'den düzenleme ileride referans karşılaştırmasıyla doğrulanıp eklenebilir. |
| e-Belge gönderilmiş (resmi) | Resmi faturaya dokunulmaz. Gerekirse iade/düzeltme WOLVOX'ta yapılır. |

**Yeni alan eklemek** (ör. yeni e-Fatura alanı, iskonto türü):
1. WOLVOX'ta o alanı içeren bir referans fatura kesilir (test şirketinde, e-belge gönderilmeden).
2. `compare-golden` / `show-invoice` ile alanın hangi tabloya ve kolona nasıl yazıldığı çıkarılır.
3. İstek modeline alan **isteğe bağlı** olarak, plana eşlemesi eklenir; birim testi ve referans karşılaştırmasıyla doğrulanır.
4. İsteğe bağlı alan eklemek mevcut istemcileri bozmaz. Kırıcı değişiklikte `/api/v2` açılır, `/api/v1` bir süre sürdürülür.

Tanınmayan alan reddedildiği için kaynak sistem henüz desteklenmeyen bir alan gönderirse bunu **hemen** fark eder (sessiz veri kaybı olmaz).

## PHP örneği (push)

```php
<?php
$payload = [
  'external_id' => 'PRODOS-WEB-' . $orderId,
  'customer'    => ['tax_number' => $vkn, 'code' => $cariKodu],
  'invoice'     => ['type' => 'SALE', 'currency' => 'TRY', 'description' => 'Sipariş #' . $orderId],
  'items'       => array_map(fn($l) => [
      'stock_code' => $l['sku'], 'quantity' => (float)$l['qty'], 'unit' => 'ADET',
      'unit_price' => (float)$l['price'], 'vat_rate' => (int)$l['vat'], 'discount_rate' => 0,
  ], $lines),
  'totals'      => ['grand_total' => (float)$grandTotal],
];
$ch = curl_init('https://ENTEGRASYON-SUNUCUSU/api/v1/invoices');
curl_setopt_array($ch, [
  CURLOPT_POST => true,
  CURLOPT_HTTPHEADER => ['Content-Type: application/json', 'X-Api-Key: ' . getenv('WOLVOX_API_KEY')],
  CURLOPT_POSTFIELDS => json_encode($payload, JSON_UNESCAPED_UNICODE | JSON_PRESERVE_ZERO_FRACTION),
  CURLOPT_RETURNTRANSFER => true,
  CURLOPT_TIMEOUT => 30,
]);
$body = json_decode(curl_exec($ch), true);
$http = curl_getinfo($ch, CURLINFO_HTTP_CODE);
// 202/200: kabul (onay bekliyor) · 409: aynı external_id farklı içerik · 422: iş kuralı · 503: sonra tekrar dene
```

Ağ hatasında **aynı istek aynı `external_id` ile güvenle tekrar gönderilebilir**: aynı içerik ikinci faturayı oluşturmaz, mevcut durumu döner.

## Yapılandırma (.env)

`API_KEY`, `API_URLS` (varsayılan `http://localhost:5080`), `WOLVOX_API_TARGET` (`test`|`prod`), `WOLVOX_COUNTER_ID`, `WOLVOX_WRITE_USER`, `WOLVOX_CURRENCY_TRACKING`, `WOLVOX_CASH_NAME`, `AUTO_INVOICE` (false), `ALLOW_DIRECT_DB_WRITE` (false), `DRY_RUN` (true), `WOLVOX_WRITE_ALLOWED_DB`.

## Henüz yapılmayanlar

- Windows servisi olarak kurulum (`UseWindowsService`) ve HTTPS
- Pull modeli (PHP'den bekleyen siparişleri çekme + sonucu bildirme)
- `AUTO_INVOICE=true` ile otomatik yazım (şu an bilinçli olarak yok; READY'de bekler)
- Production için ayrı, yetkisi kısıtlı Firebird kullanıcısı; production yazma izni
