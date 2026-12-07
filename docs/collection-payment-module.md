# Cari tahsilat / tediye modülü (2026-10-23)

Kolay Fatura → "Tahsilat" sayfası: bağımsız cari **tahsilat** (müşteriden kasaya) ve **tediye** (tedarikçiye kasadan), TL ve döviz.
Kapsam kullanıcı kararıyla yalnızca **kasa** (banka, çek/senet, kredi kartı yok). Kur TCMB döviz satış, elle düzeltilebilir (alış = satış = kur).

## 1. WOLVOX kayıt modeli (001 + 007 gerçek kayıtlarla doğrulandı, salt okunur)

Bağımsız hareket = `CARIHR` (ISLEM_TURU 3, ENTEGRASYON boş) + ona bağlı `KASAHR` (BLCHKODU = CARIHR.BLKODU), aynı `EVRAK_NO` (`CH` + 5 hane).

| İş | CARIHR | KASAHR |
|---|---|---|
| Tahsilat | `KPB_ATUT` (alacak) | `KPB_GLTUT` (kasa girişi) |
| Tediye | `KPB_BTUT` (borç) | `KPB_GDTUT` (kasa çıkışı) |

- Zaman: `CARIHR.TARIHI`/`KAYIT_TARIHI` milisaniyeli, `VADESI` gün başı; KASAHR'de saniye. `KPBDVZ` alınan paranın birimi (§1b). Açıklama iki satıra aynı.
- **Döviz** (`DOVIZ_KULLAN=1`): `DOVIZ_BIRIMI`, `DOVIZ_ALIS`, `DOVIZ_SATIS`, `DVZ_ATUT`/`DVZ_BTUT` (CARIHR) ve `DVZ_GLTUT`/`DVZ_GDTUT` (KASAHR); `DVZ_*2`/`DOVIZ_*2` alanlarını CARIHR tetikleyicisi doldurur (plan yazmaz). TL = döviz × satış kuru.
- **Sayaç:** `FATURAFISSAYAC.SAYACTIPI='CH'` (001 BLKODU 3, 007 BLKODU 2), generator `SAYAC_CH_<id>_GEN`; evrak numarası yazım anında generator'dan, iki satıra aynı.
- Kasa adı şirketin `WOLVOX_CASH_NAME`'inden (001 PRODOS, 007 YZRBT) ve KASA kartında doğrulanır.

### Referans karşılaştırması (`collection-plan`, her biri profil kendi kaydından değil diğerlerinden yakalanarak)

