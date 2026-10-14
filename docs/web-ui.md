# Web arayüzü: 4 adımda kolay fatura

Aynı Windows servisinin (Wolvox.Invoice.Api) içinde, entegrasyon API'sinden **ayrı portta** çalışan, giriş korumalı fatura sihirbazı. Fatura mevcut onay akışından geçer: doğrulama → WOLVOX'a yazım (`WriteGuard`) → `WOLVOX_EBELGE=true` ve `EDM_SEND_ENABLED=true` ise EDM'ye numaralı taslak. GİB'e gönderimi kullanıcı EDM portalından yapar.

## Adımlar

1. **Cari:** ad, VKN/TCKN ya da cari kodu ile WOLVOX'ta arama (Türkçe harf duyarsız: "şeker" = "SEKER"). Kartta e-Fatura/e-Arşiv ve kamu kurumu bilgisi görünür.
2. **Ürünler:** stok arama (ad, kod, barkod); satırda adet, birim fiyat, **KDV dahil** seçimi, KDV oranı (stok kartından). Kalem düzeni kalem alanının genişliğine göre (CSS container query, ekran genişliğine göre değil): alan ≥ 900 px tek satır tablo; daha darsa ürün (seçim/arama) tam satır, altında adet / fiyat / KDV / tutar; ≤ 460 px 2×2. Yan panelli düzende ana sütun ~780 px olduğu için masaüstünde de ürün tam satır görünür.
3. **Fatura bilgileri:** tarih (bugün ya da en fazla 7 gün geri), not, peşin tahsilat (kapalı fatura, kasa).
4. **Kontrol ve kes:** sunucu önizlemesi (doğrulama, eşleştirme, tutarlar, e-belge türü/KAMU, yazma planı; WOLVOX'a yazılmaz) → onay → "Faturayı kes".

**Seçenek çubuğu** (adım çubuğunun altı, 2026-10-06): adım çubuğu gibi **tek satır** ve aynı yükseklik. Açıklamalar `title` ipucunda (EDM için ekran okuyucu metni de var). Telefonda kısa etiket ("EDM"/"WOLVOX"), PDF düğmeleri yalnızca simge. Geniş ekranda (≥1200 px) her öğenin solunda simge.
- **EDM'ye taslak gönder** (aç/kapa, varsayılan açık). Yalnızca `WOLVOX_EBELGE=true` ve `EDM_SEND_ENABLED=true` iken etkindir (`/me` → `edm_upload`). Kapalıyken `send_to_edm:false` gider. Fatura WOLVOX'a e-belge olarak yazılır ("gönderilecek" durumda), EDM'ye yüklenmez, kayıt `CREATED` kalır. UUID ayrılmadığı için `e-invoice/retry` de yüklemez. Kullanıcı e-belgeyi WOLVOX'un kendi gönderim ekranından gönderir. Bu durumda UBL WOLVOX'unkidir: eski `DVZ_KUR` gibi bilinçli farklar uygulanmaz. Eski sunucu `edm_upload` göndermez; anahtar o zaman gizlenir.
- **Fatura ₺ TL / $ USD** (tek seçim): fiyat ve belge para birimini birlikte ayarlar. USD yalnızca $ takipli caride seçilebilir. Karma durum (dolar fiyat + TL belge ya da tersi) 2./3. adımdaki ayrıntılı seçicilerle kurulur; çubuk bunu ipucu olarak gösterir.
- **PDF önizle / indir:** kesilip EDM'ye yüklenen faturada açılır (`/invoices/{id}/pdf`). Önizleme bir pencerede `blob:` iframe'iyle gösterilir; CSP'ye `frame-src blob:` eklendi (.NET ve PHP). PDF bir kez alınır, önizle ve indir aynı kopyayı kullanır. "Son kesilenler"deki PDF düğmesi de önizleme açar.

**Faturalar sayfası** (üst çubukta rozetlerin sağında "Faturalar"; `#faturalar`, aynı sayfa içinde görünüm, 2026-10-06):
- Kolay Fatura'dan kesilen, **WOLVOX'a yazılmış** faturalar (`WEB-…` kayıtları; prova/hata denemeleri listelenmez). Kaynak entegrasyonun deposu (`submissions`); cari adı WOLVOX cari listesinden, kesen kullanıcı ve kesim zamanı web denetim kaydından (`web_audit`, sonuç Created/Completed/EInvoicePending).
- **Tarih aralığı** fatura tarihine göre (geriye tarihli fatura kendi tarihinde); hazır aralıklar Bugün / Bu hafta / Bu ay / Geçen ay / Son 30 gün (varsayılan). En fazla 366 gün, 2000 kayıt. Toplam KDV dahil TL; WOLVOX'ta silinenler toplama girmez.
- **WOLVOX'taki güncel hal** salt okunur eklenir (`FATURA.BLKODU`, `FATURA_NO`, `EFATURA_DURUM`): fatura WOLVOX'ta yoksa "WOLVOX'ta silinmiş"; EDM'ye yüklenmeden kesilip WOLVOX'tan gönderilmişse numara WOLVOX'taki EDM numarası ve "WOLVOX'tan gönderildi" (`EFATURA_DURUM` 2), henüz gönderilmemişse "WOLVOX'tan gönderilecek" (1). WOLVOX'a ulaşılamazsa liste depo bilgisiyle gelir, uyarı gösterilir.
- Satırda PDF önizleme penceresini açar. EDM'deki anahtar: entegrasyonun yüklediği ETTN; yoksa (EDM'ye taslak gönder kapalıyken kesilip **WOLVOX'tan gönderilmiş** fatura, `EFATURA_DURUM` 2) WOLVOX'taki `EFATURA_GUID`, o da yoksa GİB numarası (`EFATURA_FATURANO` / `FATURA_NO`) (`WebInvoiceService.PdfKey`). WOLVOX'tan henüz gönderilmemiş faturada PDF yok. Telefonda satırlar kart düzenine geçer.
- **Son kesilenler** (yan panel): aynı kaynaktan son 5 fatura (numara, cari, durum, kesim zamanı · tutar, PDF) + "Tüm faturalar" bağlantısı.
- **WOLVOX'tan gönderilenler** (düğme, kullanıcı isteği 2026-10-07): WOLVOX'tan kesilip EDM'ye gönderilen faturalar da listeye eklenir (`include=wolvox`). Kaynak WOLVOX `FATURA` (salt okunur, `EFATURA_DURUM = 2`, silinmemiş, `TARIHI` aralıkta, en fazla 2000; `WolvoxWriteContextReader.ReadSentEInvoicesAsync`); entegrasyonun yazdığı faturalar (depodaki tüm `WEB-`/`API-` kayıtları) hariç. Satır: "WOLVOX" etiketi, numara `EFATURA_FATURANO`, "Gönderim" = `EFATURA_GOND_TARIHI`, kaydeden `KAYDEDEN`, tutar `TOPLAM_GENEL_KPB` (USD belgede `TOPLAM_GENEL_DVZ` de), iptal edilenler "WOLVOX'ta iptal" ve toplama girmez. PDF kimliği `WX-<BLKODU>` → `WebInvoiceService.WolvoxPdfKey` (ETTN ya da GİB no). EDM'ye bağlanılmaz (liste için). Düğme seçimi tarayıcıda (`localStorage kf-inv-wolvox`). WEB'de denendi: son 30 günde 36 fatura, ~1 sn.
- Uçlar: `GET /invoices?from=yyyy-MM-dd&to=yyyy-MM-dd[&include=wolvox]` (web `/web/api`, geçit `/gateway/v1`, PHP `api.php?r=/invoices`), `GET /invoices/recent` (son 5).

**Cari ekle / Stok ekle** (üst çubukta "Faturalar"ın solunda; `#cari-ekle`, `#stok-ekle`; kullanıcı kararı 2026-10-06): WOLVOX'ta yeni kart, kodu WOLVOX'un sayacı verir (cari `PBE` + 4 hane, stok `ST` + 5 hane). Yazma modeli ve referans kanıtı: [wolvox-invoice-write-model.md §15](wolvox-invoice-write-model.md).
- **Cari:** firma ünvanı, VKN (10) / TCKN (11; ad soyad ayrılır), vergi dairesi, adres, il, ilçe (e-belgede alıcı adresi için zorunlu), telefon, e-posta, e-belge türü (Otomatik = GİB e-Fatura listesindeyse e-Fatura, değilse e-Arşiv; listedeki VKN e-Arşiv açılamaz). Döviz takibi $ (firmanın varsayılanı). Aynı VKN/TCKN'li cari varsa reddedilir (kodu gösterilir); aynı adda farklı VKN'li cari uyarıdır.
- **Stok:** ürün adı, barkod (başka stokta ana ya da ek barkod olarak varsa reddedilir), KDV oranı, satış fiyatı (isteğe bağlı; **$ USD / ₺ TL** ve **KDV hariç / dahil** seçilir; KDV dahil girilen fiyat KDV hariçe çevrilir: $ 3, TL 4 hane). Fiyat WOLVOX'un 4 alış + 4 satış fiyat satırından "SATIŞ FİYATI -1"e yazılır. Aynı adda stok varsa kullanıcı "yine de ekle" kutusunu işaretlemeden kaydedilmez.
- **Akış:** "Kontrol et" (salt okunur: doğrulama, mükerrer kontrolü, e-belge türü, sıradaki kod) → "Kaydet" (yalnızca kontrol edilen form değişmeden durduysa açık; kayıt öncesi tarayıcı onayı). Kayıttan sonra "Bu cariye fatura kes" / "Faturaya ekle" sihirbazı yeni kartla doldurur; arama önbelleği hemen yenilenir.
- **Yazma izni:** `WriteGuard` (+ production bayrağı) ve ayrıca `.env WOLVOX_ALLOW_CARD_WRITE=true`. Kapalıyken ya da `DRY_RUN` iken sayfa "Prova modu" bilgisi gösterir, "Kaydet (prova)" WOLVOX'a yazmaz (`/me` → `card_write`, `card_write_flag`). Kayıt sonrası yazılan kart geri okunup planla karşılaştırılır; fark varsa uyarı. İşlem kaydı `web_audit`: `card_customer` / `card_stock` (CREATED + kod, DRY_RUN, REJECTED, CARD_WRITE_DISABLED…). Kart açma uçlarında kullanıcı başına dakikada 20 (.NET), PHP'de saatte 30 sınırı.
- Uçlar: `POST cards/customers/preview`, `POST cards/customers`, `POST cards/stocks/preview`, `POST cards/stocks` (web `/web/api`, geçit `/gateway/v1`, PHP `api.php?r=/cards/...`). Gövde snake_case: cari `name, tax_number, tax_office, address, city, district, phone, email, e_invoice`; stok `name, barcode, vat_rate, price, price_currency (USD|TRY), price_includes_vat, allow_duplicate_name`.
- 1180 px ve altında üst çubuktaki üç sayfa düğmesi yalnızca simge (ipucu `title`; rozetlere yer kalsın), 680 px altında form tek sütun.

**Gelen Faturalar** (üst çubukta "Faturalar"ın sağında, aşağı ok simgesi; `#gelen-faturalar`; kullanıcı isteği 2026-10-08): EDM'ye gelen e-faturalar. Kaynak EDM `GetInvoice` (`DIRECTION=IN`, `HEADER_ONLY=Y`, `READ_INCLUDED=true`, 500'lük sayfalar, en fazla 2000; `EdmReadClient.ListIncomingAsync`). **Okundu bilgisi değiştirilmez:** EDM'de okundu işareti yalnızca `MarkInvoice` (READ/UNREAD) ile değişir, kodda `MarkInvoice` yok → WOLVOX'un kendi gelen fatura alımı etkilenmemeli (canlıda ilk kullanımdan sonra WOLVOX'un yeni gelen faturaları hâlâ gördüğü kontrol edilecek). WOLVOX veritabanında gelen e-fatura tablosu yok (WOLVOX ekranında EDM'den çekiyor). Liste: fatura tarihi aralığı (en fazla 93 gün, varsayılan son 30 gün), tarih + "Alındı" (EDM'ye geliş), fatura no + profil/tip (Ticari · Satış…), gönderen ünvanı + VKN, tutar (TL toplamı; dövizliler toplama girmez), durum (ticari faturada Kabul edildi / Reddedildi / Yanıt bekliyor; EDM durum açıklaması), PDF (`GET /incoming/<UUID>/pdf`, EDM `GetInvoice IN` PDF). Her istek EDM oturumu açar: kullanıcı başına dakikada 20 (.NET `ai`/`gateway-ai`, PHP `ai:`). Kabul/red yanıtı gönderme yok (yalnızca görüntüleme). Uçlar: `GET /incoming?from=&to=` (web `/web/api`, geçit `/gateway/v1`, PHP `api.php?r=/incoming`). Yerelde EDM'ye bağlanılmadan denendi (geliştirme `.env`'indeki EDM şifresi eski): "EDM yapılandırılmamış" yolu ve örnek veriyle görünüm.

**Alışa işle (önizleme, 2026-10-09; yazım yok):** listede PDF'in yanında yeşil "Alışa işle" düğmesi (821–1280 px'te yalnızca simge) → listenin üstünde panel. Uç `POST /incoming/purchase-preview` (web, geçit, PHP; kullanıcı başına dakikada 20, CSRF) gövde `{ uuid, customer_code?, exchange_rate?, lines: [{ no, stock_code }], remember }`; servis `Web/IncomingPurchaseService.cs`. Akış: EDM `GetInvoice IN` XML (okundu bilgisi değişmez; ayrıştırılan UBL 10 dk bellekte, eşleme değiştikçe EDM'ye yeniden gidilmez) → `IncomingInvoiceParser` → tedarikçi **VKN/TCKN ile** cari (yoksa "Cari ekle ile aç" ön doldurur; aynı VKN'de birden çok cari varsa kullanıcı seçer) → satırlar: kullanıcı seçimi → **hatırlanan eşleme** → alıcı kodu = stok kodu → satıcı kodu = ana barkod (≥ 8 karakter, tek kart); yoksa ad araması adayları (**asla otomatik değil**) + "Yeni stok kartı aç" (Stok ekle'yi ad + KDV ile doldurur; dönünce panel yenilenir) → kur (USD e-faturada e-faturanın kuru; TL e-faturada $ takipli tedarikçide TCMB satış ya da elle) → mükerrer (aşağıda) → `PURCHASE` isteği → `InvoiceApiService.PreviewAsync` (DRY_RUN plan, geçici depo) → **toplam karşılaştırması** e-faturanın para biriminde (TL: WOLVOX TL hesabı; USD: dolar karşılıkları; fark ≥ 1 birim hata, daha küçük fark uyarı). Mükerrer: Kolay Fatura deposunda `GELEN-<ETTN>` kaydı WOLVOX'a yazılmışsa engel; WOLVOX `FATURA_DURUMU 5` (silinmemiş) içinde aynı ETTN (`EFATURA_GUID`) ya da aynı tedarikçide aynı numara engel, aynı tedarikçi + gün + tutar "onay gerekir", aynı numara başka caride / aynı gün başka tutar bilgi. **Eşlemeleri hatırla:** yalnızca hatasız önizlemede, kullanıcının seçtiği/değiştirdiği satırlar `submissions.db` → `purchase_item_map` (tedarikçi VKN + ürün anahtarı `KOD:<satıcı kodu>` ya da `AD:<normalleştirilmiş ad>` → stok kodu). **"İşle"** (2026-10-09): `.env WOLVOX_ALLOW_PURCHASE_WRITE=true` iken açık; mükerrer "onay gerekir" uyarısı varsa önce onay kutusu işaretlenir; tıklayınca sayfa içi onay ("WOLVOX'a alış faturası yazılacak · tedarikçi · no · tarih · TL toplam" → "Evet, WOLVOX'a yaz"); uç `POST /incoming/purchase` (gövde önizlemeninki + `accept_duplicate`, `expected_total`; TL e-faturada kur önizlemedekiyle kilitlenir). DRY_RUN ya da `ALLOW_DIRECT_DB_WRITE=false` iken akış çalışır ama yazmaz ("Prova modu"). Sonuç: WOLVOX numarası + kayıt no + "yazılanlar planla birebir"; listede tarih sütununda "Alındı"nın altında **"✓ İşlendi <gün/saat>"** (depodaki `GELEN-<ETTN>` kaydı; üzerine gelince WOLVOX numarası) ya da Kolay Fatura dışında WOLVOX'a **tedarikçi numarasıyla** elle girilmişse **"✓ WOLVOX'ta var"** (`ReadPurchasesByNumbersAsync`, salt okunur: `FATURA_DURUMU 5`, silinmemiş, numaranın başındaki/sonundaki sekme/boşluk yok sayılır, carinin VKN/TCKN'si gönderenle aynı; 001 Nisan aralığında NAF…010 = 15475 ve KBE…424 = 15371 bulundu). AF numarasıyla elle girilenler (ör. 16013) listede görünmez; onları önizlemedeki "aynı gün + tutar" kontrolü yakalar. Aynı e-fatura ikinci kez yazılmaz. Sunucu korumaları yerelde (prova) denendi: onaysız mükerrer → `DUPLICATE_CONFIRM`, toplam değişti/yok → `PREVIEW_CHANGED`, yanlış cari → hata, tekrar → ikinci kayıt yok. Yalıtılmış yerel kopyada 001 salt okunur + EDM okumasıyla denendi (KBE2026000001056: tedarikçi bulundu, 16013/AF01537 "aynı gün aynı tutar" olarak yakalandı, 4 satır eşlendi, toplam 21.517,03 ₺ birebir, hatırlanan eşleme yeniden açılışta otomatik; BLA2026000026064 USD: kur e-faturadan, 1.350,00 $ birebir; VMB…3711 istisna → açık hata, aynı VKN'de 2 cari → seçim).

**Mesajla doldur:** serbest metin ("ABC Yapı'ya 3 adet A4 kağıt, adedi 150 TL KDV dahil, tarih dün") yapay zekâya gider. Dönen alanlar (cari adı/VKN, ürünler, adet, fiyat, KDV dahil/hariç, KDV oranı, tarih, not, peşin) WOLVOX'ta **yerelde** aranır ve adımlar doldurulur. Tek aday ya da kod/VKN/barkod/birebir ad eşleşmesi seçili gelir. Diğer durumlarda kullanıcı seçer. Fatura **her zaman kullanıcı onayıyla** kesilir (kullanıcı kararı; `AUTO_INVOICE=false` ile uyumlu).

## Arama ve "Bunu mu demek istediniz?"

- **Kesin arama:** Türkçe harf duyarsız; aranan her kelime adda geçmeli (sıra serbest, kelime parçası olur); kod/VKN/TCKN/barkod birebir.
- **Kesin sonuç yoksa benzerlik önerisi** (`TurkishSearch.SimilarityScore`): kelime başına içerme/önek 1, ortak kök ≥ %80 → 0,85 (Türkçe ek: KAĞIDI ↔ KAĞIT), yoksa 1 − Levenshtein/uzunluk; ortalama ≥ 0,6 ve en az bir güçlü kelime. Şirket ekleri (LTD, Limited, ŞTİ, Şirketi, A.Ş., Tic., San., İnş., ve …) aranan kelimelerde zorunlu değil. En fazla 5 öneri, "Tam eşleşme yok — bunu mu demek istediniz?" şeridiyle; **öneriler asla otomatik seçilmez** (mesajla doldurmada da). Yalnızca rakamdan oluşan aramada öneri yapılmaz.
- **Ölçüm** (WEB, 7015 cari, rastgele 300; `search-eval` CLI, ad yazdırmaz): ad aynen ilk 5'te %100 (ilk sırada %97,3; kalan aynı adlı kartlar), ilk iki kelime %99,7, bir harf hatası %99,7 (ilk sırada %90,7), fazladan kelime %97,0, şirket eki açık yazılmış %100.
- API (PHP) isimle eşleştirmez (VKN → TCKN → kod); bu yalnızca web arayüzü.

## Dolar

- **Önerilen kur TCMB döviz satış** (kullanıcı kararı 2026-10-06; İş Bankası şube kurları — ör. alış 47,873 / satış 50,5133 — değerlendirildi, TCMB seçildi): sunucu `https://www.tcmb.gov.tr/kurlar/today.xml`'i okur (`Web/TcmbRates.cs`, 15 dk önbellek, hata olursa son başarılı değer), `/rate` yanıtında `tcmb { buy, sell, date }`. Faturada kur kutusu TCMB satışla dolar, elle düzeltilebilir ("TCMB kurunu kullan" ile geri alınır). **WOLVOX kuru arayüzde gösterilmez ve önerilmez** (kullanıcı kararı 2026-10-07; döviz kartındaki eski 45,2714'ü yeniden yazıyor). Dolar takipli caride kur her zaman faturaya **elle kur** olarak gider (alış = satış = kur); kur girilmeden 3. adım geçilmez. TCMB okunamazsa kutu boş kalır: "TCMB kuru alınamadı; güncel kuru elle girin" (sunucu günlüğünde `TCMB kuru okunamadı (tür: açıklama)`). TCMB bülteni iş günü 15:30'da çıkar; tarih gösterilir.
- **İş Bankası satış** (kullanıcı isteği 2026-10-07): TCMB satırının altında "İş Bankası satış: 50,54 (hh:mm itibarıyla)" + "İş Bankası kurunu kullan" (faturada ve Stok ekle'de). Kaynak `https://www.isbank.com.tr/doviz-kurlari` tablosundaki USD "Banka Satış" (`Web/IsbankRates.cs`; resmî API değil, HTML okunur, 5 dk önbellek; sayfa kur saatini yazmadığı için okuma zamanı gösterilir). Sayfa değişir ya da okunamazsa satır görünmez, fatura akışı etkilenmez (günlükte `İş Bankası kuru okunamadı`). Seçilirse faturaya elle kur olarak gider; onay metninde "(İş Bankası satış)".
- **Stok ekle:** fiyat TL yazılıp **$ USD** seçilince tutar TCMB satış kuruyla dolara çevrilir (3 hane; kur kutusunda düzeltilebilir, TCMB yoksa elle girilir, kur değişince son çevirme yeniden hesaplanır); TL'ye geri dönünce asıl TL tutar gelir. Karta $ fiyat yazılır, ipucunda ≈ TL karşılığı görünür.

- **Fiyat para birimi** (2. adım, ₺ TL / $ Dolar): dolar fiyat → KDV hariç $ (3 hane) × kur → TL birim fiyat (4 hane). WOLVOX'un türettiği döviz fiyatı (TL / kur, 3 hane) girilen $'a geri döner (184,388 $ × 48,878 = 9012,5167 ₺ → 184,388 $). Dolar fiyat en fazla 3 ondalık.
- **Belge para birimi** (3. adım, yalnızca $ takipli caride): TL belge (dolar karşılığı WOLVOX'ta izlenir) ya da USD belge (e-belge tutarları $). Varsayılan cari kartı (`EFATURA_HESAP`).
- **Kur:** dolar kullanılan faturada zorunlu ve düzenlenebilir. Varsayılan WOLVOX'un son `DOVIZ_HAREKET` satış kuru, **kayıt tarihiyle** gösterilir (bir günden eskiyse uyarı; tablo bazen eski kurla güncelleniyor). Girilen kur WOLVOX'a alış = satış olarak yazılır (dolar takipli caride). Dolar takipli olmayan caride $ fiyat yalnızca TL'ye çevrilir.
- Önizleme: USD belgede $ tutarlar (ara toplam, KDV, genel toplam) + TL karşılığı; satırlarda $ ve ₺ fiyat. TL belgede TL toplamlar + dolar karşılığı.
- Mesajla doldurma "dolar", "$", "USD" ifadelerinden fiyat para birimini çıkarır.

## Kurallar

- **KDV dahil fiyat** KDV hariçe 4 haneyle çevrilir (`InvoiceValidator`: unit_price ≤ 4 ondalık; kullanıcı kararı). Örnek: 1100 → 916,6667. Kuruş farkı oluşursa 4. adımda uyarı çıkar. WOLVOX'ta birim fiyat KDV hariç görünür.
- **Kamu kurumu carisi:** harcama birimi = carinin VKN'si (KAMU faturası, 4. adımda gösterilir).
- **Tutar güvencesi:** "Faturayı kes" önizlemede gösterilen genel toplamı gönderir. Ana veri arada değişmişse `TOTAL_MISMATCH` döner, fatura yazılmaz.
- **Çift fatura yok:** her sihirbaz `client_id` üretir (`external_id = WEB-<client_id>`). Yazılmış kayıt ikinci kez yazılmaz. Yazılmamış kayıt (ör. DRY_RUN) revizyonla güncellenir.
- Cari/stok listesi 5 dk önbelleklenir (salt okunur; `SILINDI=0`, `AKTIF=1`).
- **Şirket seçici (2026-10-11, `docs/multi-company.md`):** sunucuda `COMPANIES` içinde en az iki şirket varsa sağ üstte çıkar; seçim `localStorage kf-company`'da tutulur, her istekte `X-Company` gider, değişince sayfa yenilenir. Varsayılan dışı şirkette üst çubukta turuncu bant + turuncu seçici, 4. adım özetinde "Şirket" satırı. Dar ekranda (≤680 px) seçici ve Çıkış ikinci satıra iner. Yazma kapalı şirket "salt okunur" etiketli, "Prova modu" rozeti çıkar.
- **Satır adı (2026-10-12):** ürün kartında "Faturada görünecek ad" kutusu (isteğe bağlı, ≤250 karakter) → `items[].description` → `FATURAHR.STOK_ADI`, e-belge satır adı ve otomatik fatura açıklaması. Boşsa stok kartı adı. Stok kartı adı yer tutucu (`.`) olan şirketler için (007).

- **WOLVOX'ta kesilen gönderilmemiş faturalar → "EDM'ye taslak gönder" (2026-10-12):** Faturalar sayfasındaki "WOLVOX'taki faturalar" düğmesi hem WOLVOX'tan gönderilenleri hem de **gönderilmemiş** olanları (EFATURA_DURUM 1, e-belge kutusu işaretli, resmi numara yok, silinmemiş/iptal değil, satış) listeler. Gönderilmemiş satırda "EDM'ye taslak gönder" düğmesi çıkar (sayfa içi onayla). `POST /invoices/WX-<BLKODU>/edm-draft` (web, geçit, PHP): UBL üretilir (şirketin satıcı bilgisi ve EDM hesabıyla), EDM'ye **taslak** yüklenir, EDM numarası WOLVOX'a yazılır (EFATURA_DURUM 2; WOLVOX'un web taslak gönderimiyle aynı alanlar). GİB'e gönderim yok. Neden: 007'de WOLVOX'un kendi gönderimi lisans VKN'si yüzünden çalışmıyor. Çift belge koruması: ETTN deterministik (WOLVOX'taki EFATURA_GUID ya da şirket DB + BLKODU'dan UUIDv5); yüklemeden önce EDM'de aranır, numaralı kayıt varsa yeniden yüklenmez, yalnızca WOLVOX'a geri yazılır (uzlaştırma). Yazma izinleri (WriteGuard, EDM_SEND_ENABLED) EDM'ye gidilmeden önce denetlenir. Kolay Fatura'dan kesilen faturalar bu yola girmez. **Uyarı:** EDM portalında elle kesilmiş (WOLVOX'ta gönderilmemiş görünen) faturalar da listelenir (007'de 2026'da 85); göndermeden önce EDM'yi kontrol edin.

## EDM'ye yeniden dene (2026-10-14)

Kolay Fatura'dan kesilip EDM adımı başarısız kalan fatura (durum "e-Belge bekliyor": WOLVOX'ta yazılı, GİB numarası yok) Faturalar sayfasında **"EDM'ye yeniden dene"** düğmesi çıkarır (sayfa içi onay). `POST /invoices/<WEB-…|API-…>/edm-retry` (web/geçit/PHP) → `InvoiceApiService.RetryEInvoiceAsync`: aynı UUID; EDM'de bu UUID varsa yeniden yüklenmez (çift belge yok), numara gelirse WOLVOX'a yazılır. EDM adımı yine düşerse ekranda hata ve uyarılar görünür. EDM hataları günlüğe tüm hata zinciriyle yazılır (`zincir:`; `ErrorText.Chain`).

## Periyodik faturalar (2026-10-13)

Üst çubukta **Periyodik** (`#periyodik`): aylık bakım anlaşması, yıllık hosting, aylık VDS kirası gibi tekrarlayan faturaların planı ve hatırlatması.

- **Plan** (şirket başına, entegrasyonun kendi SQLite deposunda: `recurring_plans`, `recurring_runs`; WOLVOX'a yazılmaz): ad, tür (bakım / hosting / VDS / diğer), cari (kod), kalemler (stok kodu, faturada görünen ad, adet, fiyat, KDV dahil/hariç, KDV), fiyat para birimi (TL/$), periyot (kaç ayda bir: 1 aylık, 3, 6, 12 yıllık), sıradaki dönem tarihi, kaç gün önce hatırlatılsın, fatura notu. Notta `{donem}` dönem adıyla değişir (aylık "Ekim 2026", diğerleri "01.10.2026 – 30.09.2027"). **Fatura dönemle ilişkisi** (`period_basis`): "Dönem başında kesilir" (START, varsayılan; dönem fatura tarihinde başlar) ya da "Dönem sonunda kesilir" (END; dönem fatura tarihinde biter: 08.06.2027 tarihli yıllık fatura 08.06.2026 – 07.06.2027 dönemini kapsar, nota öyle yazılır). Hosting ön ayarı END; formda seçilen tarih/periyotla "Bu faturanın dönemi" canlı gösterilir. Dönem günü ilk tarihin gününden alınır; kısa ayda ayın son günü (31 Ocak → 28 Şubat → 31 Mart).
- **Hatırlatma:** durum Gecikmiş (dönem günü geçti) / Zamanı geldi (hatırlatma penceresinde, bugün dahil) / Planlı / Duraklatıldı. Üst çubuktaki Periyodik düğmesinde ve Yeni fatura sayfasının üstünde zamanı gelen plan sayısı görünür.
- **Fatura hazırla:** sihirbazı plana göre doldurur (cari, kalemler, fiyat, not, para birimi; WOLVOX'ta cari/stok kodla aranır, yoksa açık hata) ve 4. adımda önizlemeyi açar. **Fatura kendiliğinden kesilmez**; kullanıcı her zamanki gibi "Faturayı kes" der (`AUTO_INVOICE=false` kuralı).
- **Dönem kapatma:** fatura WOLVOX'a yazılınca (prova modunda değil) sunucu dönemi kapatır ve planı sıradaki döneme ilerletir; (plan, dönem) başına tek kayıt olduğundan aynı dönem iki kez faturalanamaz. Kesimden önce dönem hâlâ planın sıradaki dönemi mi denetlenir (`RECURRING_STALE`). **Atla** dönemi faturalamadan kapatır (ör. fatura WOLVOX'tan elle kesildi); son fatura bilgisi korunur. Plan ilerletilemezse fatura yine de kesilmiştir, uyarı çıkar (dönemi "Atla" ile kapatın, yeniden kesmeyin).
- **Uçlar** (web `/web/api`, geçit `/gateway/v1`, PHP): `GET /recurring`, `GET /recurring/summary`, `POST /recurring` (yeni), `POST /recurring/<id>` (güncelle), `POST /recurring/<id>/delete`, `POST /recurring/<id>/skip`; fatura taslağında `recurring_plan_id` + `recurring_due`. Güncelle/sil POST'tur çünkü PHP geçidi ve cPanel yalnızca GET/POST geçirir.
- Kod: `Core/Recurring/RecurringPlan.cs` (dönem hesabı, doğrulama), `Core/Idempotency/SubmissionStore.Recurring.cs` (depo), `Api/Web/RecurringService.cs`; testler `RecurringTests.cs`.

## Güvenlik (internete açık)

| Katman | Uygulama |
|---|---|
| Port ayrımı | `/api/*` yalnızca `API_URLS` (localhost), arayüz yalnızca `WEB_URLS` portunda. Ayrım yerel porta göre yapılır, Host başlığına göre değil |
| HTTPS | Dışarıya düz HTTP ile açılırsa servis başlamaz. `WEB_CERT_PATH` (.pfx) ya da ters vekil/tünel arkasında `http://localhost:…` + `WEB_BEHIND_PROXY=true` (yalnızca localhost'tan `X-Forwarded-*`) |
| Giriş | PBKDF2-SHA256 (600.000), en az 12 karakter. **İki adımlı doğrulama** (TOTP, Authenticator; `WEB_REQUIRE_2FA=true` varsayılan, aynı kod iki kez kullanılamaz). 5 hatalı denemede 15 dk kilit. IP başına 5 dk'da 10 deneme. Hata nedeni dışarıya söylenmez |
| Oturum | `__Host-wolvox` çerezi (HttpOnly, Secure, SameSite=Strict). İşlemsiz 30 dk, mutlak 12 saat. Her istekte kullanıcı aktif mi ve güvenlik damgası değişti mi kontrol edilir (şifre/2FA değişimi ve pasifleştirme açık oturumları düşürür). Anahtarlar `data/keys` (DPAPI) |
| İstek | CSRF (`X-CSRF-TOKEN`). Deneme sınırları: kullanıcı başına dakikada 300 istek, yapay zekâya 20. CSP (`script-src 'self'`, satır içi betik yok), `X-Frame-Options DENY`, HSTS, `no-store` |
| Kayıt | `data/web.db` → `web_audit`: giriş (sonuç kodu), yapay zekâ (yalnızca mesaj uzunluğu), fatura (kullanıcı, external_id, WOLVOX/EDM no). Mesaj içeriği loglanmaz |

Öneri: arayüzü doğrudan port açmak yerine ters vekil ya da tünel (ör. Cloudflare Tunnel, IIS/nginx + Let's Encrypt) arkasında yayınlayın. WOLVOX sunucusunda yalnızca localhost portu dinlensin.

## Yapay zekâ

OpenAI uyumlu Chat Completions (`AI_BASE_URL/chat/completions`), JSON şeması (strict). Sağlayıcı şemayı desteklemezse `json_object` ve istemdeki şema ile tekrar denenir. `<think>` blokları ve ``` çitleri temizlenir.

- `.env`: `AI_API_KEY`, `AI_MODEL`, `AI_BASE_URL` (varsayılan OpenAI), `AI_TIMEOUT_SECONDS` (varsayılan 90), `AI_NO_THINK` (varsayılan true).
- **Süre (qwen3.8-27b ölçümü, 2026-10-02):** düz istek 2 sn; tam kural metniyle düşünme açıkken 4191 token / ~80 sn, `/no_think` ile 909 token / ~19 sn, sonuç aynı. Bu yüzden istemin sonuna `/no_think` eklenir (`AI_NO_THINK=false` ile kapatılır; OpenAI modellerinde etkisiz). Sağlayıcının yüküne göre 20–60 sn sürebilir.
- Gönderilen yalnızca kullanıcının mesajı ve bugünün tarihi; WOLVOX verisi gönderilmez. Mesajdaki talimatlar uygulanmaz.
- **Sağlayıcı:** Experiential Labs (`https://api.experientiallabs.ai/v1`), çok modelli bir aracı; listede `gpt-5.6-luna` (kullanıcının baştan istediği ChatGPT-5.6-luna), `qwen3.8-27b` ve diğerleri var. `.env`'deki `qwen3.8-27b` yapıştırılan örnek koddan geldi. Fatura mesajları (cari adı, ürün, fiyat) bu sağlayıcıya gider.
- **Süre (2026-10-03, aynı istek):** qwen3.8-27b parametresiz ~52 sn (yanıtın yanında ~10.000 karakter "düşünme"; `/no_think` kapatmıyor, `enable_thinking` 400), `reasoning_effort: low` ile 5–18 sn; **gpt-5.6-luna `low` ile ~2 sn**, sonuç kusursuz. `AI_REASONING_EFFORT` (varsayılan low) gönderilir; model tanımazsa parametresiz tekrar. Uygulama günlüğü her çağrıda süre ve token sayısını yazar (içerik yazılmaz).

## Kurulum

### SSL sertifikası (Let's Encrypt, ör. encryptssl.com)

Let's Encrypt sertifikası **alan adına** verilir (IP'ye değil) ve **90 gün** geçerlidir.

1. **Alan adı:** ör. `fatura.prodos.com.tr`. DNS'te **A kaydı** → servisin çalıştığı makinenin sabit dış IP'si.
2. **Doğrulama:** **DNS doğrulaması** seçin (alan adına `_acme-challenge…` TXT kaydı). HTTP doğrulaması 80 portunda `/.well-known/acme-challenge/` dosyası sunmayı gerektirir; servis bunu sunmaz.
3. **Dosyalar:** `certificate.crt` (sertifika), `private.key` (özel anahtar), `ca_bundle.crt` (ara sertifikalar) → sunucuda `config/certs/` klasörü (git dışı). Özel anahtar yalnızca bu sunucuda durur; e-posta/sohbetle paylaşılmaz. Site CSR yükleme seçeneği sunuyorsa anahtarı kendi makinenizde üretmek daha güvenlidir.
4. **`.env`:**

   ```
   WEB_ENABLED=true
   WEB_URLS=https://0.0.0.0:443
   WEB_CERT_PATH=config/certs/certificate.crt
   WEB_CERT_KEY_PATH=config/certs/private.key
   WEB_CERT_CHAIN_PATH=config/certs/ca_bundle.crt
   ```

   `.pfx` de olur: `WEB_CERT_PATH=config/certs/web.pfx` + `WEB_CERT_PASSWORD`. Sertifika dosyası `fullchain` ise `WEB_CERT_CHAIN_PATH` gerekmez.
5. **Ağ:** modem/güvenlik duvarında yalnızca **443** bu makineye yönlendirilir. `5080` (entegrasyon API'si) ve **`3050` (Firebird)** asla dışarı açılmaz. Not: Firebird 3050 bugün public IP'den erişilebiliyor (`docs/production-readiness.md` §port kapatma); arayüzü internete açmadan önce kapatılmalı.
6. **Yenileme (her ≤ 90 gün):** yeni dosyalar aynı adlarla `config/certs/` altına konur, servis yeniden başlatılır. Bitişe 21 gün kala servis günlüğünde uyarı ve arayüzde kırmızı "SSL sertifikası N gün sonra doluyor" etiketi çıkar. Süresi dolmuş sertifikayla servis başlamaz.

Doğrulama: servis günlüğünde "Web sertifikası <alan adı>, bitiş …" satırı; tarayıcıda `https://fatura.prodos.com.tr` kilit simgesi.

### Diğer `.env` ayarları

```
AI_API_KEY=...
AI_BASE_URL=https://api.experientiallabs.ai/v1
AI_MODEL=qwen3.8-27b
WOLVOX_CASH_NAME=PRODOS
```

Kullanıcılar (şifre ekrandan gizli sorulur; 2FA anahtarı yalnızca bir kez gösterilir):

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- web-user add muhasebe --name "Muhasebe"
```

Diğer: `web-user list | password <ad> | disable <ad> | enable <ad> | unlock <ad> | reset-2fa <ad> | audit [--limit 20] [--action login|invoice|ai_parse]`. `audit` başarısız girişlerin nedenini gösterir (`BAD_PASSWORD`, `BAD_CODE`, `NO_TOTP`, `LOCKED`, `INACTIVE`, `NO_USER`). Kullanıcı adını `<ad>` gibi köşeli parantezle yazmayın (PowerShell `<` işaretini komut sanır).

**Yerel geliştirme:** `WEB_URLS=http://localhost:8090` (vekil yok). Çerezler `__Host-`/Secure olmadan kurulur, çünkü CSRF sistemi HTTP'de Secure çereze izin vermiyor. Dışarıya açılınca HTTPS ya da vekil arkasında Secure çerez zorunludur.

## Yerel deneme (2026-10-02, WEB test DB, DRY_RUN)

- Giriş (şifre + 2FA): tamam. Servis yeniden başlayınca oturum korunuyor (`data/keys`).
- **Mesajdan doldurma:** "TEST_CARI'ye 2 adet TEST-STOK, adedi 120 TL KDV dahil, tarih dün, peşin ödendi" → TEST_CARI / ST06042 seçili, 2 adet, KDV hariç 100 TL, 01.10.2026, peşin → doğrudan 4. adım. Toplam 240,00 TL (birebir).
- **Elle 4 adım:** "test cari" araması TEST_CARI'yi buldu; fiyat "1.250,50" → 3 × 1.250,50 + %20 = 4.501,80 TL; "Faturayı kes" → DRY_RUN, kayıt `APPROVAL_REQUIRED` (deneme kaydı API `cancel` ile iptal edildi).
- Port ayrımı: web portundan `/api/*` ve API portundan arayüz → 404. Girişsiz `/web/api/*` → 401. CSP, X-Frame-Options, nosniff başlıkları var; `Server` başlığı yok.
- İlk cari/stok araması WOLVOX'tan listeyi yüklediği için birkaç saniye sürer; sonrası önbellekten gelir.
- Kapalı (peşin) fatura için `.env`'de `WOLVOX_CASH_NAME` gerekli. Yoksa 4. adımda "Plan kurulamadı" hatası çıkar, tutarlar yine gösterilir. Kasa: **PRODOS** (WOLVOX'taki tek KASA kartı, BLKODU 1; WEB 2025+ 1498 kasa hareketinin hepsi). Prova planında `CARIHR` tahsilatı ve `KASAHR` `KASA_ADI = PRODOS` ile kuruluyor.

## Görünüm

Aydınlık (gündüz) kurumsal tema; koyu tema yok (`color-scheme: light`). Dış yazı tipi/kütüphane yok (CSP). Masaüstünde iki sütun: solda "Mesajla doldur" + 4 adım (adım çubuğunda seçilen cari, kalem sayısı, tarih); sağda yapışkan **Fatura özeti** (cari, belge türü, tarih, ödeme, kalem, toplam: 4. adımdan önce tahmini, sonra WOLVOX hesabı) ve **Son kesilenler** (durum rozetleri). Ürünler başlıklı tablo; 4. adım fatura kâğıdı görünümünde önizleme. Giriş sayfası: solda marka paneli, sağda form. 1080 px altında tek sütun, 820 px altında satırlar alt alta, 680 px altında sade üst çubuk.

Statik dosyalar `Cache-Control: no-cache` ile sunulur: güncellemeden sonra tarayıcı eski CSS/JS'i kullanmaz (ETag ile doğrular, değişmediyse 304).

## Kod

- `src/Wolvox.Invoice.Api/Web/`: `WebSetup` (DI, ara katmanlar, uçlar), `WebOptions`, `WebInvoiceService` (+ `WebInvoiceMapper`), `AiInvoiceParser`.
- `src/Wolvox.Invoice.Api/wwwroot/`: `index.html`, `login.html`, `js/app.js`, `js/login.js`, `css/app.css`.
  - Bu dosyalar PHP sürümüyle ortaktır; yollar görelidir.
  - Sunucu adresleri `<meta name="kf-api|kf-login|kf-home">` etiketlerinden okunur: .NET'te `web/api`, PHP'de `api.php?r=`.
  - Arayüz değişince PHP paketi yeniden üretilir: `scripts\php\package.ps1`.
- `Web/GatewayOptions.cs`, `Web/GatewaySetup.cs`: PHP geçidi (`/gateway/v1`). Ayrıntı: [../php/kolay-fatura/README.md](../php/kolay-fatura/README.md).
- `src/Wolvox.Invoice.Core/Auth/`: `PasswordHasher`, `Totp`, `WebUserStore`. `Core/Text/TurkishSearch`. `Adapters.Wolvox/WolvoxDirectory`.
- `InvoiceApiService.PreviewAsync`: önizleme (geçici depo, yazım yok).
- Uçlar (`/web/api`): `GET csrf`, `POST login`, `POST logout`, `GET me`, `GET customers?q=`, `GET stocks?q=`, `POST parse`, `POST preview`, `POST invoices`, `GET invoices/recent` (son 5), `GET invoices?from=&to=[&include=wolvox]` (Faturalar sayfası), `GET invoices/{id}/pdf` (`WEB-…` ya da `WX-<BLKODU>`), `POST cards/customers[/preview]`, `POST cards/stocks[/preview]` (Cari ekle / Stok ekle; `Web/WebCardService.cs`, `Adapters.Wolvox/Write/CardWriteService.cs`, `CardPlanBuilder.cs`, `Core/Cards/CardRequests.cs`).
- Testler: `tests/Wolvox.Invoice.Tests/CardTests.cs` (kart doğrulama ve planı), `WebTests.cs` (TOTP RFC 6238 vektörleri, kilit/damga, Türkçe arama, KDV dahil çevirme, yapay zekâ yanıtı, güvensiz ayar reddi).

**Cari ekle / Stok ekle düzeni (2026-10-10, kullanıcı isteği "yana genişlesin, mobil/tablet uyumlu"):** formlar sayfa genişliğini kullanır (eski 880 px sınırı kaldırıldı); sütun sayısı formun kendi genişliğine göre (`.card-form` container query): ≥ 980 px 4 sütun (Cari: ünvan · VKN · vergi dairesi / adres · il · ilçe / telefon · e-posta · e-belge türü; Stok: ad · barkod · KDV / fiyat satırı), 560–980 px 2 sütun, < 560 px tek sütun (fiyat seçicileri tam genişlik). Kontrol özeti geniş ekranda 2 çift sütun. Üst çubuktaki durum rozetleri ≤ 900 px'te gizli (tablette alt alta dizilip çubuğu uzatıyordu). 1600 / 768 / 375 px'te ölçüldü: taşma yok.

**Rapor (`#rapor`, 2026-10-10; kullanıcı isteği: satışlar Kolay Fatura + WOLVOX birlikte, alışlar, muhasebeye Zirve uyumlu döküm):** üst çubukta "Gelen Faturalar"ın yanında. **Kaynak tek: WOLVOX** (`Adapters.Wolvox/Reports/InvoiceReportReader.cs`, READ ONLY: `FATURA` + `CARI` + `FATURA_KDV` + `FATURA_KUR`; silinmişler hariç); Kolay Fatura'dan yazılanlar entegrasyon deposundan etiketlenir ("Kolay Fatura", "Kolay Fatura (alış)", "API", diğerleri "WOLVOX"). Fatura türleri 001'de stok/cari yönünden doğrulandı (`scripts/discovery/report-invoice-kinds.sql`, `report-kind2.sql`): **giden** = satış (`FATURA_DURUMU` 1 ve 3) + alıştan iade (6); **gelen** = alış (5) + **satıştan iade (2)** (stok giriş + cari alacak, carileri müşteri, numara müşterinin iade e-faturası). Filtre: fatura tarihi aralığı (en fazla 366 gün, varsayılan bu ay; Bu ay / Geçen ay / Bu yıl), Tümü / Giden / Gelen. Ekran: tür başına özet kartı (adet, matrah, KDV, toplam, tevkifat), KDV oranı dökümü (%0/%1/%10/%20/diğer; beyanname kontrolü), fatura listesi (tarih + tür, numara + belge türü/e-belge durumu, cari + VKN, tutar, kaynak; iptaller soluk, toplama girmez). Numara: giden faturada GİB numarası (`EFATURA_FATURANO`, yoksa `FATURA_NO`), gelen faturada tedarikçinin numarası; AF iç numarasıyla girilmiş alış için uyarı (muhasebe tedarikçinin numarasını ister). Uçlar: `GET /reports/invoices?from=&to=&kind=giden|gelen` (JSON), `GET /reports/invoices/zirve?…` (.xlsx; web, geçit, PHP ikili aktarım; kullanıcı başına dakikada 20).

**Zirve Excel** (`Web/InvoiceReportService.cs`, `Web/SimpleXlsx.cs` — ek kütüphanesiz .xlsx): Zirve'nin "Genel Muhasebe → Fatura Excel" aktarımı sütunları kendi **tanım tablosunda numarayla eşler** (sütun sırası serbest; tarih noktalı olmalı; evrak türü sütunuyla satış/alış aynı dosyada ayrılabilir — Zirve blogu "Zirve Masaüstünde Fatura Excel Aktarımı"). Bu yüzden **sabit sütunlu** tek sayfa ("Sayfa1"), bir satır = bir fatura, iptaller hariç: A Tarih (gg.aa.yyyy metin) · B Evrak Türü (Satış Faturası / Alış Faturası / Alıştan İade Faturası / Satıştan İade Faturası) · C Evrak No · D Cari Adı · E VKN/TCKN · F Vergi Dairesi · G Belge Türü (e-Fatura / e-Arşiv / Kağıt / e-Belge) · H ETTN · I Matrah %0 · J Matrah %1 · K KDV %1 · L Matrah %10 · M KDV %10 · N Matrah %20 · O KDV %20 · P Matrah Diğer · Q KDV Diğer · R Tevkifat · S Toplam Matrah · T Toplam KDV · U Genel Toplam · V Para Birimi · W Döviz Tutarı · X Kur · Y Cari Kodu · Z Kaynak · AA WOLVOX Kayıt No · AB Not. Tutarlar TL, 2 hane, sayı hücresi. Muhasebeci Zirve'de bir kez tanım tablosunu (sabit tanımlar A/C/D/E, evrak türü sütunu B, matrah/KDV sütun çiftleri ve hesap kodları) kurar; sonraki aylarda aynı tanımla aktarır. Yerelde 001 salt okunur denendi: Eylül 2026 59 fatura (58 satış: 38 e-Fatura, 9 e-Arşiv, 11 kâğıt; 1 alış = 16013 AF iç numarası uyarısı), 0,5 sn, .xlsx 12,7 KB. **Zirve'de deneme aktarımı muhasebeci tarafından yapılmadı** (ilk ay kontrol edilmeli). Düzen: 1440/1024/telefon ölçüldü (telefonda satırın matrah/KDV ayrıntısı gizli).

**Giriş iki adımlı ekran (2026-10-10, kullanıcı isteği):** doğrulama kodu bölümü (Authenticator / WhatsApp seçimi, kod alanı) yalnızca kullanıcı adı + şifre girilip **"Devam"** denince görünür; kullanıcı adı ve şifre o adımda salt okunur, "← Kullanıcı adı / şifreyi değiştir" ile geri dönülür. **Sunucu doğrulaması değişmedi:** ilk adımda sunucuya gidilmez, her şey son adımda tek istekte doğrulanır (şifrenin doğru olduğu koddan önce açığa çıkmaz; kodsuz deneme hatalı giriş sayılıp hesabı kilide yaklaştırmaz). Hatalı girişte genel mesaj, şifre silinir, ilk adıma dönülür. 2FA zorunlu değilse (`/csrf` → `totp:false`; .NET `WEB_REQUIRE_2FA`, PHP `requireTotp`) kod adımı hiç çıkmaz, düğme doğrudan "Giriş yap". Yerelde iki modda denendi.

**E-posta ile giriş kodu (2026-10-10, kullanıcı isteği: kod fatura@prodos.com.tr'den kullanıcının e-postasına; yalnızca PHP sitesi):** giriş 2. adımında Authenticator / WhatsApp / **E-posta** (sunucu `/csrf` → `email:true` bildirirse; .NET'te görünmez). `POST /login/email` (kullanıcı adı + şifre doğrulanır → 6 haneli kod `login_otps`'a özetiyle → `Mailer` ile gönderilir; WhatsApp'la aynı kurallar: 5 dk, 5 deneme, 60 sn bekleme, kullanıcı başına saatte 5, IP başına saatte 10), `POST /login` `method:"email"`. `Mailer` (`php/kolay-fatura/src/Mailer.php`, kütüphanesiz): kimlik doğrulamalı SMTP (465 SSL / 587 STARTTLS, sertifika doğrulanır) ya da `MAIL_TRANSPORT=mail`. Gönderen MX/SPF'e göre `prodos.com.tr` postası hosting'de (cPanel). Adres `users.email` (PHP `kf-user email`, .NET `web-user email`). Testler: PHP 108/108 (sahte SMTP sunucusuyla uçtan uca gönderim + reddedilen alıcı; `tests/fake_smtp.py`), .NET `EmailLoginTests`. **Gerçek posta kutusuyla denenmedi** (SMTP şifresi kullanıcıda).

