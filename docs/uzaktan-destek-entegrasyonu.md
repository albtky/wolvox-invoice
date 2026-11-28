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
| `PARTNER_COMPANY` | Faturayı kesecek şirket; boşsa varsayılan |
| `PARTNER_UZD_STOCK_CODE` | "Uzaktan Destek" hizmet stok kartının kodu (şirket başına; diğer şirkette `COMPANY_<kod>_` önekiyle) |
| `PARTNER_UZD_VAT_RATE` | KDV oranı (şirket başına) |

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

## Canlıya almadan önce

1. `tests/real-stack` çalıştırılmalı (PHP yönlendirmesi dahil).
2. Gerçek yığın denemesine panel kapısı eklenmeli.
3. Test şirketinde uçtan uca deneme (yedek + açık onay); test taslakları EDM'den silinir.
4. Sunucu paketi → hosting → Cloudflare tünel adı ve Access service token → panel ayarı.
