# Üretim modülü (2026-11-05)

Kolay Fatura → **Üretim** (sol menü, "Siparişler"in altında; `#uretim`). Müşteri talebinden kapanışa kadar tüm üretim işi tek yerde: talep → teknik inceleme → maliyet + teklif → sipariş + iş emri → malzeme / satın alma / kabul → üretim → kalite → sevkiyat onayı → sevkiyat → fatura ve tahsilat → kapanış. **Her iki şirkette (001 / 007) çalışır;** veriler şirket başına `submissions.db` / `submissions-007.db` içindedir (günlük yedeğe zaten dahil).

**WOLVOX'a hiçbir şey yazılmaz.** Stok bakiyesi yalnızca okunur; üretim stok hareketleri Kolay Fatura'nın kendi defterinde, iş emrine bağlı tutulur (aşağıda "Varsayımlar").

## Mevcut yapıdan neler kullanıldı / neler eklendi
| İhtiyaç | Kaynak |
|---|---|
| Müşteri, ürün | `WolvoxDirectory` (aktif cari / stok kartı, salt okunur) |
| Teklif, sipariş, siparişe çevirme | **Teklifler / Siparişler** (`DocumentService`): teklif belgesi = talebin teklifi (belge kimliği = talep kimliği); `ToOrder` aynen kullanılır |
| Stok bakiyesi | `StockCountReader` + `StockCalculator` (salt okunur; seçili depo ya da tüm depolar) |
| Fatura | Mevcut fatura sihirbazı (`SourceDocumentId`); sipariş belgesi faturalanınca **Faturalandı** olur |
| Tahsilat | **Tahsilat** modülünde işlenmiş kayıt (`collection_entries`); Üretim yalnızca iş emrine **bağlar**, tahsilat / fatura kaydı OLUŞTURMAZ |
| İşlem kaydı | `WebUserStore.Audit` (+ Üretim durum geçmişi) |
| **Yoktu → eklendi** | Talep / iş emri / malzeme / satın alma + kabul / üretim defteri / kalite / sevkiyat onayı + sevkiyat / durum geçmişi tabloları (aşağıda). Projede reçete (BOM), WOLVOX iş emri tabloları, üretim stok yazım modeli, satın alma siparişi ve rol sistemi **yok** |

## Veri modeli (şirket başına SQLite; tablolar servis açılırken kendiliğinden oluşur)
`prod_requests` (talep: müşteri, ürün, miktar, teknik inceleme sonucu/notu/kim/ne zaman, **tahmini maliyet (tekliften ayrı)**, teklif kimliği, ret gerekçesi) ·
`prod_work_orders` (iş emri: talep / teklif / sipariş bağlantıları — her biri **UNIQUE**, planlanan tarihler, depo, üretilen, kapanış kim/ne zaman/notu) ·
`prod_materials` (iş emri malzeme listesi: gereken, tüketilen) · `prod_purchases` (satın alma kaydı) · `prod_receipts` (malzeme kabulü; `client_id` UNIQUE) ·
`prod_moves` (**üretim stok defteri**: `RECEIPT`, `RECEIPT_WOLVOX`, `CONSUMPTION`, `OUTPUT`; iş emrine bağlı) · `prod_quality` (ara / final kalite: kim, ne zaman, uygun / uygunsuz miktar, not) ·
`prod_ship_approvals` · `prod_shipments` (paketleme, taşıyıcı) · `prod_collection_links` (tahsilat → iş emri; tahsilat başına tek bağlantı) · `prod_history` (durum geçmişi: kullanıcı, tarih, eski → yeni durum, gerekçe) · `prod_counters`.
Numaralar: `TLP-<yıl>-0001` (talep), `IE-<yıl>-0001` (iş emri); teklif / sipariş `TKL-…` / `SIP-…`.

**Migration:** elle komut yok. `SubmissionStore.InitProduction()` servis açılışında `CREATE TABLE IF NOT EXISTS` ile 12 tabloyu oluşturur (mevcut hiçbir tabloya dokunmaz; yeniden başlatmada zararsız; eski sürüme dönülürse tablolar yok sayılır). Yeni sürümü kurmak yeterlidir (`update-service.ps1`).

## Akış ve durumlar
**Talep:** `NEW` → (teknik inceleme) `REVIEWED` / `NOT_FEASIBLE` → (maliyet) `COSTED` → (teklif) `QUOTED` → (karar) `ACCEPTED` / `REJECTED` → (sipariş + iş emri) `IN_WORK`; `CANCELLED`.
**İş emri:** `OPEN` (planlama) → `IN_PRODUCTION` → `PRODUCED` → `CLOSED`; `CANCELLED` (yalnızca tüketim / üretim kaydı olmayan açık iş emri).
**Aşama göstergesi** (sunucu hesaplar): Planlama → Malzeme eksik → Üretime hazır → Üretimde → Final kalite → Sevkiyat onayı → Sevkiyat → Faturalama → Tahsilat → Kapatılabilir → Kapalı. Her aşamada **sonraki işlem** ve **geçişi engelleyen nedenler** yazılır.