| Kayıt | Tür | Sonuç |
|---|---|---|
| 001 CARIHR 26190 (CH07190) | TL tahsilat | yalnızca `MUH_DURUM` |
| 001 27080 (CH07299) | döviz tahsilat | yalnızca `MUH_DURUM` |
| 001 27021 (CH07295) | döviz tediye | **birebir** |
| 007 54006 (CH08725) | TL tahsilat | yalnızca `MUH_DURUM` |
| 007 53933 (CH08722) | döviz tahsilat | yalnızca `MUH_DURUM` |
| 007 53224 (CH08668) | TL tediye ($ cari) | `DOVIZ_BIRIMI` (aşağıda: açık hata) |
| 007 53192 (CH08664) | döviz tediye | `DOVIZ_HES_ISLE=1`, `KPBDVZ=0` (007'de bazı kayıtlarda başka mod; desteklenmez) |

**Bilinçli fark `MUH_DURUM`:** 1 = muhasebeye aktarılmış göstergesi (eski kayıtlarda 1, 2026-09-30'daki yeni tediyede 0) → yeni kayıtta yazılmaz (0).

**Düzeltme (2026-12-05):** yukarıdaki tabloda "döviz tahsilat" denen 001 27080 ve 007 53933 aslında TL parası → TL hesabı kayıtlarıdır (döviz karşılığı da yazılmış). Önceki "Döviz" seçeneği bu biçimi yazıyordu, yani carinin döviz bakiyesini **düşürmüyordu**. Kullanıcıya göre bu ekrandan hiç dolar tahsilatı girilmedi (düzeltilecek veri yok).

## 1b. Alınan para ve cari hesabı ayrı seçilir (2026-12-05)

WOLVOX "Cari Tahsilat" ekranında iki bağımsız seçim vardır:

| Ekran | Alan |
|---|---|
| Alacak Tutarı ₺ / $ (alınan para) | `KPBDVZ` = 1 TL, 0 döviz (CARIHR + KASAHR) |
| Döviz İşlemi | `DOVIZ_KULLAN` |
| Döviz Hesabına İşle (carinin hesabı) | `CARIHR.DOVIZ_HES_ISLE` = 1 döviz hesabı, 0 TL hesabı |

001 kasa tahsilatları, döviz takipli cariler, 2021+ (salt okunur): TL→TL 4775, $→$ 566, TL→$ 24, $→TL 1. TL = döviz × satış kuru.

- **Döviz takipli cari:** alınan para (TL / döviz), cari hesabı (TL / döviz; varsayılanı yok, seçmek zorunlu) ve **kur** (her birleşimde zorunlu; alış = satış = kur) sorulur. İki tutar da yazılır (`DOVIZ_KULLAN=1`).
- **Döviz takipsiz cari:** yalnız TL. Döviz parası ya da döviz hesabı açık hata.
- API alanları: `currency` (`TRY` / `FX`, alınan para), `account` (`TRY` / `FX`, cari hesabı), `rate`.
- Yerel kayıt: `collection_entries.money_fx`, `account_fx` (eski satırlarda boş).
- **Karşılaştırma:** 001 ve 007'de her (para, hesap, yön) için en yeni gerçek kayıtla plan karşılaştırıldı; dört birleşim `KPBDVZ`, `DOVIZ_HES_ISLE`, `DOVIZ_KULLAN` ve tutarlarda örtüştü. Kalan farklar: `DOVIZ_ALIS` (Mila tek kur yazar), `MUH_DURUM`, `KAYIT_TARIHI`/`VADESI` (karşılaştırma anından), `MAKBUZNO` (elle girilen), bazı eski kayıtlarda 2 hane yuvarlama.
- Yan etki: döviz takipli carinin TL tahsilatı da artık döviz karşılığı taşır; Üretim modülünün $ tahsilat toplamı (`AmountFx`, "$") bunları da sayar.

**Açık konu:** döviz takipli **olmayan** (TL) carinin dolar tahsilatı. Kullanıcı bunu da istedi, ancak WOLVOX'ta referans kayıt bulunamadı; WOLVOX ekranı görülmeden ve referans kayıt olmadan yazılmaz.

## 2. Kod

- `Adapters.Wolvox/Collection/CollectionPlanBuilder.cs` (saf plan), `CollectionGoldenReader.cs` (CARIHR + KASAHR okuma, karşılaştırma), `CollectionWriteService.cs` (planla = salt okunur; yaz = tek transaction + geri okuma doğrulaması).
- `Core/Idempotency/SubmissionStore.Collection.cs`: `collection_entries` (şirket başına SQLite); **istemci kimliği** başına tek yazım (`TryBeginCollection` POSTING → `FinishCollection` POSTED; WOLVOX hatasında `AbortCollection`).
- `Api/Web/CollectionService.cs` + uçlar `GET /collections`, `POST /collections/preview`, `POST /collections` (web + PHP geçidi + `php/kolay-fatura/public/api.php`). Hem `WebSetup` hem `CompanyRuntime`'a kayıtlı.
- Yazım koşulları: `WOLVOX_ALLOW_COLLECTION_WRITE=true` (varsayılan false; çok şirkette `COMPANY_<kod>_` önekiyle) + `WriteGuard` (`ALLOW_DIRECT_DB_WRITE`, `DRY_RUN=false`, izinli DB, production bayrağı) + `config\wolvox-collection-zeros.json`. DRY_RUN'da yalnızca plan özeti.
- Doğrulamalar: tutar > 0 ve ≤ 4 ondalık, en fazla 31 gün geriye (ileri tarih yok), açıklama ≤ 100, cari/kasa/CH sayacı bulunmalı.
- CLI (salt okunur): `cari-hr-scan`, `cari-hr-show <id>`, `counters-list`, `collection-capture-defaults <id…>`, `collection-plan <id> [--profile-from a,b]`.
- Arayüz: `#tahsilat` (üst çubukta "Tahsilat"); cari araması, tahsilat/tediye anahtarı, alınan para TL/döviz ve cari hesabı TL/döviz (yalnız döviz takipli carilerde), kur (TCMB satış, düzeltilebilir), tarih, açıklama, önizleme, sayfa içi onay, son hareketler.

## 3. Doğrulama durumu

- 493 .NET testi geçti (9'u bu modül). Yalıtılmış örnekle (001 salt okunur, DRY_RUN) uçtan uca: cari araması, TL/döviz önizleme, TL→dövizli cari reddi, tediye, onay + prova işleme.
- **Gerçek yazım:** canlı ekranın "Son hareketler" listesinde 007'de 2026-10-23 tarihli bir TL tahsilat (CH08726, 100 ₺, sonra silinmiş) görülüyor; yani TL yazım ve silme en az bir kez çalışmış (WOLVOX kaydı ayrıca incelenmedi). **§1b'deki dört birleşim henüz gerçek WOLVOX'a hiç yazılmadı.** İlk denemede yedek, küçük tutar, WOLVOX'ta CARIHR/KASAHR/cari bakiye kontrolü ve `collection-plan <yeni CARIHR id>` ile geri okuma karşılaştırması.
## 4. Silme (kullanıcı isteği 2026-10-23)

"Son hareketler"de işlenmiş her hareketin yanında **Sil** vardır (sayfa içi onay). WOLVOX'un kendi silme biçimi kullanılır: `CARIHR` ve bağlı `KASAHR` satırında `SILINDI=1`, `DEGISTIREN`, `DEGISTIRME_TARIHI` (001'de 15, 007'de 5 gerçek silinmiş kayıtta aynı; fiziksel silme belirtisi 0). `CollectionDeleter`: tek transaction, satırlar kilitlenir ve evrak no / cari / tür / tutar / tek kasa satırı doğrulanır; hiçbiri tutmazsa dokunulmaz. Yalnızca bu ekrandan işlenmiş ve silinmemiş kayıt; aynı yazma bayrağı + WriteGuard; DRY_RUN'da yapılmaz. WOLVOX'ta zaten silinmişse yalnızca yerelde silinmiş işaretlenir. Kayıt listede "Silindi" olarak kalır (iz). Geri alma (silineni geri getirme) yok.
- Kolay Fatura'dan işlenmemiş (WOLVOX'ta elle girilmiş) hareket buradan silinmez.
