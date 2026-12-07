# Uzaktan Destek paneli entegrasyonu

Panel, bir firmanın aylık destek dökümünü Mila'ya **onay bekleyen taslak** olarak gönderir; Mila'da onaylanır; panel durumu Mila'dan okur. WOLVOX'a ve EDM'ye dokunan tek yer Mila'dır. Yazım yeni bir yol açmaz: onay mevcut `ApproveAsync` akışıdır (aynı `WriteGuard`, `DRY_RUN`).

**Durum (2026-11-27):** arka uç kodlandı (`uzaktan-destek` dalı). Arayüz yok. Canlıya kurulmadı.

- .NET testleri (Linux / WSL; Windows'ta Uygulama Denetimi engelliyor): **844'te 843 geçti**, yeni 40 testin tamamı dahil. Kalan `ModuleTests.Menu_baglantilari…` değişiklik öncesi `c5fac96`'da da başarısız (804'te 803).
- Gerçek servis denemesi (iki şirket, sahte WOLVOX adresi, `DRY_RUN`): panel kapısı ve personel uçlarında 28 denetim geçti.
- PHP testleri 155 geçti, JS testi geçti. PHP'deki yeni `/uzd` yönlendirmesi uçtan uca denenmedi; `tests/real-stack` ve `tests/ui-harness` çalıştırılmadı.
- **Gerçek WOLVOX, EDM ve panelle hiç denenmedi.** `ReadInvoiceDetailsAsync` sorgusu gerçek Firebird'de çalıştırılmadı.

Sözleşmenin tamamı panel deposundadır: `plan/mila-sozlesme_v1_2026-11-27.md`.

## Parçalar

| Dosya | İçerik |
|---|---|
| `Core/Partner/UzdContract.cs` | Gövde modeli, `external_id`, doğrulama, `X-Sent-At`, iç fatura isteğine dönüştürme |
| `Core/Partner/UzdState.cs` | Durum, `releasable`, EDM sınıflaması, uyarılar (saklanmaz, türetilir) |
| `Core/Idempotency/SubmissionStore.Partner.cs` | `uzd_records`, `uzd_lines` (talep ↔ `FATURAHR.BLKODU`); tablolar kendiliğinden oluşur |
| `Api/Partner/UzdService.cs` | Taslak alma, durum, onay, ret |
| `Api/Partner/UzdBackend.cs` | WOLVOX / EDM salt okunur erişim ve mevcut fatura akışı |
| `Api/Partner/PartnerSetup.cs` | Panel kapısı (ayrı port + anahtar), uçlar |

## Sunucu ayarları (`.env`; değerler depoya yazılmaz)

| Anahtar | Anlamı |
|---|---|
| `PARTNER_ENABLED` | `true` olmadıkça kapı kapalı (varsayılan) |
| `PARTNER_URLS` | Varsayılan `http://localhost:9092`; yalnız localhost, dışarıya tünelle |
| `PARTNER_API_KEY` | En az 32 karakter; `API_KEY` ve `GATEWAY_API_KEY`'den farklı |
| `PARTNER_COMPANY` | Panelin varsayılan şirketi; boşsa servisin varsayılan şirketi |
| `PARTNER_COMPANIES` | Panelin seçebileceği şirketler (`001,007`). Boşsa şirket seçimi yok |
| `PARTNER_UZD_STOCK_CODE` | "Uzaktan Destek" hizmet stok kartının kodu (şirket başına; diğer şirkette `COMPANY_<kod>_` önekiyle, **miras alınmaz**) |
| `PARTNER_UZD_VAT_RATE` | KDV oranı (şirket başına, miras alınmaz) |

## Şirket seçimi (2026-11-28)

