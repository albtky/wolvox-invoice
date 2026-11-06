# Üretim Yönetim Modülü — uygulama planı (uretim.md şartnamesine göre) — 2026-11-07

Kaynak: `uretim.md` (şartname), Odoo ekran görüntüleri (yalnızca akış referansı; klon yapılmadı), `ÜRETİM 2026 GÜNCEL (1).xlsx` (içe aktarma kaynağı; kopyası üzerinde denendi).

## A) Koddan doğrulanan mimari
- .NET 8 minimal API (`Wolvox.Invoice.Api`), şirket başına SQLite depo (`SubmissionStore`, `submissions.db` / `submissions-007.db`), çok şirketli DI (`CompanyRuntime`; yeni servis **hem `WebSetup.cs` hem `CompanyRuntime.cs`**'e kayıtlı olmalı), PHP geçidi (`/gateway/v1` ↔ `php/kolay-fatura/public/api.php` yol izin listesi), çerçevesiz statik ön yüz (`wwwroot/js/app.js`, `index.html`), PDFsharp-MigraDoc 6.2.4 (MIT; sürüm sabit) + gömülü Noto Sans.
- **Tenant = şirket (001 / 007)**: her şirketin ayrı SQLite dosyası; `X-Company` ile seçilir; iki şirket aynı dosyayı paylaşamaz → tenant izolasyonu yapısal.
- **Rol sistemi yok.** Tek yetki mekanizması `.env PRODUCTION_ADMINS` (kullanıcı adı listesi; 007 `COMPANY_007_PRODUCTION_ADMINS` ya da miras). Şartnamedeki 7 rol bu yüzden iki seviyeye indirgendi: **yetkili** (onay / bekletme / iptal / tamamlama / mamul kabulü / tanımlar / içe aktarma) ve **oturum açmış kullanıcı** (saha olayları).
- WOLVOX'a yazma yolları kapalı listesi (`CLAUDE.md`): üretim ve atölye **hiçbir şey yazmaz**; ERP entegrasyonu P1'e bırakıldı.
- Mevcut **Üretim** modülü (`docs/production-module.md`) talep → teklif → sipariş + iş emri → malzeme/satın alma → kalite → sevkiyat → fatura/tahsilat → kapanış akışını zaten kapsıyor (tablolar `prod_*`).

## B) Yeniden kullanılanlar / eksikler
| Şartname ihtiyacı | Durum |
|---|---|
| Cari / stok / sipariş / fatura / tahsilat bağlantısı | **Var** (Üretim modülü: `WolvoxDirectory`, `DocumentService`, fatura sihirbazı, Tahsilat). Atölye iş emri bunlara henüz bağlı değil (müşteri serbest metin) — Faz 1b |
| Audit log, idempotency, durum geçmişi | **Var, yeniden kullanıldı**: `WebUserStore.Audit`, `prod_history` (`entity = SF_ORDER`), `client_id UNIQUE`, `prod_counters` |
| PDF altyapısı, logo/firma bilgisi | **Var** (MigraDoc, PdfFonts); atölye PDF'i aynı motorla |
| Modül açma/kapama, 423 koruması | **Var**: atölye uçları `/production/shop/*` → `uretim` modülüne bağlı |
| Operasyon rotası, iş merkezi, sağlam/fire, barkodlu saha girişi | **Yoktu → eklendi** (Faz 1–2, aşağıda) |
| Barkodlu A4 iş emri PDF'i | **Yoktu → eklendi** (Code 128, bağımlılıksız PNG) |
| Excel içe aktarma | **Yoktu → eklendi** (önizleme + onaylı yazma) |
| Reçete (BOM), lot / rezervasyon / tüketim, kalite planı, fason, kapasite / Gantt, maliyet, ZPL etiket, kamera ile tarama, dashboard grafikleri, ERP outbox | **Yok** (Faz 4–5 / P1–P2) |

## C) Fazlar ve dosyalar
**Faz 1–2 (bu teslim): atölye çekirdeği** — `uretim` modülünün **Atölye** sekmesi
- Depo: `Core/Idempotency/SubmissionStore.ShopFloor.cs` (tablolar `sf_work_centers`, `sf_op_types`, `sf_orders`, `sf_ops`, `sf_events`, `sf_import_batches`; servis açılırken `CREATE TABLE IF NOT EXISTS`, elle migration yok, eski tablolara dokunulmaz).
- Saf mantık: `Core/Production/Code128.cs` (barkod + PNG), `Core/Production/ShopImport.cs` (Excel çözümleyici).
- Servis / uçlar: `Api/Web/ShopFloorService.cs`, `ShopFloorEndpoints.cs`; PDF: `Api/Print/ShopOrderPrintTemplate.cs`; PHP geçit yolu `api.php`.
- Arayüz: `wwwroot/js/app.js` (Atölye sekmesi: liste, yeni emir + rota, detay, barkod terminali, Excel içe aktarma, tanımlar), `index.html` (sekme).
- Testler: `ShopFloorTests` (32), `tests/real-stack` (gerçek PHP + geçit; +8 denetim).

**Sıradaki (öneri sırası):** 1b) cari / stok kartı eşleme (öneri listesi, kullanıcı onayı) ve Üretim talebi/siparişe bağlama; 2b) iş merkezi bazlı terminal ekranı + kamera taraması; 3) Excel operasyon sütunlarını rota **önerisine** çevirme, geri alma; 4) BOM + lot + tüketim + kalite planı + fason; 5) kapasite / Gantt / maliyet / dashboard; ERP yazma yalnızca referans karşılaştırması + kullanıcı onayıyla.

