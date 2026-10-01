# Mimari

WOLVOX 9 (Firebird 2.5) için fatura entegrasyon servisi. Resmi bir fatura yazma API'si bulunmadığından (keşif: `docs/wolvox-discovery.md`) **kontrollü doğrudan DB yazımı** kullanılır. Yazılan kayıtlar, WOLVOX'un kendi kestiği faturalarla kolon kolon karşılaştırılarak doğrulanmıştır (`docs/wolvox-invoice-write-model.md`).

## Bileşenler

```text
src/
├── Wolvox.Invoice.Core/               WOLVOX'tan bağımsız çekirdek (DB bilmez)
│   ├── Invoice/        InvoiceRequest (normalize model), InvoiceCalculator (decimal, WOLVOX hassasiyeti),
│   │                   InvoiceStatus + ErrorCodes, InvoiceJson (snake_case, tanınmayan alan reddi)
│   ├── Validation/     InvoiceValidator, TaxIdValidator (VKN/TCKN kontrol hanesi)
│   ├── Customer/       CustomerMatcher: VKN → TCKN → cari kodu (isimle eşleştirme YOK)
│   ├── Stock/          StockMatcher: yalnızca stock_code
│   ├── Idempotency/    SubmissionStore (SQLite): external_id rezervasyonu, istek JSON'u, durum, audit_log
│   ├── Processing/     InvoiceProcessor: New / Revise akışı
│   └── Config/         EnvFile, IntegrationOptions
├── Wolvox.Invoice.Adapters.Wolvox/    Firebird adaptörü (FirebirdClient 10.x, WIN1254)
│   ├── WolvoxReadOnlyDb                 tüm okumalar READ ONLY transaction
│   ├── FirebirdLookups                  CARI/STOK aramaları (ICustomerLookup, IStockLookup)
│   └── Write/
│       ├── InvoicePlanBuilder           saf fonksiyon: istek + hesap + ana veri → tablo/kolon/değer planı
│       ├── WolvoxWriteContextReader     AYAR, FATURAFISSAYAC, DOVIZ_HAREKET, CARI/STOK detayları (read only)
│       ├── InvoiceWriteService          plan kurma + yazma + geri okuma (CLI ve API ortak tek yol)
│       ├── WolvoxPlanExecutor           tek WRITE transaction, GEN_ID, parametreli INSERT
│       ├── WriteGuard                   yazma izin kontrolleri
│       ├── DefaultValueProfile          WOLVOX'un açık 0/'' yazdığı kolonlar (config/)
│       ├── GoldenInvoiceReader, PlanComparer   referans fatura ↔ plan karşılaştırması
│       └── EInvoiceTypeCheck            cari e-belge türü x GİB listesi (EFATURA_FIRMA) x sayaç tutarlılığı
├── Wolvox.Invoice.Api/                ASP.NET Core minimal API v1 + Windows servisi + dosya logu
└── Wolvox.Invoice.Cli/                geliştirme/doğrulama araçları (docs/development.md)
tests/Wolvox.Invoice.Tests/            xUnit
scripts/discovery, scripts/diff        salt okunur keşif ve snapshot diff (PowerShell + isql)
scripts/deploy                         paketleme ve Windows servisi kurulum betikleri
scripts/api                            API duman testi
config/wolvox-default-zeros.json       varsayılan 0/'' profili
```

## İstek akışı

```
Kaynak sistem ──POST /api/v1/invoices──▶ InvoiceProcessor
   1 doğrulama (JSON + iş kuralları)          → 400/422
   2 external_id rezervasyonu (SQLite)        → aynı içerik: replayed · farklı içerik: 409
   3 cari eşleştirme (read only)              → CUSTOMER_* (422)
   4 stok eşleştirme (read only)              → STOCK_NOT_FOUND (422)
   5 tutar hesabı + kaynak toplam karşılaştırması (kuruş düzeyinde) → TOTAL_MISMATCH (422)
   6 cari kartında iskonto varsa zorunlu onay
   ▶ APPROVAL_REQUIRED (AUTO_INVOICE=false)

Onay ──POST /api/v1/invoices/{id}/approve──▶
   güncel ana veriyle yeniden doğrulama (7 gün sınırı onay gününe göre)
   → e-belge türü kontrolü → DOCUMENT_TYPE_MISMATCH (kayıt onay bekler)
   → plan kurma (InvoiceWriteService; fatura zamanı = invoice_date + onay saati, kur o ana göre)
   ├─ DRY_RUN veya izin yok  → yalnızca plan döner, kayıt onay bekler
   └─ izin var + WriteGuard  → SENDING_TO_WOLVOX → tek transaction yazım → CREATED
                                → geri okuma + PlanComparer (verification.clean)
```