- `GET /partner/v1/uzd/companies` → `[{code,name,default,ready}]` (varsayılan başta; `ready`: şirket açılabiliyor ve stok kodu + KDV tanımlı). `PARTNER_COMPANIES` yoksa **404** (panel seçimi gizler).
- Taslak gövdesinde isteğe bağlı `company`; yoksa varsayılan şirket. İzinsiz kod 422 `COMPANY_NOT_ALLOWED`. `company` içerik özetine girmez.
- `external_id` ilk gittiği şirkete kalıcı: başka şirkete aynı kimlik 409 `DUPLICATE_REQUEST`.
- Dönem koruması tüm şirketlerde (`UzdHub`): herhangi birinde serbest olmayan kayıt varsa 409; izinli bir şirket sorulamıyorsa 503. Yeni sürüm kabul edilince diğer şirketteki serbest eski kayıtlar da kapanır.
- Durum sorgusunda şirket gerekmez; cevap öğelerinde ve alım cevabında `company` döner. İzinli bir şirket sorulamazken bulunamayan kimlik için `found:false` yerine 503.
- İzinli şirketlerin hepsinde **Uzaktan Destek** ekranı açılır (sağ üstten şirket seçilir); ayrıntı bandında ve onay kutusunda şirket adı yazar. Onay o şirketin WOLVOX / EDM ayarlarıyla yapılır.
- Bir şirket listeden çıkarılırken onda açık taslak bırakılmamalı.
- Doğrulama: .NET 883/884 (kalan eski `ModuleTests` menü testi); gerçek servis, iki şirket, sahte WOLVOX ayarı: panel uçları ve 007 ekranı (tarayıcı). **007'de gerçek yazım hiç denenmedi**; ilk canlı 007 onayı birlikte yapılmalı.

Stok kodu ya da KDV tanımsızsa alım `PARTNER_NOT_CONFIGURED` ile durur.

## Uçlar

- Panel (`X-Partner-Key`): `POST /partner/v1/uzd/invoices` (`X-Sent-At` zorunlu), `POST /partner/v1/uzd/invoices/status`.
- Personel (web `/web/api`, geçit `/gateway/v1`, PHP `api.php`): `GET /uzd/invoices`, `GET /uzd/invoices/{id}`, `POST …/approve` (`content_hash`, `confirm_not_in_wolvox`), `POST …/reject` (`reason`).
- Panel onay, ret, silme yapamaz. `API-UZD-` öneki `/api/v1`'de reddedilir.
- Faturalar listesinde kaynak `UZAKTAN_DESTEK`, `source_label` "Uzaktan Destek · Kasım 2026".

## "Faturalandı" tanımı (kullanıcı kararı 2026-11-27)

Akış: panel → Mila'da onay bekler → sorumlu kişi onaylar → WOLVOX + EDM **taslağı** → EDM portalından "Gönder". `invoiced` yalnız resmi numara **ve** EDM `sent` / `rejected` iken; numaralı taslak, silinmiş taslak ve belirsiz durum `numbered_not_sent`.

## İlk sürüm sınırları

- Döviz takipli cari ve kamu kurumu carisi alımda ve onayda açık hatayla durur (kullanıcı onayı bekliyor).
- EDM durumları gerçek kayıtlarla doğrulandı (2026-11-27, salt okunur): `LOAD`→taslak, `SEND` / `ACCEPTED`→gönderildi, `REJECTED`→alıcı reddi, `CANCELLED`→iptal/silinmiş (hepsi "- SUCCEED"). GİB kodu başlıkta -1; GİB sonucu ayrıca bilinmiyor. Gönderilmiş faturanın iptali ile silinen taslak aynı metni veriyor.
- Yazımı başarısız kayıt kendiliğinden serbest kalmaz: personel WOLVOX'u kontrol edip yeniden dener ya da reddeder.
- Faturaya WOLVOX'tan gönderim yapılıp durum hiç sorulmadan kayıt kalıcı silinirse EDM'deki belge Mila'dan izlenemez.
- Dolar takipli cari desteklenir (fatura TL, onayda kur zorunlu; kullanıcı kararı 2026-11-27); dolar dışı döviz ve kamu carisi açık hata.
- Yok: cari arama ucu (2. aşama).

## Arayüz (2026-11-27)

Menü **Uzaktan Destek** (`#uzaktan-destek`, modül `uzaktan-destek`; yalnız panelin bağlı olduğu şirkette, `/me`/`/config` → `uzd`): onay bekleyen / dikkat / tümü listesi, ayrıntı bandı, kalemler ve toplamlar, dolar carisinde TCMB ön dolgulu kur, sayfa içi onay, gerekçeli ret, "EDM'ye yeniden dene", PDF, menü rozeti. Faturalar listesinde rozet + "Yalnız Uzaktan Destek" süzgeci.