1. **Talep + teknik inceleme:** müşteri ve ürün mevcut kartlardan seçilir; inceleme sonucu (uygun / değil) ve notu talep detayında görünür. Uygun değilse maliyete / teklife geçilmez.
2. **Maliyet + teklif:** tahmini maliyet ayrı alan; teklif fiyatı Teklifler belgesinde. Marj = teklif (KDV hariç) − maliyet (yalnızca TL teklifte). **Teklif reddedilirse** gerekçe kaydedilir; sipariş / iş emri **hem Üretim'den hem Teklifler → "Siparişe çevir"den** açılamaz. Karar Teklifler sayfasında verilse de talep eşitlenir.
3. **Kabul → sipariş + iş emri:** mevcut `ToOrder`; iş emri talep ve teklif başına **tek** (UNIQUE + kilit): tekrar / eşzamanlı çağrı aynı kaydı döner. Teklif satırı talepten sapmışsa (ürün / miktar; fiyat serbest) `QUOTE_CHANGED` ile açılmaz.
4. **Planlama:** ürün, miktar, birim, planlanan tarihler, depo; iş emri bazında **hammadde / sarf malzeme listesi** (reçete yok).
5. **Stok karşılaştırma:** kalem başına gereken / WOLVOX bakiyesi / kullanılabilir / **eksik** / siparişte / kabul edilen. Yeterliyse üretim başlar; eksikse **satın alma kaydı + malzeme kabulü**; kısmi kabul girilir, her kabulden sonra eksik yeniden hesaplanır; **eksik kapanmadan üretime geçilmez** (sunucu başlatırken yeniden doğrular).
6. **Üretim:** fiili tüketim, üretilen miktar, tamamlama; hepsi iş emrine bağlı defter hareketi. Tüketim yalnızca iş emrinin malzeme listesindeki kalemler için ve kullanılabilir stoğu aşmayacak şekilde yazılır; yazılırken bakiye **yeniden doğrulanır** (planlanan miktarın üstündeki fiili tüketim serbest). Üretilen miktar iş emri miktarını aşabilir (fazla üretim; fazlası sevk edilmez). Aynı istemci kimliğiyle tekrar → tek hareket.
7. **Kalite:** ara ve final **ayrı kayıtlar** (kim, ne zaman, uygun / uygunsuz miktar, not). Uygunsuzlukta neden zorunlu. Final kontrol partiler hâlinde girilebilir; onay yalnızca kontrolde **uygun** bulunan miktar kadar verilebilir (kontrol edilmemiş miktar için onay yok). **Uygunsuz miktar sevkiyata kapanır**; yeniden işleme / hurda / iade otomatik başlatılmaz (yalnızca kayıt).
8. **Sevkiyat:** zincir **üretilen ≥ final uygun ≥ onaylı ≥ sevk edilen**; hiçbir halka aşılamaz, toplam onay ayrıca **iş emri / sipariş miktarını** aşamaz (`OVER_ORDER`). Onay yetkili kullanıcıdadır. Paketleme + taşıyıcı + not sevkiyat kaydında.
9. **Fatura / tahsilat:** sipariş, iş emrinde **sevkiyat kaydı yokken faturalanamaz** (kapı `DocumentService.CheckForInvoice`; Siparişler sayfasından da geçerli). Fatura mevcut sihirbazdan kesilir; kısmi sevkiyatta sihirbaz **sevk edilen miktarla** dolar (sipariş tek faturayla kapanır: son sevkiyattan sonra faturalayın). Aynı sipariş ikinci kez faturalanamaz. Tahsilat, Tahsilat modülünde işlenmiş (aynı müşteri, silinmemiş) kayıt olarak iş emrine bağlanır; kayıt başına tek bağlantı. Durum: Tahsilat yok / Kısmi / Tam (fatura yoksa "Fatura yok"); USD siparişte yalnızca `$` tahsilatların döviz tutarı sayılır.
10. **Kapanış** ayrı ve **yetkili** bir işlemdir: iş emri `PRODUCED` + en az bir sevkiyat + sipariş faturalı. Tahsilat tam değilse yetkili kullanıcı onay kutusu + gerekçe ile kapatır (kayda "tahsilat tamamlanmadan kapatıldı" düşer). Tekrar çağrı değişiklik yapmaz.
Ek tutarlılık kuralları: etkin iş emrine bağlı sipariş **Siparişler sayfasından iptal edilemez** (önce iş emri iptal); Teklifler'den siparişe çevrilmiş teklifin talebi iptal edilemez; üretim aşamasındaki iş emri iptal edilemez.

## Yetki (sunucuda zorunlu)
Uygulamada rol sistemi yoktur. `.env` **`PRODUCTION_ADMINS`** (virgülle kullanıcı adları; büyük / küçük harf duyarsız; PHP geçidinin `php:` öneki atılır) **sevkiyat onayı** ve **işi kapatma** için gereklidir; liste boşsa kimse yetkili değildir. Diğer adımları oturum açmış her kullanıcı yapar. Yetkisiz istek ekran bypass edilse bile `NOT_AUTHORIZED` döner.
**İki şirkette:** 001 (varsayılan) `PRODUCTION_ADMINS` (öneksiz) okur. 007: `COMPANY_007_PRODUCTION_ADMINS` verilmişse onu, verilmemişse 001'in değerini miras alır (kodda ve testte doğrulandı).