## Kurallar (kodda uygulanan)
- Kalan = `max(hedef − kabul edilmiş sağlam mamul, 0)`; **operasyon miktarları toplanarak mamul çıkmaz** (altı operasyonda 1'er adet = 1 mamul, birim testte). Kabul toplamı son operasyonun sağlam çıkışını aşamaz. Fire ayrı; oran = fire / işlenen (sıfıra bölme korumalı).
- Operasyon miktarı bir önceki operasyonun sağlam toplamını aşamaz; ilk operasyonda hedefin %`SHOPFLOOR_OVER_PCT` (varsayılan 20) fazlasına izin var (fire için). Önceki operasyonda sağlam adet yokken sonraki başlatılamaz. Tam sayı birimde (ADET…) kesirli miktar reddedilir.
- Her saha olayı `client_id UNIQUE`: aynı okutma / HTTP tekrarı tek hareket (`replayed`). Duraklatma ve fire için neden zorunlu. Beklemedeki / taslak / tamamlanmış emre saha işlemi yok; başka emrin operasyonu kullanılamaz.
- Barkod = opak numara (`UE-2026-0001`, operasyon `UE-2026-0001/20`); kişisel veri / fiyat yok; çözümleme oturum + şirket sınırı içinde.
- İçe aktarma: sunucu her zaman yeniden çözümler; çözümlenemeyen miktar / tarih **boş** kalır (satır "inceleme", içe alınmaz); cari adı serbest metin (otomatik cari bağlama yok); `HAM-2025-007-01` → üst iş emri yalnızca **öneri**; mükerrer = `legacy_key (sayfa|iş emri no)` UNIQUE; operasyon sütunlarındaki dolu hücreler yalnızca açıklamaya işaret olarak yazılır (boş hücre "gerçekleşti" değildir).

## Bilinen eksikler / açık kararlar
1. Rol modeli yok (iki seviye). Ayrı operatör / planlayıcı / kalite rolleri istenirse rol tablosu gerekir.
2. Fazla üretim yüzdesi varsayılanı (20) ve "önceki operasyonda en az bir sağlam adet" başlatma kuralı varsayımdır; işletme onayı bekler.
3. Excel gerçek dosyası: 3 sayfa çözümlendi (2014: 55 satır; 2026: 110; ISISO: 59 — 36'sında miktar boş → inceleme). Önizlemede cari eşleme önerisi henüz arayüzde yok (normalize anahtar üretiliyor).
4. Mobil / dokunmatik terminal için ayrı sadeleştirilmiş ekran ve kamera taraması yok (klavye emülasyonlu okuyucu çalışır). Çevrimdışı destek yok (şartname dışı).
5. ZPL / bitmiş ürün etiketi, teknik resim eki (dosya depolama), yan ürünler yok.