Deneme: yalıtılmış PHP sitesi + gerçek servis (`DRY_RUN`, WEB), Chrome ile 16/16 denetim (giriş, rozet, onay provası, kur engeli, ret, süzgeç, dar ekran, konsol hatası yok). Gerçek yazımlı onay arayüzden denenmedi (komutla denendi).

## Kalem düzenleme (2026-11-27)

Yalnız **onay bekleyen** taslakta, **Kalemleri düzenle**: açıklama, tutar, kalem çıkarma, seçilenleri ya da tümünü birleştirme, panel kalemlerine dönme. Toplam değişirse ya da talep çıkarılırsa gerekçe zorunlu. Yeni talep eklenemez.

- Uç: `POST /uzd/invoices/{id}/lines` (`content_hash`, `lines[{ticket_nos,title,amount_kurus}]`, `reason`). Yalnız depoya yazar; kalemler onayda fatura isteğine uygulanır (stok, KDV, adet 1 aynı).
- Panel gövdesi değişmez; düzenleme `uzd_adjustments` tablosunda (kendiliğinden oluşur). Düzenleme `content_hash`'i değiştirir: eski ekrandan onay reddedilir.
- Panele `adjustment` alanı döner (sözleşme 5.3). **Panel bu alanı işlemeden canlıda tutar değiştirme / talep çıkarma kullanılmamalı.**
- Doğrulama: .NET 866/867 (kalan eski `ModuleTests` menü testi), PHP 155/155, yalıtılmış PHP sitesi + gerçek servis (`DRY_RUN`, WEB) üzerinde Chrome 21/21. Düzenlenmiş kalemle **gerçek yazım denenmedi** (birim testi sahte yazımla).

## Otomatik yenileme (2026-11-28)

Uzaktan Destek listesi / ayrıntısı, menü sayacı ve Faturalar sayfası sayfa yenilemeden güncellenir.

- Uç: `GET /uzd/changes` → `{pending, stamp}` (web, geçit, PHP). Arayüz görünür sekmede 8 sn'de bir sorar; damga değişince açık ekranı sessizce yeniden okur. Sekme arka plandayken durur; hata olursa aralık 60 sn'ye kadar uzar.
- Açık düzenleme / onay / ret formu ezilmez: "Bu kayıt siz bakarken değişti" uyarısı çıkar.
- Yoklama oturumu uzatmaz (PHP `seen_at`, .NET kayan çerez; `X-KF-Auto` başlığı) ve 401'de girişe yönlendirmez. İşlemsizlik süresi dolunca yoklama durur.
- WOLVOX: sık sorgularda (yoklama ve panelin `refresh:false` durum sorgusu) kayıt başına en sık 30 sn. Elle açılan liste / ayrıntı her zaman okur.
- EDM: onaydan sonraki 24 saat içinde gönderim bekleyen kayıt 2 dk'da bir, diğerleri 15 dk. EDM hatasında 60 sn beklenir (`refresh:true` beklemez).
- Mila ekranı yoklaması yalnız sonucu değişebilecek kayıtları tazeler (faturalandı ve serbest kayıtlar hariç; onlar sayfa açılınca ya da panel sorunca güncellenir).
- Arka planda zamanlayıcı yok: Mila ekranı ve panel kapalıyken WOLVOX / EDM sorulmaz.
- Doğrulama: .NET 871/872 (kalan eski `ModuleTests` menü testi), PHP 158/158, gerçek servis + web arayüzü (sahte WOLVOX ayarı) üzerinde Chrome 31/31. **Denenmedi:** PHP sitesi üzerinden tarayıcıda uçtan uca, canlı WOLVOX / EDM ile, yazılmış fatura durum değişiminin ekrana yansıması (birim testi sahte WOLVOX / EDM ile).

## Ödeme durumu (2026-12-05; canlıda: sunucu 20261205-2225, commit yok)