Durumlar: `RECEIVED → VALIDATING → CUSTOMER_CHECK → STOCK_CHECK → READY → APPROVAL_REQUIRED → APPROVED → SENDING_TO_WOLVOX → CREATED` (+ `FAILED`, `CANCELLED`; `E_INVOICE_PENDING` / `COMPLETED` e-belge takibi için ayrıldı, henüz kullanılmıyor).

Revizyon (`PUT`) ve iptal yalnızca WOLVOX'a yazılmamış kayıtlarda. `retry` yalnızca `FAILED` ve yazılmamış kayıtlarda. Ayrıntılar: `docs/api.md`.

## Güvenlik katmanları (yazma)

1. **Varsayılanlar kapalı:** `AUTO_INVOICE=false`, `DRY_RUN=true`, `ALLOW_DIRECT_DB_WRITE=false`.
2. **WriteGuard:** izinler açık **ve** hedef DB = `WOLVOX_WRITE_ALLOWED_DB` **ve** hedef ≠ production (`WOLVOX_HOST`+`WOLVOX_DATABASE`). Production şu an koşulsuz reddedilir.
3. **Onay:** API'de `approve`, CLI'de `--confirm <external_id>`.
4. **Tek transaction:** hata → ROLLBACK (generator değerleri boşta kalabilir).
5. **Tanımlayıcı doğrulama:** tablo/kolon/generator adları `^[A-Z0-9_]+$` ve `RDB$GENERATORS`; değerler parametreli.
6. **Geri okuma doğrulaması:** yazılan kayıtlar planla karşılaştırılır; geri okuma hatası commit edilmiş yazımı "başarısız" göstermez.
7. **Okumalar:** her zaman READ ONLY transaction (`MON$TRANSACTIONS.MON$READ_ONLY=1` ile doğrulandı).
8. **Çift fatura:** external_id + istek hash'i SQLite'ta; aynı istek ikinci faturayı oluşturmaz. WOLVOX'ta fatura kalıcı silinebildiği için esas kaynak SQLite deposudur.
9. **Gizli bilgiler:** yalnızca `.env` (git dışı, sunucuda ACL). Loglarda şifre/anahtar/bağlantı dizesi yok.

## Tutar ve yazma kuralları (özet)

Ayrıntı ve kanıtlar `docs/wolvox-invoice-write-model.md` içinde; en önemlileri:
- TL tutarlar satırda **yuvarlanmaz**. KDV oran bazında ve genel toplam `AYAR.PARA_HASSASIYETI` (4) haneye yuvarlanır. Kaynak toplamıyla kuruş düzeyinde karşılaştırılır.
- Bir satış faturası 6 tabloya INSERT eder: `FATURA`, `FATURAHR`, `FATURA_KDV` (oran başına), `FATURA_KUR`, `STOKHR` (satır başına), `CARIHR`. Kapalı fatura ek olarak `CARIHR` tahsilat (`FTK_`) + `KASAHR` yazar.
- Satır iskontosu = hareket iskontosu 1; fatura yüzde iskontosu = cari iskontosu alanları (ikisi birlikte doğrulanmadı → reddedilir).
- Döviz: varsayılan cari kartına göre ($), `DOVIZ_HAREKET`'teki son kur. Dövizsiz faturada döviz alanları yazılmaz, başlık döviz toplamları 0.
- Trigger'ların doldurduğu kolonlar (`STOKHR.*_M`, `CARIHR.*2`) planda yok.

## Veritabanı

- Firebird 2.5.6, ODS 11.2, WIN1254, 421 tablo, **FK yok**, 165 generator, 73 procedure. Aktif dönem DB'si şirket/yıl bazında ayrı dosya.
- Şema: `docs/wolvox-schema.md`. Ham çıktılar: `docs/schema/`.
- Web Entegrasyon trigger'ları (`WEBENTTRG_*`) yazımlarda da çalışır (`WEBENT_LOG_TABLE`); WOLVOX → web yönünde senkron, web → WOLVOX fatura kanalı değil.
