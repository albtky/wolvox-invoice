# Cari tahsilat / tediye modülü (2026-10-23)

Kolay Fatura → "Tahsilat" sayfası: bağımsız cari **tahsilat** (müşteriden kasaya) ve **tediye** (tedarikçiye kasadan), TL ve döviz.
Kapsam kullanıcı kararıyla yalnızca **kasa** (banka, çek/senet, kredi kartı yok). Kur TCMB döviz satış, elle düzeltilebilir (alış = satış = kur).

## 1. WOLVOX kayıt modeli (001 + 007 gerçek kayıtlarla doğrulandı, salt okunur)

Bağımsız hareket = `CARIHR` (ISLEM_TURU 3, ENTEGRASYON boş) + ona bağlı `KASAHR` (BLCHKODU = CARIHR.BLKODU), aynı `EVRAK_NO` (`CH` + 5 hane).

| İş | CARIHR | KASAHR |
|---|---|---|
| Tahsilat | `KPB_ATUT` (alacak) | `KPB_GLTUT` (kasa girişi) |
| Tediye | `KPB_BTUT` (borç) | `KPB_GDTUT` (kasa çıkışı) |

- Zaman: `CARIHR.TARIHI`/`KAYIT_TARIHI` milisaniyeli, `VADESI` gün başı; KASAHR'de saniye. `KPBDVZ=1`. Açıklama iki satıra aynı.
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

**Dövizli takipli cariye TL hareket** (007: 106 kayıt; 53224/53934/51810 birebir): yalnızca `DOVIZ_BIRIMI` (cari birimi) iki satıra yazılır, `DOVIZ_KULLAN` 0, döviz tutarı ve kur yok → hareket yalnızca TL bakiyeyi etkiler; önizlemede uyarı verilir, döviz bakiyesini düşmek için "Döviz" seçilir. 001'de bu durumun başka biçimleri de var (eski ekran: tarih biçimli evrak no + döviz tutarı/kur, 26082) ve birimsiz olanlar da var; desteklenen biçim 007'deki çoğunluk.

**Açık hata:** döviz takipli olmayan cariye döviz hareketi.

## 2. Kod

- `Adapters.Wolvox/Collection/CollectionPlanBuilder.cs` (saf plan), `CollectionGoldenReader.cs` (CARIHR + KASAHR okuma, karşılaştırma), `CollectionWriteService.cs` (planla = salt okunur; yaz = tek transaction + geri okuma doğrulaması).
- `Core/Idempotency/SubmissionStore.Collection.cs`: `collection_entries` (şirket başına SQLite); **istemci kimliği** başına tek yazım (`TryBeginCollection` POSTING → `FinishCollection` POSTED; WOLVOX hatasında `AbortCollection`).
- `Api/Web/CollectionService.cs` + uçlar `GET /collections`, `POST /collections/preview`, `POST /collections` (web + PHP geçidi + `php/kolay-fatura/public/api.php`). Hem `WebSetup` hem `CompanyRuntime`'a kayıtlı.
- Yazım koşulları: `WOLVOX_ALLOW_COLLECTION_WRITE=true` (varsayılan false; çok şirkette `COMPANY_<kod>_` önekiyle) + `WriteGuard` (`ALLOW_DIRECT_DB_WRITE`, `DRY_RUN=false`, izinli DB, production bayrağı) + `config\wolvox-collection-zeros.json`. DRY_RUN'da yalnızca plan özeti.
- Doğrulamalar: tutar > 0 ve ≤ 4 ondalık, en fazla 31 gün geriye (ileri tarih yok), açıklama ≤ 100, cari/kasa/CH sayacı bulunmalı.
- CLI (salt okunur): `cari-hr-scan`, `cari-hr-show <id>`, `counters-list`, `collection-capture-defaults <id…>`, `collection-plan <id> [--profile-from a,b]`.
- Arayüz: `#tahsilat` (üst çubukta "Tahsilat"); cari araması, tahsilat/tediye anahtarı, TL/döviz ($ takipli carilerde), kur (TCMB, düzeltilebilir), tarih, açıklama, önizleme, sayfa içi onay, son hareketler.

## 3. Doğrulama durumu

- 493 .NET testi geçti (9'u bu modül). Yalıtılmış örnekle (001 salt okunur, DRY_RUN) uçtan uca: cari araması, TL/döviz önizleme, TL→dövizli cari reddi, tediye, onay + prova işleme.
- **Gerçek WOLVOX yazımı henüz hiç denenmedi.** İlk deneme WEB test DB'de, kullanıcı yedek + açık onayıyla (TEST_CARI, küçük tutar); sonra WOLVOX'ta CARIHR/KASAHR/cari bakiye kontrolü ve `collection-plan <yeni CARIHR id>` ile geri okuma karşılaştırması.
## 4. Silme (kullanıcı isteği 2026-10-23)

"Son hareketler"de işlenmiş her hareketin yanında **Sil** vardır (sayfa içi onay). WOLVOX'un kendi silme biçimi kullanılır: `CARIHR` ve bağlı `KASAHR` satırında `SILINDI=1`, `DEGISTIREN`, `DEGISTIRME_TARIHI` (001'de 15, 007'de 5 gerçek silinmiş kayıtta aynı; fiziksel silme belirtisi 0). `CollectionDeleter`: tek transaction, satırlar kilitlenir ve evrak no / cari / tür / tutar / tek kasa satırı doğrulanır; hiçbiri tutmazsa dokunulmaz. Yalnızca bu ekrandan işlenmiş ve silinmemiş kayıt; aynı yazma bayrağı + WriteGuard; DRY_RUN'da yapılmaz. WOLVOX'ta zaten silinmişse yalnızca yerelde silinmiş işaretlenir. Kayıt listede "Silindi" olarak kalır (iz). Geri alma (silineni geri getirme) yok.
- Kolay Fatura'dan işlenmemiş (WOLVOX'ta elle girilmiş) hareket buradan silinmez.
