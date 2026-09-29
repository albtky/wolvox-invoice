# WOLVOX 9 OTOMATİK FATURA ENTEGRASYON SKILL

## Amaç

Bu skill'in amacı AKINSOFT WOLVOX 9 ERP ile harici uygulamalar, web servisleri, sipariş sistemleri, destek uygulamaları, e-ticaret sistemleri veya özel yazılımlar arasında güvenli bir entegrasyon geliştirerek otomatik veya yarı otomatik fatura oluşturulmasını sağlamaktır.

Ana hedef:

```text
Kaynak Sistem
     ↓
Prodos Invoice Integration Service
     ↓
Veri Doğrulama
     ↓
Cari / Stok Kontrolü
     ↓
WOLVOX 9
     ↓
Fatura
     ↓
e-Fatura / e-Arşiv süreci
```

Sistem mümkün olduğunca modüler, loglanabilir, geri alınabilir ve insan kontrolüne açık tasarlanmalıdır.

## Temel kurallar

- Önce mevcut sistemi analiz et.
- WOLVOX sürümünü, veritabanı tipini, şirket/dönem yapısını, e-Fatura altyapısını ve mevcut entegrasyon seçeneklerini tespit et.
- Resmi API / SDK / Web Service / Web Entegrasyon yöntemleri varsa doğrudan veritabanı yazımından önce bunları tercih et.
- Bilinmeyen tablo, kolon, trigger, generator, sequence, API veya servis adlarını uydurma.
- Gerçek sistemde ilk aşamada yalnızca read-only discovery yap.
- Production üzerinde doğrudan INSERT/UPDATE/DELETE yapmadan önce şema, ilişkiler, triggerlar, generator/sequence yapısı ve manuel fatura sonrası değişen tablolar doğrulanmalıdır.
- Fatura oluşturma süreci idempotent olmalı; aynı external_id ikinci faturayı oluşturmamalıdır.
- Para hesaplarında float/double yerine decimal/numeric veya integer kuruş mantığı kullanılmalıdır.
- WOLVOX'a aktarılmadan önce cari, stok, KDV, iskonto ve toplam tutar doğrulanmalıdır.
- İlk kurulumda AUTO_INVOICE=false olmalıdır.
- Gerçek otomatik fatura yalnızca test ve onay sürecinden sonra açılmalıdır.

## Entegrasyon öncelik sırası

1. AKINSOFT resmi API / SDK
2. AKINSOFT Web Service
3. WOLVOX Web Entegrasyon
4. WOLVOX destekli veri aktarım yöntemleri
5. Yerel connector/service
6. Kontrollü veritabanı entegrasyonu

## Önerilen mimari

```text
Source Adapter
    ↓
Normalized Invoice Model
    ↓
Validation
    ↓
Customer / Stock Matching
    ↓
Approval
    ↓
Wolvox Adapter
    ↓
WOLVOX
```

Kaynak sistemler WOLVOX veritabanı detaylarını bilmemelidir.

## Normalized Invoice Model

```json
{
  "external_id": "ORDER-12345",
  "customer": {
    "code": "",
    "name": "",
    "tax_number": "",
    "tc_number": "",
    "tax_office": "",
    "email": "",
    "phone": "",
    "address": ""
  },
  "invoice": {
    "type": "SALE",
    "scenario": "",
    "currency": "TRY",
    "description": "",
    "invoice_date": ""
  },
  "items": [
    {
      "stock_code": "",
      "description": "",
      "quantity": 1,
      "unit": "ADET",
      "unit_price": 0,
      "vat_rate": 20,
      "discount_rate": 0
    }
  ]
}
```

## Durum makinesi

```text
RECEIVED
VALIDATING
CUSTOMER_CHECK
STOCK_CHECK
READY
APPROVAL_REQUIRED
APPROVED
SENDING_TO_WOLVOX
CREATED
E_INVOICE_PENDING
COMPLETED
FAILED
```

## Cari eşleştirme

Öncelik:

1. VKN
2. TCKN
3. Cari kodu
4. Doğrulanmış mapping

Sadece isim benzerliğine göre otomatik cari eşleştirme yapma.

## Stok eşleştirme

Anahtar mümkün olduğunca stock_code olmalıdır.

Stok bulunamazsa:

```text
STOCK_NOT_FOUND
```

döndür ve faturayı oluşturma.

## Duplicate koruması

Her kaynak kayıt benzersiz bir external_id taşımalıdır.

Örnek:

```text
PRODOS-WEB-928392
```

external_id daha önce işlendi ise:

```text
DUPLICATE_REQUEST
```

döndür ve ikinci fatura oluşturma.

## Tutar doğrulama

Fatura aktarılmadan önce:

- miktar × fiyat
- iskonto
- ara toplam
- KDV
- genel toplam

yeniden hesaplanmalıdır.

Kaynak toplamıyla uyuşmuyorsa:

```text
TOTAL_MISMATCH
```

ile işlemi durdur.

## Production koruması

Varsayılan:

```env
APP_MODE=discovery
AUTO_INVOICE=false
ALLOW_DIRECT_DB_WRITE=false
```

Production üzerinde veri değişikliği yapmadan önce backup ve rollback planı doğrulanmalıdır.

## Veritabanı keşfi

Doğrudan DB entegrasyonu gerekiyorsa önce:

- tables
- views
- stored procedures
- triggers
- generators/sequences
- foreign keys
- indexes

analiz edilmelidir.

Manuel test faturası öncesi/sonrası snapshot alınmalı ve DB diff yapılmalıdır.

Örnek test:

```text
Cari: TEST CARI
Stok: TEST-STOK
Adet: 1
Birim Fiyat: 100 TL
KDV: %20
```

Sonuçlar:

```text
docs/wolvox-invoice-db-diff.md
```

dosyasına yazılmalıdır.

## Loglama

Loglarda:

- timestamp
- request_id
- external_id
- customer_code
- invoice_id
- invoice_number
- step
- status
- duration
- error_code

tutulabilir.

Ancak:

- DB_PASSWORD
- API_KEY
- TOKEN
- SMTP_PASSWORD
- entegratör şifresi

asla loglanmamalıdır.

## Gerekli API endpointleri

Gerekirse:

```text
POST /api/invoices
GET /api/invoices/{id}
GET /api/invoices/{id}/status
POST /api/invoices/{id}/approve
POST /api/invoices/{id}/retry
GET /api/customers/search
GET /api/stocks/search
GET /api/health
```

oluştur.

## Testler

En az:

- cari bulundu / bulunamadı
- duplicate cari
- stok bulundu / bulunamadı
- tek satır / çok satır
- iskonto
- %1 / %10 / %20 KDV
- KDV'siz
- duplicate external_id
- yanlış toplam
- DB unavailable
- WOLVOX unavailable

test edilmelidir.

## İlk çalıştırma

İlk görevde:

1. Repository'yi incele.
2. CLAUDE.md dosyasını oku.
3. Bu SKILL.md dosyasını uygula.
4. Mevcut bağlantı ve config dosyalarını incele.
5. İlk aşamada yalnızca discovery/read-only çalış.
6. `docs/wolvox-discovery.md` oluştur.
7. En güvenli entegrasyon yöntemini öner.
8. Doğrulanmamış production write kodu yazma.

## Tamamlanma kriteri

Production-ready kabul etmek için:

- Cari eşleşmesi doğrulandı
- Stok eşleşmesi doğrulandı
- KDV hesapları doğrulandı
- İskonto doğrulandı
- Genel toplam doğrulandı
- Duplicate engelleme çalışıyor
- Audit log çalışıyor
- Retry mekanizması var
- Manuel ve otomatik test faturaları karşılaştırıldı
- Veritabanı tutarlılığı doğrulandı
- e-Fatura/e-Arşiv süreci doğrulandı
- Backup ve rollback planı mevcut
