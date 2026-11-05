# Sipariş ve Teklif modülü (2026-11-05)

Kolay Fatura → **Teklifler** ve **Siparişler** (sol menü, "Stok listesi"nin altında; `#teklifler`, `#siparisler`). Cari + stok kartlarıyla belge hazırlanır, durumu izlenir, tekliften siparişe çevrilir, ikisi de **faturaya aktarılır**. Her iki şirkette (001/007) çalışır (belgeler şirket başına `submissions.db`).

**WOLVOX'a hiçbir şey yazılmaz.** Belgeler Kolay Fatura'nın kendi deposundadır (Periyodik faturalar gibi); cari ve stok yalnızca salt okunur doğrulanır. WOLVOX'un kendi sipariş / teklif tablolarına yazım ayrı bir iş olurdu ve referans karşılaştırması gerektirirdi (yapılmadı).

## Akış
- **Belge:** cari (arama: ad/kod/VKN), tarih, teklifte geçerlilik tarihi (varsayılan +30 gün), para birimi (TL/USD), not, ürün satırları (barkod okut / stok kodu / ürün adı ile ara). Ürün eklenince **WOLVOX satış fiyatı 1** (KDV hariç) belge para birimindeyse otomatik gelir, değilse ya da yoksa elle girilir (satırda ipucu). Satır: adet, birim fiyat (KDV hariç/dahil), KDV, isteğe bağlı ürün adı; ara toplam / KDV / genel toplam **bilgi amaçlıdır** (faturada WOLVOX hesabı geçerlidir).
- **Numara:** `TKL-<yıl>-0001`, `SIP-<yıl>-0001` (tür + yıl bazlı sayaç, depo verir).
- **Durum:** teklif Taslak → Gönderildi → Onaylandı / Reddedildi (elle); Siparişe çevrildi, Faturalandı (otomatik). Sipariş Açık ↔ İptal; Faturalandı (otomatik). Faturalanmış / siparişe çevrilmiş / reddedilmiş / iptal belge düzenlenemez. Geçerlilik tarihi geçmiş taslak/gönderilmiş teklif listede "Süresi doldu".
- **Siparişe çevir (teklif):** aynı cari ve satırlarla yeni açık sipariş (not: "Teklif TKL-…"); teklif "Siparişe çevrildi" olur, siparişe bağlanır.
- **Faturaya aktar:** mevcut fatura sihirbazını doldurur (Periyodik "Fatura hazırla" ile aynı yol: cari + satırlar + para birimi + not "Teklif/Sipariş <no>"); kayıtsız değişiklik önce kaydedilir. Fatura **mevcut onaylı akıştan** kesilir (WriteGuard, DRY_RUN, kur denetimi…). `WebInvoiceDraft.SourceDocumentId`: sunucu WOLVOX'a yazmadan önce belgenin hâlâ faturalanabilir olduğunu denetler (`DOCUMENT_STALE`), fatura WOLVOX'a yazılınca belgeyi **Faturalandı** yapar ve fatura numarasını kaydeder; prova modunda belge değişmez. Aynı belge iki kez faturalanamaz; fatura kesilmiş ama belge işaretlenememişse uyarı verilir (yeniden fatura kesmeyin).
- **Yazdır / PDF:** belge yazdırma görünümü (şirket adı, cari, tarih, satırlar, toplamlar, not); tarayıcının yazdırma penceresinden "PDF olarak kaydet" seçilebilir.

## Kod
- `Core/Idempotency/SubmissionStore.Documents.cs` (`documents`, `document_counters`), `Api/Web/DocumentService.cs` (+ `DocumentTotals`); `WebInvoiceService` (`SourceDocumentId`). Servis hem `WebSetup` hem `CompanyRuntime`'a kayıtlı.
- Uçlar `GET /documents?type=&status=&q=`, `GET /documents/{id}`, `POST /documents` (oluştur/güncelle, 32 hex istemci kimliği), `POST /documents/{id}/status`, `POST /documents/{id}/to-order` (web + PHP geçidi + `api.php`).
- Arayüz: `index.html` `dc-view` / `#dc-print`, `app.js` "Teklifler / Siparişler" bölümü. Test: `tests/Wolvox.Invoice.Tests/DocumentTests.cs`.

## Üretim modülüyle ilişki (`docs/production-module.md`)
Üretim talebinin teklifi bu modülün teklif belgesidir (belge kimliği = talep kimliği); kabul edilince mevcut `ToOrder` ile sipariş açılır. İş emrine bağlı sipariş için: **sevkiyat kaydı girilmeden faturalanamaz** (`CheckForInvoice`), **iş emri iptal edilmeden iptal edilemez** (`SetStatus`); Üretim'den açılmış teklifte ürün / miktar değiştirilirse iş emri açılmaz (`QUOTE_CHANGED`). İş emriyle ilgisi olmayan belgeler eskisi gibi çalışır (testli).

## Doğrulama durumu
Arayüz sahte API ile uçtan uca denendi (oluştur, cari/ürün seç, otomatik fiyat, toplamlar, kaydet, durum, yazdır, faturaya aktar → sihirbaz dolar + banner, siparişe çevir). .NET kodu 2026-11-05'te bulutta derlendi, testleri geçti. Gerçek ortamda ilk "Faturaya aktar → Faturayı kes" döngüsünde belgenin Faturalandı olduğu birlikte kontrol edilmeli.
