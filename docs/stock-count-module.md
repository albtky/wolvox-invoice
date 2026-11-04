# Stok Sayım Modülü — Tasarım Taslağı

Durum: **taslak (2026-10-22), kod yok.** Bu dosya dikte edilen isteğin temize çekilmiş hâli ve önerilen tasarımdır. WOLVOX'a yazım henüz hiçbir yerde doğrulanmadı; aşağıdaki "Doğrulanacaklar" bitmeden yazma kodu yazılmaz.

## 1. İstek (temize çekilmiş)

Gelen fatura işleme modülüne benzer yeni bir modül (Kolay Fatura'da yeni sayfa) geliştirilecek. Amaç stok sayımını kolaylaştırmak:

1. Kullanıcı ürünü **barkod okutarak** (el terminali, USB okuyucu ya da telefon kamerası) bulur.
2. Ürün **stokta yoksa** aynı ekrandan **stok kartı açılır** (mevcut "Stok ekle" akışı kullanılır; barkod hazır gelir).
3. Kullanıcı sayılan **adedi girer**.
4. Sayım sonucu **AKINSOFT WOLVOX stoğuna işlenir** (sayım farkı stok hareketi olarak).
5. İş akışı: önce sayım listesi toplanır ve gözden geçirilir, sonra kullanıcı onayıyla WOLVOX'a işlenir (fatura akışındaki "önizle → onayla" mantığı).

## 2. Akış

```
Sayım oturumu aç (şirket, depo, tarih, açıklama)
  └─ Barkod okut ─► STOK_BARKOD / STOK.BARKODU ile eşle
        ├─ bulundu  ─► ad + sistem bakiyesi göster ─► adet gir ─► satıra ekle
        └─ bulunamadı ─► "Stok kartı aç" (barkod dolu) ─► adet gir ─► satıra ekle
  └─ Liste: barkod · stok · sistem bakiyesi · sayılan · fark   (aynı barkod tekrar okutulursa adet toplanır / düzeltilir)
  └─ Önizle (DRY_RUN planı: hangi stokta kaç fark hareketi) ─► Onayla ─► WOLVOX'a işle
```

Ürün kuralları:
- Aynı barkod aynı oturumda iki satır olmaz; tekrar okutma +1 ya da adet güncelleme (kullanıcı ayarı).
- Sayılmayan stoklara dokunulmaz (kısmi sayım). "Sayılmayanları sıfırla" ayrı, açık onaylı bir seçenek; varsayılan kapalı.
- Barkod eşleşmesi kesin eşleşmedir (ad ile otomatik seçim yok; fatura modülündeki kural).
- Oturum taslağı sunucuda saklanır (telefon/terminal kapansa kaybolmaz); onaylanınca kilitlenir, aynı oturum iki kez işlenemez (idempotency).

## 3. WOLVOX şeması (docs/schema/wolvox-schema-raw.txt'ten, yalnızca şema; davranış doğrulanmadı)

| Tablo | Not |
|---|---|
| `STOKDEPO_SAYIM` | Ham sayım satırı: `BLSTKODU`, `MIKTARI`, `BIRIMI`, `DEPO_ADI`, `TARIHI`, `DURUMU`, `BLSAYIMKODU`, `SERINO`, `SOURCE_APP` |
| `STOK_SAYIM_SONUC` | Sayım sonuç fişi (üst): `DEPO_ADI`, `ISLEM_TARIHI`, `ACIKLAMA`, `TOPLAM_TUTAR`, `MALIYET_TIPI`, `GM_ENTEGRASYON`… |
| `STOK_SAYIM_SONUC_DT` | Sonuç satırı: `BLMASKODU` (üst), `BLSTKODU`, `MIKTARI_ENV` (envanter), `MIKTARI_SAYIM`, `MIKTARI_FARK`, `BIRIM_FIYATI`, `TOPLAM_TUTAR` |
| `STOKHR` | Stok hareketi; `BLSAYIMKODU` sayım bağlantısı, `DEVIR` bayrağı, `EVRAK_NO`, `DEPO_ADI`, `SOURCE_APP` |
| `STOK_BARKOD` | Ek barkodlar (`BARKODU`, `BIRIMI`); ana barkod `STOK.BARKODU` |

Mevcut yeniden kullanım: stok kartı yazımı `CardWriteService` (+ `WOLVOX_ALLOW_CARD_WRITE`), yazım koruması `WriteGuard`, onay akışı `InvoiceApiService`/`WebInvoiceService` kalıbı, çok şirketli çalışma (`X-Company`, şirket başına depo).

## 4. Doğrulanacaklar (kod yazılmadan ÖNCE, salt okunur)

WOLVOX sayımı nasıl kaydediyor? Referans olarak kullanıcının WOLVOX'ta yapacağı **küçük bir deneme sayımı** (WEB test DB'de) ya da 001/007'deki mevcut sayım kayıtları (`STOK_SAYIM_SONUC` doluysa) okunur:

1. Sayım sonucu hangi tablolara ne yazıyor (`STOK_SAYIM_SONUC` + `_DT` + `STOKHR` + `STOKDEPO_SAYIM`)? `compare-golden` yöntemiyle alan alan çıkarılır.
2. Fark hareketi `STOKHR`'de nasıl görünüyor (`TUTAR_TURU`, giriş/çıkış alanları `KPB_GMIK`/`KPB_CMIK`, `EVRAK_NO`, `BLSAYIMKODU`, `DEVIR`)?
3. Birim fiyatı/maliyet (`MALIYET_TIPI`, `BIRIM_FIYATI`) hangi kurala göre dolduruluyor; `STOK` bakiye alanları tetikleyiciyle mi güncelleniyor?
4. Depo kavramı: `DEPO_ADI` şirket başına hangi değerler (001/007)?
5. Seri numaralı / varyantlı / birim çevirmeli stoklar (ilk sürümde açık hata ile reddedilir).