Durum cevabındaki her öğeye `payment` eklendi (Wolvox'a yazılmamışsa `null`). Salt okunur; WOLVOX'a yazmaz.

```json
"payment": { "state": "partial", "basis": "account_balance", "paid_kurus": 100000, "remaining_kurus": 200000,
             "checked_at": "2026-12-05T10:05:00+03:00", "check_failed": false }
```

- `state`: `paid` · `partial` · `unpaid` · `unknown` · `not_applicable` (WOLVOX'ta silinmiş / iptal). Panel tanımadığı değeri `unknown` saymalı.
- `basis`: `closed_invoice` (peşin fatura, WOLVOX'ta bağlı) · `account_balance` (hesap) · `none`.
- `check_failed:true`: cari okunamadı; değerler son başarılı kontrolden.

**WOLVOX tahsilatı faturaya bağlamıyor.** "Ayrıntılı hareket raporu → tahsilat yap" ile girilen kayıtta da bağlantı alanı boş (001 `CARIHR` 27343, salt okunur); `CARI_MANUEL_YASLANDIRMA` 001 ve 007'de boş. Bu yüzden kural (kullanıcı kararı 2026-12-05):

1. Kapalı fatura ödemesi (`FTK_<fatura>`) yalnız kendi faturasına sayılır.
2. Kalan alacaklar carinin borçlarından **en eskisinden** başlayarak düşülür (`CARIHR.TARIHI`, sonra BLKODU; vade değil).
3. Fatura borcu = `ENTEGRASYON='FTO_<fatura>'` satırı; yoksa `unknown`.
4. Çek için ayrı kural yok (şimdilik dikkate alınmıyor): caride alacak görünen her tutar sayılır.
5. **TL hesabı ile döviz hesapları ayrıdır.** `DOVIZ_HES_ISLE=1` olan hareket döviz hesabındadır (hesap = `CARIHR.DOVIZ_BIRIMI`, tutar `DVZ_BTUT` / `DVZ_ATUT`); diğer her hareket TL hesabındadır (`KPB_BTUT` / `KPB_ATUT`). `KPBDVZ` ve `DOVIZ_KULLAN` hesabı belirlemez. Fatura hangi hesaba işlendiyse 1-2. kurallar yalnız o hesapta, o hesabın biriminde uygulanır. Döviz hesabındaki faturada `paid_kurus` / `remaining_kurus`, kalanın faturanın TL tutarına oranıdır (güncel kur kullanılmaz).
6. `unknown` kalanlar: faturanın borç satırı ya da döviz tutarı yok; kapalı fatura ödemesi diğer hesaba işlenmiş; döviz faturasında caride birimi boş döviz hareketi var.

Kural 5'in doğrulaması (001, salt okunur, 2026-12-05): WOLVOX "Hızlı Cari Arama" hesap bakiyeleriyle PBE1314 (TL 238.274,9705 · $ 0) ve CR0388 (TL 118.833,1050 · $ 984,00) tuttu; `KPBDVZ`'ye göre ayıran kural tutmadı. 007'de ve € hesabında ekran karşılaştırması yapılmadı.

Sınır: hesap bir tahmindir; müşteri eski borcu dururken yeni faturayı ödediyse yeni fatura ödenmemiş görünür. Bir hesaptaki fazla ödeme diğer hesabın borcunu kapatmaz (WOLVOX ekranındaki ayrım).

Okuma, durum sorgusunun WOLVOX okumasıyla birlikte yapılır (kayıt başına en sık 30 sn): faturanın carisinin silinmemiş tüm `CARIHR` satırları (`WolvoxWriteContextReader.ReadInvoiceLedgersAsync`). Saklama: `uzd_records.payment_*` (kendiliğinden eklenir). Mila ekranında gösterilmez. Doğrulama: .NET 939/940 (kalan eski `ModuleTests` menü testi); **sorgu gerçek WOLVOX'ta henüz çalıştırılmadı.**

## Cari listesi eşitleme (2026-11-28)

Panel, WOLVOX carilerinin tamamını Mila'dan çeker. Yön tek: WOLVOX → panel; Mila yalnız okur.

- `POST /partner/v1/cari/snapshot` (panel kapısı; `X-Partner-Key`, `X-Sent-At` zorunlu). İstek: `company`, `known_hash`, `snapshot_id`, `page`, `size` (1-1000, varsayılan 1000).
- Değişiklik yoksa `{company, unchanged:true, hash, source_id, taken_at}`; varsa `{…, unchanged:false, snapshot_id, total, page, pages, size, items:[{id, code, name, tax_number, tc_number, active, deleted}]}`. İl, telefon, e-posta, adres, bakiye gitmez.
- 1. sayfa (`snapshot_id` yok) WOLVOX'u okur; sonraki sayfalar aynı görüntüden, 10 dk (şirket başına en çok 2 görüntü bellekte). Süresi dolan / bilinmeyen kimlik 409 `SNAPSHOT_EXPIRED`.
- Hatalar: 400 `VALIDATION_ERROR` / `REQUEST_EXPIRED`, 401, 404 (uç kapalı), 422 `COMPANY_NOT_ALLOWED`, 429, 503 `WOLVOX_UNAVAILABLE` / `COMPANY_UNAVAILABLE`. Boş liste 503.
- Açma (sunucuda `scripts\panel-cari-ayari.ps1`): `.env` `PARTNER_CARI_COMPANIES=001,007`; kodlar `PARTNER_COMPANIES` içinde olmalı (değilse yalnız o şirket 422, açılışta günlük uyarısı). Boşsa uç yok (404).
- Panel anahtarı bu uçla iki şirketin tüm cari listesini (şahıslarda TC kimlik no dahil) okuyabilir. Günlüğe yalnız sayı yazılır.
- Doğrulama: .NET 895/896 (kalan eski `ModuleTests` menü testi); canlı WOLVOX'ta salt okunur çalıştırma (001: 7061 kart, 007: 7042; 8'er sayfa, en büyük sayfa 142 KB, geliştirici bilgisayarından ilk okuma 3-9 sn; sunucuda ölçülmedi); gerçek serviste HTTP davranışı (sahte WOLVOX ayarı).

## Numarayla cari sorgusu (2026-12-01)

Toplu listenin yerini alır: panel yalnız bildiği vergi / T.C. numaralarının kartlarını alır; panel sunucusu ele geçirilse de liste toplu çekilemez. Sözleşme: panel deposunda `plan\mila-cari-sorgu-istegi_v1_2026-11-30.md` + aşağıdaki Mila önerileri (panel kabul etti).

- `POST /partner/v1/cari/lookup` (panel kapısı; `X-Partner-Key`, `X-Sent-At` zorunlu). İstek: `{company, numbers}`; 1-50 farklı, kontrol basamağı geçerli VKN (10) / TCKN (11). Biri geçersizse 400 ve sonuç yok; hata metni numarayı yazmaz (`numbers[2]`).
- Cevap: `{company, source_id, taken_at, results:[{number, truncated, items:[{id, code, name, tax_number, tc_number, active, deleted}]}]}`; istek sırasıyla her numara bir kez. Eşleşme `VERGI_NO` ya da `TC_KIMLIK_NO`'nun rakamları tam eşitse. Pasif / silinmiş kartlar dahil, silinmemiş + aktifler önde; 50'den fazlası kesilir (`truncated`).
- Numara SQL'e girmez: `CARI` salt okunur tam okunur, bellekte süzülür. Boş tablo 503 (kart yok sayılmaz). `source_id` toplu liste ucuyla aynı.
- Sınırlar: dakikada 30 istek (ortak 60'ın içinden), 429 `RATE_LIMITED`; son 24 saatte 2000 **farklı** (şirket, numara) çifti, tekrar sorgu düşmez, aşan istek bütünüyle 429 `QUOTA_EXCEEDED`; ikisinde de `Retry-After`. Sayaç bellekte (servis yeniden başlayınca sıfırlanır). Hatalı / okunamayan istek kotadan düşmez.
- Günlük: şirket, sorulan ve kartı bulunan numara sayısı; numara ve ad yazılmaz. Kota dolunca `UYARI cari sorgu kotası doldu` satırı (saatte en çok bir). Ekranda uyarı yok (kullanıcı kararı).
- Açma (sunucuda `scripts\panel-cari-sorgu-ayari.ps1`): `.env` `PARTNER_CARI_LOOKUP_COMPANIES=001,007` (kodlar `PARTNER_COMPANIES` içinde olmalı); boşsa uç yok (404). İsteğe bağlı `PARTNER_CARI_LOOKUP_DAILY_LIMIT`.
- Geçiş sırası: bu uç yayınlanır → panel sorguya geçip sakladığı listeyi temizler → sunucuda `scripts\panel-cari-ayari.ps1 -Kapat` → `X-Partner-Key` ve Cloudflare Access service token yenilenir (öneri: Access'te panel sunucusu IP kısıtı). Güvenlik amacı ancak son iki adımdan sonra sağlanır.

## Yeni cariler (2026-12-02)

Panelden gelen firmanın WOLVOX'ta kartı yoksa taslak "cari bekliyor" durumunda Mila'daki Uzaktan Destek → **Yeni cariler** sekmesine düşer. Kullanıcı kararları (2026-12-01/02): sayfa Mila'nın Uzaktan Destek bölümünde; kart, personel eksikleri tamamlayıp **Kaydet** deyince otomatik açılır (ayrı "Cari aç" / onay adımı yok); döviz Mila'daki mevcut kart ayarı (dolar takipli, onayda kur zorunlu). Panel ek alan göndermez: mevcut `customer {tax_id, name, wolvox_code}` yeter.

- Alım: kart yok + `wolvox_code` boş → 422 `CUSTOMER_NOT_FOUND` + `customer_pending: true`. Durumda `state=failed`, `releasable=false`, `customer_pending=true` (dönem kilitli; yeni revizyon 409). Depoda ayrı işaret `CUSTOMER_PENDING` (yalnız Mila içi): bu sürümden önce "cari bulunamadı" ile kalmış eski kayıtlar bekleyen sayılmaz, serbest kalır.
- Numarada pasif kart: 422 `CUSTOMER_PASSIVE`; kart var ama eşleşmiyor: 422 `CUSTOMER_MISMATCH`; ikisi de serbest (kart Mila'dan aktife alınır ya da numara düzeltilir, panel yeniden gönderir).
- Mila: `POST /uzd/invoices/{id}/customer` (personel; web + PHP geçidi). Gövde: `name, tax_office, address, city, district, phone?, email?`; numara kayıttan gelir, formdan değiştirilemez. Kart "Cari ekle" ile **aynı** servisten açılır (doğrulama, GİB canlı e-Fatura / e-Arşiv ayrımı, `WOLVOX_ALLOW_CARD_WRITE` + `WriteGuard`, DRY_RUN'da prova). Ardından saklanan taslak yeniden değerlendirilir → `pending_approval`. Kart açıldı ama taslak düşmediyse cevapta `invoice` altında neden yazar.
- `POST /uzd/invoices/{id}/recheck`: kart WOLVOX'ta elle açıldıysa taslağı yeniden değerlendirir; kart hâlâ yoksa ya da WOLVOX sorulamıyorsa taslak bekler durumda kalır.
- Cari bekleyen taslak Mila'da **reddedilebilir** (rejected + serbest; panel yeni revizyon gönderir). Menü rozeti onay + cari bekleyenleri sayar.
- Mükerrer koruması (aynı iş): "Cari ekle" kontrolü artık VKN / TCKN'yi hem `VERGI_NO` hem `TC_KIMLIK_NO`'da arar, boşlukları yok sayar ve pasif kartı da görür (001'de 215 kartta TC numarası yalnız `VERGI_NO`'da; eskiden ikinci kart açılabiliyordu). Eşleştirmedeki "birden çok cari" iletisi kart kodu + ünvan yazar.
- WOLVOX gerçekleri (001, salt okunur): `CARI`'de yalnız `BLKODU` ve `CARIKODU` zorunlu; vergi dairesi / adres / il / ilçe zorunluluğu Mila formunun kuralıdır (e-belge alıcı adresi gönderim anındaki karttan alınır, 2025'ten beri il / ilçesi boş cariye gönderilmiş e-belge yok).
- Sunucuda gerekli: `WOLVOX_ALLOW_CARD_WRITE=true` (şirket başına `COMPANY_<kod>_`). Kapalıysa form hata verir, kart açılmaz.
- Testler: `UzdTests` (YeniCari_*, MukerrerCari_*). Gerçek yazım henüz denenmedi: ilk kart yedek + açık onayla.

## Canlıya almadan önce

1. `tests/real-stack` çalıştırılmalı (PHP yönlendirmesi dahil).
2. Gerçek yığın denemesine panel kapısı eklenmeli.
3. Test şirketinde uçtan uca deneme (yedek + açık onay); test taslakları EDM'den silinir.
4. Sunucu paketi → hosting → Cloudflare tünel adı ve Access service token → panel ayarı.