## Uçlar (web `/web/api`, PHP `api.php?r=`, geçit `/gateway/v1`; hepsi aynı servisi çağırır)
`GET /production/requests[?status=&q=]` · `GET /production/requests/{id}` · `POST /production/requests` (oluştur / güncelle; 32 hex istemci kimliği) · `POST /production/requests/{id}/{review|cost|quote|decision|start-order|cancel}` ·
`GET /production/work-orders[?status=&q=]` · `GET /production/work-orders/{id}` · `POST /production/work-orders/{id}/{plan|start|purchase|receipt|consume|output|complete|quality|approve-shipment|ship|link-collection|close|cancel}`.
Stok hareketi yazan eylemler (`purchase`, `receipt`, `consume`, `output`, `quality`, `approve-shipment`, `ship`) **istemci kimliği** ister; aynı kimlikle tekrar = aynı sonuç (çoğaltmaz). Birden çok tablo değişen işlemler **tek SQLite işleminde** (kilit + işlem) yapılır; koşullu `UPDATE … WHERE status IN (…)` ile yarışan istek ikinci geçişi yapamaz.
**.NET'e yeni servis eklenirse hem `WebSetup.cs` hem `CompanyRuntime.cs`'e kaydedilir** (yalnızca birine eklenirse minimal API parametre çıkarımı hata verir). `ProductionService` ikisinde de kayıtlı; gerçek uygulamada iki şirketle ve PHP üzerinden denendi.

## Varsayımlar ve açık kararlar (kullanıcı onayı bekleyen)
- **Reçete yok** → iş emri bazında malzeme listesi. Reçete gelirse liste ondan türetilebilir.
- **WOLVOX'a stok yazılmaz** (üretim için referans kayıt / `compare-golden` yok; doğrulanmamış yazım modeli uydurulmaz). Kullanılabilir = WOLVOX bakiyesi + üretim defteri net − **diğer `IN_PRODUCTION` iş emirlerinin rezervi** (açık iş emri rezerve etmez). Defter depo bağımsızdır, seçilen deponun bakiyesine eklenir. Malzeme alışı WOLVOX'a **alış faturasıyla** girilecekse kabulde "WOLVOX alışıyla" işaretlenir (`RECEIPT_WOLVOX`: bakiyede zaten var, ikinci kez sayılmaz).
- **Satın alma:** projede satın alma siparişi yoktur; Üretim içindeki satın alma kaydı bir **takip kaydıdır** (WOLVOX'a ya da tedarikçiye gitmez). Mal kabulü stok girişi değil defter kaydıdır; WOLVOX alış faturası ayrı akıştır (Gelen Faturalar → Alışa işle).
- **Birim dönüşümü ve maliyet değerleme yok:** malzeme birimi stok kartındaki birimdir; tahmini maliyet tek tutar (TL). Rezervasyon yalnızca üretimdeki iş emirlerinde.
- **AÇIK KARAR – tam tahsilat şartı:** kapanış için tam tahsilat **zorunlu değil**; yetkili onayı + gerekçeyle kısmi / sıfır tahsilatta da kapanır. Tam tahsilat zorunlu olsun denirse `ProductionStage.Close` tek yerde değişir.
- **AÇIK KARAR – yetki kapsamı:** yalnızca sevkiyat onayı ve kapanış yetkilidir. Teknik inceleme, teklif kararı, planlama vb. için ayrı yetki istenirse `RequireAuthorized` ilgili eyleme eklenir.
- Uygunsuz ürün: yalnızca kayıt + sevkiyata kapama (yeniden işleme / hurda / iade akışı yok).
- Fatura miktarı: kısmi sevkiyatta sevk edilen miktarla dolar; sipariş belgesinin kendisi değişmez.

## Test
`ProductionTests` (depo: mükerrer, durum, defter, kalite / sevkiyat zinciri), `ProductionStageTests` (aşama + kapanış), `ProductionServiceTests` (servis uçtan uca, Firebird'siz: tam akış, ret, eksik → kabul → üretim, eşzamanlı çift istek, yetki, kısmi tahsilat, tutarlılık kuralları, `PRODUCTION_ADMINS` iki şirkette). Hepsi `dotnet test` ile; bellek içi SQLite, WOLVOX sahte (`WolvoxDirectory.Prime`, `ProductionService.BalancesAsync` geçersiz kılınır).
Arayüz: `tests/ui-harness` (gerçek uç + gerçek arayüz, yalnızca WOLVOX sahte; Playwright, 65 denetim; bkz. oradaki README).
**Canlıda ilk denemede birlikte bakılacaklar:** gerçek WOLVOX bakiyesiyle eksik / yeterli hesabı (depo seçimi), PHP üzerinden ilk talep → iş emri akışı, "Siparişi faturaya aktar" ile kesilen ilk faturanın belgeyi Faturalandı yapması, Tahsilat modülünden bağlama.