Doğrulanamayan durum **açık hatayla durur**; şema adı uydurulmaz (proje kuralı).

## 5. Güvenlik ve yazma

- Yazma yolu: yalnızca sunucudaki API servisi, `WriteGuard` arkasında; yeni bayrak **`WOLVOX_ALLOW_STOCKCOUNT_WRITE`** (varsayılan false). Production'a Claude yazmaz; ilk deneme WEB test DB'de, kullanıcı yedeği + onayıyla.
- Kart açma mevcut `WOLVOX_ALLOW_CARD_WRITE` bayrağına tabidir.
- Sayım fişi geri alınamaz hareket üretir → önizleme zorunlu, onay sayfa içinde (gömülü tarayıcıda `confirm()` yok).
- Kullanıcı/zaman/oturum kimliği `web_audit`'e yazılır.

## 6. Önerilen aşamalar

1. **Keşif** (salt okunur): §4'teki sorular, referans sayımla `docs/wolvox-invoice-write-model.md` §17 olarak yazılır.
2. **Sayım oturumu + barkod okutma** (WOLVOX'a yazmadan): oturum deposu (`submissions.db`), barkod arama uçları, fark önizlemesi, telefon dostu ekran (kamera barkodu: tarayıcı `BarcodeDetector`, yoksa USB/terminal okuyucu klavye girişi).
3. **Stok kartı aç entegrasyonu** (mevcut Stok ekle'yi barkodla aç).
4. **WOLVOX'a işleme**: plan + `compare-golden` doğrulaması + `WriteGuard` + test DB provası.
5. Canlı: 001/007'de küçük bir depo/rafla ilk sayım birlikte incelenir.

## 8. Keşif bulguları — 001 (salt okunur, 2026-10-23; `scripts/discovery/stock-count*.sql`)

- **Depolar (`DEPO`):** PRODOSMAGAZA, ".", SOYDAN, CARSIYAPI, BELSA. `AYAR.DEPO_KULLAN=1`, `DEPO_BAZINDA_STOK_LIMITI=1`. 001'de STOKHR hareketi yalnızca PRODOSMAGAZA (26336), SOYDAN (12), YASAR (2) için var; CARSIYAPI/BELSA hareketi yok (007'de bakılacak).
- **Kayıt:** 36 sayım fişi (`STOK_SAYIM_SONUC`), 6474 satır (`_DT`), 6473 sayımlı `STOKHR`; `STOKDEPO_SAYIM` **boş (kullanılmıyor)**. Fiş başlığı: `ACIKLAMA='Sayım Düzenleme'`, `DEPO_ADI`, `ISLEM_TARIHI`, `MALIYET_TIPI` (1/6/7), `HESAP` ('$'/'TL'), `TOPLAM_TUTAR`, `KAYDEDEN`; `GM_ENTEGRASYON`/`SUBE_KODU` boş.
- **Satır (`_DT`):** `MIKTARI_ENV` = sistem bakiyesi (artı satırlarda null), `MIKTARI_SAYIM` (sayılmayan satırlarda null = 0), `MIKTARI_FARK` = sayılan − sistem; `BIRIM_FIYATI` ve `TOPLAM_TUTAR` (= fark × birim fiyat, eksi fark eksi tutar) fişte tutulur, bazı satırlarda null (maliyeti yok).
- **Stok hareketi (`STOKHR`):** satır başına 1 hareket; `BLSAYIMKODU` = fiş `BLKODU`; `EVRAK_NO` = `SH`+5 hane (`FATURAFISSAYAC` BLKODU 13, SAYACKODU `WOLVOX_SH`, açıklama "Stok Hareket Evrak No Sayacı", 001); `ACIKLAMA='Stok Sayımı ve Düzenleme'`; artı fark: `TUTAR_TURU=1`, `KPB_GMIK`=miktar; eksi fark: `TUTAR_TURU=0`, `KPB_CMIK`=miktar; `MIKTARI` her zaman pozitif; **tüm tutar/fiyat alanları 0** (sayım maliyeti yalnızca fişte); `DEVIR=0`, `IADE=0`, `DEPO_ADI` = fişin deposu.
- **Bakiye:** `STOK`'ta bakiye kolonu yok; bakiye `STOKHR` toplamından (`KPB_GMIK` − `KPB_CMIK`, depo bazında) gelir. Örnek stok 11294: üç sayım girişi (10+5+10) = 25.
- **Fiyat gözlemleri (001):** `MALIYET_TIPI` 7 (32 fiş, en yaygın) fiyatı son alış/hareket fiyatlarıyla örtüşmüyor (stok 7575: 519,9500375 TL iki ayrı tarihte aynı; alış hareketleri 2006–3515 TL); tip 1 fişinde stok 11294 için 32 $; tip 6/34 fişlerinde fiyat boş. Artı satırda `ENV` boş olabilir (bakiye 0), eksi bakiyeli stoka sayım yapılabiliyor (`ENV`=−5, fark +5). `SH` sayacı sayımla sınırlı değil, tüm stok hareketlerinde kullanılır (SH02432…), eski sayımlarda `STOKHR.BLSAYIMKODU` boş (2022 öncesi).
- **007:** `DEPO` yalnızca MAGAZAKASA ve TEKNIKDEPO (CARSIYAPI/BELSA **001'in** depoları, 001'de henüz hareketsiz); 25 fiş, 4840 satır, `STOKHR` sayımlı 36 (eski sayımlarda bağlantı yok); fişlerin hepsi `MALIYET_TIPI=7`, `HESAP='$'`; yapı 001'le aynı (artı fark `TUTAR_TURU=1`/`KPB_GMIK`, eksi `TUTAR_TURU=0`/`KPB_CMIK`, tutarlar 0, `SH` sayacı 07787'ye kadar). Dolu `ENV` + dolu `SAYIM` satırları var (ENV=−2, SAYIM=22, FARK=24), yani ENV sistem bakiyesidir. `STOKHR.DEPO_ADI` NULL olan eski hareketler var (001'de 1646) → depo bakiyesinde NULL'ın hangi depoya sayılacağı kararı gerekir.
- **Maliyet çözümü (001, elle doğrulandı, 2026-10-23):**
  - **Tip 7 = ağırlıklı ortalama alış maliyeti (KPB/TL).** `BIRIM_FIYATI = Σ STOKHR.KPB_TUTARI / Σ STOKHR.MIKTARI`, yalnızca `TUTAR_TURU=1` hareketler, `TARIHI` ≤ fiş tarihi, `SILINDI=0`, **fişin kendi hareketleri hariç**, fiyatsız girişler (sayım, `SH…`, `AF` fiyatı null) paydaya girer. Örnek stok 7575: (6020,5134 + 2298,6872) / (5+7+3+1) = 519,9500375 ✓ (fiş 32 ve 33). Stok 16 fiş 33: −718,9457 / −4 = 179,7364167 ✓ (eksi miktarlı girişler dahil). `TOPLAM_TUTAR = FARK × BIRIM_FIYATI`.
  - **Tip 1 = Alış fiyatı-1** (`STOK_FIYAT`, `ALIS_SATIS=1`, `FIYAT_NO=1`, `HESAP` ile aynı para birimi): stok 11294, 32 $ × 5 = 160 ✓.
  - **Tip 6:** fiyat yok (boş). Fiş 5 (2022) kendi hareketini de ortalamaya katmış görünüyor (eski sürüm davranışı); güncel davranış kendini hariç tutuyor.
  - Henüz doğrulanmadı: `HESAP='$'` fişlerinde tip 7 `DOVIZ_TUTARI`/döviz mi kullanıyor (007: 52,7857 vb.), `HESAP` TL/$ seçimini WOLVOX neye göre yapıyor. **Kodda bunu doğrulama aracı kanıtlar:** mevcut fişlerin fiyatı yeniden hesaplanıp `BIRIM_FIYATI` ile karşılaştırılır (`compare-golden` mantığı); uyuşmayan stokta fiyat boş bırakılıp rapor "maliyet bilinmiyor" der.
- **Doğrulama aracı sonucu (2026-10-23, `stock-cost-verify`, salt okunur; 001 + 007):**
  - **Güncel Tip 7 kuralı** (`StockCalculator.Tip7Rule`): yalnız `MALIYETE_EKLE=1` girişler (sayım hareketlerinde 0); depo adı dolu `DEVIR=1` hareketleri (devir depo kopyaları) hariç; `HESAP='$'` fişlerinde `DOVIZ_TUTARI` kullanılır ve tutarı 0 olan girişler hariç; maliyet 0 çıkarsa fiyat boş. Fiyat karşılaştırması göreli tolerans (milyonda 10). Önceki "tüm girişler" varyantı yalnız birkaç stokta tutuyordu; fiş 5'in "kendi hareketini katmış" görünümü de bu kuralla açıklandı (sayım girişi ME=0).
  - **001:** fiyatlı 2016 satırın 2005'i eşleşti (%99,5), gerçek fark 11, "WOLVOX boş / biz dolu" 69 (WOLVOX bazı stoklarda hesaplayıp yazmıyor; nedeni bilinmiyor). Fiş 5: 179/179, fiş 7: 200/200, fiş 14: 1/1, fiş 32 (3891 satır, TL): 1569 eşleşen / 21 fark (çoğu kuruş altı yuvarlama, tolerans sonrası azaldı).
  - **007:** son fişler (2023, `$`) büyük ölçüde tutuyor (fiş 25: 3/4 fiyat, bakiye 6/6); 2017–2022 eski fişler farklı dönem kayıtları (hareket bayrakları farklı) tutmuyor; bunlar kapsam dışı.
  - **Depo bakiyesi:** `Σ KPB_GMIK − Σ KPB_CMIK`, **yalnız fişin deposu** (DEPO_ADI boş hareketler sayılmaz) kuralı güncel fişlerde en iyi: fiş 32 3855/3891, fiş 31 140/142, fiş 33 56/58 (boş depoyu ana depoya katınca 3477/3891'e düşüyor). Kalan ~%1 fark nedeni bilinmiyor (tarih/saat sınırı ya da başka hareket türü olabilir). 2022'deki ilk fişlerde (YASAR) bu kural tutmaz.
  - Henüz doğrulanmayan: Tip 1 (`STOK_FIYAT` alış fiyatı-1) için otomatik denetim, `HESAP='TL'` kuralının 007'de denenmesi (007 fişleri hep `$`), WOLVOX'un fiyatı neden boş bıraktığı.
- **Kayıt kalitesi:** fiş 32 toplam −3,69e15 (bozuk, 6419 satırında −6,4 birim fiyat gibi uç değerler de var); raporda aşırı değerler işaretlenir.
- **Açık:** `HESAP` ($/TL) etkisi ve tip 6 anlamı.

## 9. Uygulananlar — sayım oturumu + önizleme (2026-10-23; WOLVOX'a YAZMAZ)

- **Depo:** `SubmissionStore.StockCount.cs` — `stock_count_sessions` / `stock_count_items` (şirket başına SQLite; adetler TEXT/decimal). Oturum durumu `OPEN` / `CANCELLED`; iptal kayıt silmez.
- **Servis:** `Web/StockCountService.cs` — oturum aç (depo `DEPO` listesinden doğrulanır), barkod/stok kodu okut (kesin eşleşme; varsayılan +1 adet; bulunamazsa `STOCK_NOT_FOUND` + "Stok ekle" yönlendirmesi; çoklu eşleşmede `AMBIGUOUS_STOCK`), adet ayarla, stok çıkar, iptal, önizleme. Adet 0'dan büyük (ayarlamada 0 geçerli), ≤ 1.000.000, ≤ 4 ondalık. İşlem kaydı: `stockcount_create|set_qty|remove|cancel`.
- **Önizleme** (`StockCountPreviewBuilder`, saf hesap): sistem bakiyesi (yalnız sayım deposu; depo adı boş hareketler sayılmaz), fark = sayılan − sistem, Tip 7 TL maliyeti, farkın TL karşılığı (artı/eksi/net ayrı), **tüm depolar toplamına etkisi + ÇİFT SAYIM RİSKİ uyarısı** (karar 1), maliyeti hesaplanamayan satır ayrı sayılır ve TL toplamına girmez (karar 2), `WriteEnabled=false`.
- **Uçlar** (web `/web/api/stockcount…` ve PHP geçidi `/gateway/v1/stockcount…`; PHP `api.php` yönlendirir, rate limit saatte 3000): `GET depots|list|{id}|{id}/preview`, `POST create|{id}/scan|{id}/items/{stokId}[/delete]|{id}/cancel`. Servis hem `WebSetup.cs` hem `CompanyRuntime.cs`'e kayıtlı (yalnız birine eklemek tüm geçit yollarını bozar).
- **Doğrulama:** 474 .NET testi; yalıtılmış örnek (scratchpad'e derlenmiş uygulama, yazma bayrakları kapalı, geçici depo) 001 canlı WOLVOX'u salt okunur kullanarak uçtan uca denendi: oturum aç → barkod/kod okut → bilinmeyen barkod → önizleme (PRD192 2 × 179,7364 = 359,47 TL; ADAD9UNI0001 için maliyet yok) → iptal → kapalı oturumda okutma reddi. **PHP yönlendirmesi çalıştırılmadı** (bu bilgisayarda PHP yok); `php tests/run.php` ve gerçek PHP → geçit denemesi yapılmalı.
- **Ekran (2026-10-23):** üst çubukta "Sayım" (`#sayim`, `wwwroot/index.html` + `js/app.js` "Stok sayımı" bölümü + `css/app.css`; .NET ve PHP ortak). Sayım listesi → **Yeni sayım** (depo seç) → oturum ekranı: tek satır barkod/stok kodu alanı (USB okuyucu ve el terminali "yaz + Enter" gibi çalışır; hızlı okutmalar sıraya alınır), adet, **Kamera** (tarayıcının `BarcodeDetector`'ı; aynı barkodu 2,5 sn içinde tekrar saymaz; ses + titreşim geri bildirimi), "ekran klavyesini gizle" seçeneği (el terminali için `inputmode=none`), son okutma kartı (sayılan/sistem/fark), okutulanlar listesi (adet düzeltme, çıkarma), **Önizle** (TL karşılığı kartları + tablo + uyarılar), sayımı iptal. Bulunamayan barkodda **Stok kartı aç** → Stok ekle formu barkodla dolu açılır, dönünce okutma otomatik tekrarlanır. Açık oturum yenilemede/şirket değişiminde sayfa dönüşünde hatırlanır (`localStorage`, şirket başına).
  - **Kamera izni:** `Permissions-Policy` `camera=()` → `camera=(self)` (`WebSetup.cs`, `php/kolay-fatura/src/Http.php`); kamera yalnızca https ya da localhost'ta açılır.
  - **iPhone/Safari (yedek okuyucu, 2026-10-23, kullanıcı onayıyla):** tarayıcıda `BarcodeDetector` yoksa (Safari) **ZXing** devreye girer: `js/lib/zxing-library.min.js` = `@zxing/library` **0.21.3** (npm tarball'ı `umd/index.min.js`, SHA-256 `d7cc8f69…8652d`, tarball'la birebir doğrulandı; ağ/`eval` kullanmaz), lisans `zxing-library-LICENSE.txt` (Apache 2.0; npm `package.json` "MIT" diyor, paketin LICENSE'ı Apache 2.0), kaynak/sürüm/SRI `zxing-library-SOURCE.txt`. Yalnızca gerektiğinde yüklenir (`app.js` `loadZxing`, SRI doğrulamalı, ~336 KB); kareler 960 px'e küçültülüp `MultiFormatReader` ile çözülür (250 ms aralık, TRY_HARDER). Sürüm güncellenirse tarball ile karşılaştır ve `app.js`'teki SRI değerini değiştir. Tek boyutlu barkodlar yatay tutulmalı.
  - **ZXing yolu denendi:** bu Chromium'da `BarcodeDetector` olmadığı için gerçek yedek yol çalıştı: SRI'li yükleme → sahte kamera akışındaki EAN-13 (4894160058027) çözüldü → stok bulundu/eklendi, sürekli görünse de bir kez sayıldı. **Gerçek iPhone ve gerçek barkod denenmedi.**
  - **Denendi:** yalıtılmış .NET web örneğinde (001 canlı WOLVOX salt okunur, yazma kapalı, geçici kullanıcı/depo) masaüstü + telefon boyutu (yana taşma yok): oturum aç, barkod ve stok koduyla okutma, bilinmeyen barkod + Stok ekle yönlendirmesi, adet düzeltme (5,5), önizleme (5,5 × 179,7364 = 988,55 ₺, çift sayım uyarısı, maliyetsiz satır). Kamera başarı yolu sahte `BarcodeDetector` + sahte akışla denendi (arka kamera isteği, tekrar okutma tekrar sayılmadı); **gerçek telefon kamerası ve gerçek barkod denenmedi.** PHP sürümü (`api.php`) çalıştırılmadı (bu bilgisayarda PHP yok).
- **Henüz yok:** WOLVOX'a sayım yazma (ayrı aşama, açık onay ister).

## 10. Yazma aşaması (2026-10-23; kod hazır, **gerçek yazım henüz denenmedi**)

Kullanıcı "yazma aşamasına başla" dedi (2026-10-23). Claude WOLVOX'a (WEB test dahil) yazmadı; yazım yalnızca sunucudaki API servisinin işidir.

- **WOLVOX kayıt modeli (001 gerçek fişlerinden, salt okunur; `stock-count-show`, `stock-count-schema`):** üç tablo, sayım tablolarında tetikleyici yok; generator'lar `STOK_SAYIM_SONUC_GEN`, `STOK_SAYIM_SONUC_DT_GEN`, `STOKHR_GEN`, `SAYAC_SH_13_GEN` (SH sayacı, `FATURAFISSAYAC.SAYACTIPI='SH'`). Başlık: depo, `ISLEM_TARIHI` (dakika), `ACIKLAMA='Sayım Düzenleme'`, `TOPLAM_TUTAR` (satır tutarları toplamı; fiyat yoksa boş), `KAYDEDEN`, `KAYIT_TARIHI`, `MALIYET_TIPI`=7, `HESAP`='TL'. Satır (yalnız **fark ≠ 0**): `MIKTARI_ENV` (sistem, 0 ise boş), `MIKTARI_SAYIM` (0 ise boş), `MIKTARI_FARK`, `BIRIM_FIYATI`, `TOPLAM_TUTAR`. Hareket (satır başına): `TUTAR_TURU` 1 giriş / 0 çıkış, `EVRAK_NO`=SH+5 hane (**her hareket sayaçtan ayrı numara**), `ACIKLAMA='Stok Sayımı ve Düzenleme'`, `OZEL_KODU='Sayım Düzenleme'`, `MIKTARI`/`MIKTAR_2`, `KPB_GMIK` ya da `KPB_CMIK`, `KPBDVZ=1` (HESAP=TL), `DEPO_ADI`, `BIRIM_2`=STOK.BIRIMI, `ANA_STOKKODU`=STOK.ANA_STOKKODU (varsa), `BLSAYIMKODU`; tutar/fiyat alanları 0; `*_M` alanlarını `STOKHR_ONINSERT` tetikleyicisi doldurur. `STOKHR_GEN`/`DT_GEN` sıralı BLKODU.
- **Referans doğrulaması (`stock-count-plan <fiş>`, plan ↔ WOLVOX fişi alan alan):** fiş **27, 28, 33 birebir** (33: 58 satır, başlık 9 + satır 464 + hareket 1798 alan, fark yok); fiş **32** (3891 satır): hareket tablosu birebir, `STOK_SAYIM_SONUC_DT.TOPLAM_TUTAR` 18 satırda 0,0001 farklı (WOLVOX'un iç hassasiyeti; kabul). Eski (2022–2023, depo YASAR, tutar 2 hane) fişler bu davranışta değil, kapsam dışı. `$` hesaplı fişler desteklenmez (`NotSupportedException`; döviz alanları doğrulanmadı).
- **Kod:** `StockCountPlanBuilder` (saf plan), `StockCountWriteService` (`PlanAsync` okur: bakiye + Tip 7 + sayaç + plan + özet (hash); `WriteAsync` tek transaction `WolvoxPlanExecutor`, geri okuma + `PlanComparer`), `StockCountGoldenReader`, `config\wolvox-stockcount-zeros.json` (27, 28, 32, 33'ten yakalanan açık sıfır kolonlar, `STOKHR` 19 kolon; `publish.ps1` pakete koyar). Fiyat yalnız kuralın uyarısız doğruladığı satırlarda yazılır (karar 2); toplam ve tutar double aritmetiğiyle (WOLVOX gibi).
- **API:** `POST /stockcount/{id}/commit {hash}` (web + geçit + PHP; PHP'de saatte 30). Önizleme yanıtına `write` bloğu eklendi (mod, hash, hatalar, uyarılar). Mod: `WRITE` (`WOLVOX_ALLOW_STOCKCOUNT_WRITE=true` + `ALLOW_DIRECT_DB_WRITE=true` + `DRY_RUN=false` + `WriteGuard`), `DRY_RUN` (yalnız plan özeti), `DISABLED` (bayrak kapalı, varsayılan). Çok şirkette bayrak `COMPANY_<kod>_WOLVOX_ALLOW_STOCKCOUNT_WRITE`.
- **Güvenlik katmanları:** önizleme özeti (depo + her stokun sistem bakiyesi + sayılan) yazım anında yeniden hesaplanır; uyuşmazsa `PREVIEW_STALE` (önizleme sonrası hareket gelmişse yazılmaz). Oturum atomik `OPEN → POSTING → POSTED` (çift tık/ikinci istek yazamaz; WOLVOX hatasında transaction geri alınır, oturum `OPEN`'a döner; süreç yazım sırasında ölürse `POSTING` kalır ve yeniden yazılmaz, WOLVOX'ta kontrol edilir). Yazımlar veritabanı başına tek tek (kilit). İşlem kaydı `stockcount_commit`.
- **Ekran:** önizlemenin altında sunucu moduna göre "Prova çalıştır" / "WOLVOX'a işle" (sayfa içi onay), sonuç (fiş no, evrak aralığı, geri okuma sonucu); işlenen sayım salt görüntülenir.
- **Denendi:** 480 .NET testi; plan referans fişlerle; yalıtılmış örnekte (001 canlı WOLVOX salt okunur, DRY_RUN) UI akışı: okut → önizle → prova → `PREVIEW_STALE`. **Gerçek WOLVOX yazımı hiç çalıştırılmadı.**
- **İlk gerçek deneme (kullanıcıyla, sırayla):** (1) **WEB test DB yedeği**, (2) sunucu `.env`'inde WEB test DB'ye geçici hedef + `WOLVOX_ALLOW_STOCKCOUNT_WRITE=true`, (3) 1–2 ürünlü küçük sayım, önce prova, sonra işle, (4) WOLVOX'ta Stok Sayımı ekranında fişi aç, `stock-count-plan <yeni fiş>` ile referans karşılaştır, bakiyeyi stok kartında kontrol et. Production'a (001/007) ancak bu doğrulamadan sonra, kullanıcı açar.

## 11. Tersine sayım (geri alma, 2026-10-23)

Kullanıcı isteği: işlenmiş sayımdan sonra "tersine sayım" düğmesiyle geri alabilmek. Uygulamada kayıt silme yok; geri alma **ters yönde yeni bir sayım fişi** yazar (eski fiş kalır, iz kaybolmaz).

- **Akış:** işlenmiş (POSTED) sayımda **Tersine sayım** → sayfa içi onay → `POST /stockcount/{id}/reverse` yeni bir **açık oturum** hazırlar (WOLVOX'a yazmaz) → kullanıcı normal önizleme + **WOLVOX'a işle** onayıyla yazar. Yazılınca asıl sayım "Geri alındı" olur.
- **Hesap** (`StockCountReversalPlanner`, saf): WOLVOX fişinin fark satırları (`STOK_SAYIM_SONUC_DT.MIKTARI_FARK`, silinmişse hata) okunur; her ürün için **hedef adet = şimdiki depo bakiyesi − orijinal fark** → yazılacak yeni fark = −orijinal fark (arada başka hareket olduysa o hareketlere dokunulmaz). Hedef eksi çıkıyorsa (ürün sayımdan sonra satılmış vb.) **ya hepsi ya hiçbiri**: ters sayım açılmaz, hangi ürün olduğu söylenir.
- **Kurallar:** yalnız POSTED + `wolvox_count_id` dolu; bir sayım **bir kez** geri alınır (`reversed_by`); geri alma sayımı tekrar geri alınmaz; eski açık ters sayım taslağı yenisiyle iptal edilip bakiyeler tazelenir; yazım anında asıl sayım hâlâ geri alınmamış olmalı. Fiş başlığı açıklaması `Sayım Düzenleme (geri alma: fiş N)`; satır/hareket biçimi aynı (referans fişlerle doğrulanan hat, `STOKHR.ACIKLAMA` değişmez).
- **Depo:** `stock_count_sessions.reversal_of` / `reversed_by` sütunları (geçişle eklenir). Ekran: listede "Geri alma" / "Geri alındı" etiketleri, işlenmiş sayımda düğme.
- **Salt okunur kanıt (`stock-count-reverse-plan <fiş>`, 001 gerçek fişleri):** fiş 35/36 (ürün ADAD9UNI0001, bakiye 25) **mümkün** (hedef 20/15); fiş 28 ve 33'te sonradan stok hareketi/negatif bakiye nedeniyle **mümkün değil** (ya hepsi ya hiçbiri kuralı doğru çalıştı).
- **Denendi:** 484 .NET testi (planlayıcı, depo bağlantıları, başlık notu); ekran akışı yalıtılmış örnekte sunucu yanıtları taklit edilerek (işlenmiş oturum yerelde üretilemediği için): düğme görünürlüğü, onay, geri alma oturumu, önizleme/işleme metinleri, "Geri alındı" etiketi. **Gerçek bir ters yazım henüz çalıştırılmadı** (sayım yazımının kendisi de gerçek WOLVOX'ta denenmemişti).

## 12. Sayımdan stok kartı düzenleme (2026-10-29; kod hazır, **gerçek yazım henüz denenmedi**)

Kullanıcı isteği: Okutulanlar listesinde ürün adına tıklayınca stok kartının kalemleri ve barkodu değiştirilebilsin; barkod değişirken sayımdaki barkod okutma akışı kullanılsın. Seçim: **WOLVOX stok kartı düzenlenir** (yalnızca sayım satırını düzeltme değil).

- **Ekran:** açık sayımda ürün adı tıklanabilir → "Stok kartını düzenle" penceresi (`#ce-dialog`): ad, barkod, KDV, satış fiyatı (KDV hariç; para birimi kartınkiyle aynı, değişmez), "Web'de görünsün". Barkod alanı sayımdaki okutmayla aynı: okuyucu (Enter alana yazar, alan seçili kalır, Enter formu göndermez), "Ekran klavyesini gizle" (sayımla ortak tercih), **Kamera** (sayımdaki BarcodeDetector / ZXing yedeği; `startCamera(cfg)` hedefi parametreli). Okunan barkod hemen `/stocks?q=` ile denetlenir: başka stokta varsa uyarı, kayıtta sunucu da denetler.
- **Uçlar:** `GET /cards/stocks/{id}` (kartın güncel hali + `editable` / `edit_flag`), `POST /cards/stocks/{id}/update` (web, geçit; PHP aynen aktarır). Gövde "Stok ekle" ile aynı (`StockCardRequest`); fiyat boşsa değişmez; resim reddedilir.
- **Kod:** `StockCardUpdater` (`Plan` saf fonksiyon: önce / sonra farkı; `ApplyAsync`: tek transaction, kayıt `WITH LOCK`, önceki değerler farklıysa `StockChangedException` → `CARD_CHANGED`, her UPDATE tek satır, geri okuma) + `WebCardService.UpdateStockAsync` + `SubmissionStore.RefreshStockCountItemCard` (açık oturumlardaki ad / barkod kopyası yenilenir; kapalı oturumlar korunur).
- **Yazılan kolonlar:** `STOK`: `STOK_ADI`, `BARKODU`, `KDV_ORANI` (alış / satış KDV'si eskisiyle aynıysa `KDV_ORANI_ALIS`, `KDV_ORANI_SATIS_TPT` de), `WEBDE_GORUNSUN`, `DEGISTIREN`, `DEGISTIRME_TARIHI`; `STOK_FIYAT`: "SATIŞ FİYATI -1" (ALIS_SATIS 2, FIYAT_NO 1) satırının `FIYATI` (tam bir satır yoksa hata). Tetikleyiciler: `STOK_FIYATUPDATE` (etiket bayrağı, değişim tarihi), `STOK_FIYAT_SFD_TRG` (değişim günlüğü), `WEBENTTRG_STOK` (WEBENT_LOG_TABLE).
- **Kurallar:** barkod boşaltılamaz (barkodlu kart); başka stokta (ana ya da ek barkod) varsa `DUPLICATE`; fiyat para birimi değişmez; KDV `AllowedVatRates` içinde; kod, birim, ek barkod, resim değişmez.
- **Güvenlik:** `WriteGuard.Ensure(productionCapable: true)` + `.env WOLVOX_ALLOW_STOCK_UPDATE=true` (varsayılan false, çok şirkette `COMPANY_<kod>_` önekiyle); DRY_RUN'da yalnızca fark gösterilir. Kapalıyken pencere açılır, Kaydet pasif.
- **Doğrulanmadı:** WOLVOX'un kendi kart düzenlemesinden alınmış referans fark yok; `DEGISTIREN` / `DEGISTIRME_TARIHI`'nin düzenlemede dolduğu varsayımdır. **İlk gerçek deneme (kullanıcıyla):** WEB test DB yedeği → sunucu `.env`'inde geçici WEB hedefi + `WOLVOX_ALLOW_STOCK_UPDATE=true` → TEST-STOK'ta ad / barkod / fiyat değişikliği → WOLVOX'ta kartın açılışı ve fark (`compare` için önce / sonra snapshot) → ancak sonra canlı.
- **Denendi:** 12 yeni .NET testi (`StockCardUpdateTests`: plan kuralları, sayım satırı yenileme; toplam 545 başarılı); ekran akışı yerel deneme sitesinde sunucu yanıtları taklit edilerek (okut → başka stok uyarısı → yeni barkod → kaydet → liste yenilendi). Kamera ve gerçek okuyucu bu bilgisayardan denenmedi.

## 7. Kullanıcı kararları (2026-10-22)

- **Çok depo:** Çarşıyapı ve Belsa (`DEPO_ADI` değerleri keşifte WOLVOX'tan okunup eşlenecek). Sayım oturumu tek depoya bağlıdır; depo oturum açılırken seçilir.
- **Cihazlar:** cep telefonu (kamera ile okutma), bilgisayar + USB barkod okuyucu, el terminali. Ekran telefon dostu olmalı; okuyucu/terminal klavye girişi gibi çalışır (Enter ile biter), kamera için tarayıcı `BarcodeDetector` (yoksa JS kütüphanesi, `js/lib/` altına; `vendor` klasör adı `.gitignore`'da).
- **Kapsam:** genelde **kısmi sayım**: yalnızca okutulan stoklar güncellenir; sayılmayanlar sıfırlanmaz.
- **Stok miktarı fiziksel sayıma göre güncellenir** (fark = sayılan − sistem bakiyesi, depo bazında).
- **Birim maliyet:** önce WOLVOX'un mevcut stok değerleme yönteminden alınır; **maliyet yöntemi değiştirilmez**, WOLVOX'un muhasebe ve stok değerleme mantığı korunur. Maliyetin hangi alandan/kuraldan (`STOK_SAYIM_SONUC.MALIYET_TIPI`, `STOK` maliyet alanları) geldiği keşifte referans sayımla doğrulanır; bulunamazsa açık hatayla durur, tahmin edilmez.
- **Onaylanan kararlar (2026-10-23, salt okunur aşama sonrası):**
  1. **Çarşıyapı/Belsa ilk sayımı:** WOLVOX gibi yalnız o depo düzeltilir; önizleme "tüm depolar toplamına etkisi"ni ve çift sayım riskini (ürün ana depoda da görünüyorsa) açıkça gösterir. Transfer yazılmaz.
  2. **Belirsiz maliyet:** rapor kendi hesabımızı "tahmini" etiketiyle gösterir; fişe (`BIRIM_FIYATI`) yalnız kuralın doğruladığı satırlarda fiyat yazılır, belirsiz satırda boş bırakılır ve raporda "maliyet doğrulanamadı" yazar.
  3. **Fiş başlığı:** her iki şirkette Tip 7 + `HESAP='TL'`; 007'de TL kuralı ilk gerçek sayımdan önce test fişiyle doğrulanır.
  - **Aşama sınırı:** stok güncelleme (WOLVOX'a sayım yazma) için ayrıca açık onay alınmadan kod yazılmaz.
- **Rapor:** sayım farkının TL karşılığı (fark × birim maliyet) satır ve toplam olarak raporda gösterilir (artı/eksi ayrı), önizlemede de görünür; `STOK_SAYIM_SONUC_DT.BIRIM_FIYATI/TOPLAM_TUTAR` ile uyumlu olmalı.

## Excel'e aktar / Excel'den al (2026-11-03)

Sayım ekranında (Okutulanlar kartı) iki düğme. **WOLVOX'a hiçbir şey yazmaz**; sayım yine Önizle + "WOLVOX'a işle" ile işlenir.

- **Excel'e aktar** (`GET /stockcount/{id}/export`, web/geçit/PHP): o sayımın ürünleri tek sayfalı .xlsx — `Stok kodu | Barkod | Ürün adı | Sayılan adet | Okutma sayısı`. Her durumdaki sayım indirilebilir (salt okunur, işlem kaydına düşer).
- **Excel'den al** (`POST /stockcount/{id}/import`, yalnızca **açık** sayımda): dosya base64 JSON olarak gider (en çok 5 MB, 5000 satır). Önce `mode=preview` (eşleştirir, hiçbir şey kaydetmez; özet + ilk 30 ürün + alınmayanlar), sonra "N ürünü sayıma al" ile `mode=apply`.
  - Başlıklar (büyük/küçük harf ve Türkçe karakter fark etmez): `Stok kodu` (stok no, kod) · `Barkod` · `Sayılan adet` (adet, miktar). Kod ya da barkoddan biri + adet yeter; sütun sırası serbest; ilk sayfa okunur.
  - Eşleşme **kesin**: önce stok kodu, bulunamazsa barkod (ad ile arama yok). Bulunamayan / birden fazla karta giden / okunamayan satır alınmaz, listelenir. Aynı ürün birden çok satırdaysa adetler toplanır.
  - Yöntem: **Üzerine yaz** (varsayılan; ürünün adedi dosyadaki olur — indir/düzenle/geri yükle için) ya da **Mevcut adede ekle**.
  - Adet: `1,5` / `1.5` / `1.234,5` okunur; 0–1.000.000, en çok 4 ondalık. Excel'in sayıya çevirdiği barkod (8,69E+12) tam sayıya döner.
  - Güvenlik: yalnızca .xlsx (zip imzası), DTD/dış varlık kapalı XML okuma, açılmış boyut sınırı; dosya çalıştırılmaz. Eski .xls / CSV desteklenmez.
- Kod: `StockCountExport.cs`, `StockCountImport.cs`, `StockCountService.Export/ImportAsync`; testler `StockCountExcelTests` (551 .NET testi geçiyor). **Canlıda henüz denenmedi:** eşleştirme WOLVOX stok kartlarına bağlı olduğundan ilk deneme küçük bir dosyayla (ör. kendi indirdiğiniz sayımı geri yükleyerek).

## Stok ara (Sayım sayfası, 2026-11-05)

Sayım listesinin üstünde **Stok ara** kartı (oturum açıkken gizli): barkod (ana + ek), stok kodu ya da ürün adı (kesin eşleşme önce, sonra `WolvoxDirectory` araması; "Bunu mu demek istediniz?" önerileri otomatik seçilmez). Bulunan stokun **depo bazında güncel adedi kutucuklar** hâlinde gösterilir (her `DEPO` kartı için bir kutu, ana depo işaretli; sıfır soluk, eksi kırmızı), `DEPO_ADI` boş hareketler ayrı **"Depo belirtilmemiş"** kutusunda, **Toplam** kutusu tarih-saat damgalı. Altında stokun **hangi sayım oturumlarında okutulduğu** (oturum, depo, durum, sayılan adet; "Aç" ile oturuma gider). Adet = `STOKHR` bakiyesi (`StockCalculator.BalancesByDepo`: Σ KPB_GMIK − Σ KPB_CMIK, silinmemiş hareketler); WOLVOX SALT OKUNUR. Uçlar `GET /stockcount/find?q=`, `GET /stockcount/find/{id}` (web, geçit, PHP); servis `StockLookupService` (hem `WebSetup` hem `CompanyRuntime`'a kayıtlı). Barkod okuyucunun Enter'ı ilk adayı hemen açar.

## Sayım silme / geri alma (2026-11-05)

Sayım listesinde her satırda **Sil** (sayfa içi onay). **Yumuşak silme:** `stock_count_sessions.deleted_at/deleted_by` işaretlenir, oturum ve satırları depoda kalır; silinen sayım listede, `GET /stockcount/{id}`/tarama/önizleme/işleme yollarında ve Stok ara'daki "Sayımlarda" listesinde görünmez. **WOLVOX'a dokunulmaz:** işlenmiş (`POSTED`) sayımın WOLVOX'taki stok hareketi silinmez, onay metni bunu açıkça söyler; yazımı süren (`POSTING`) oturum silinemez (`SESSION_POSTING`). Listenin sağ altındaki **"Silinen kayıtları listele"** (`#sayim-silinenler`) silinenleri (silen, zaman) gösterir; **Geri al** sayımı sayım listesine döndürür. Uçlar `POST /stockcount/{id}/delete`, `POST /stockcount/{id}/restore`, `GET /stockcount/deleted` (web, geçit, PHP). Her işlem `web_audit`'e yazılır (`stockcount_delete` / `stockcount_restore`).
