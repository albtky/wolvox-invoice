# WOLVOX Satış Faturası Yazma Modeli (DB diff analizi)

- Tarih: 2026-09-29
- Ortam: **WEB test şirketi** (`176.240.28.12:…\Database_FB\WEB\2022\WOLVOX.FDB`). Production ile aynı şema (421 tablo, 165 generator birebir aynı)
- Yöntem: WOLVOX arayüzünden kesilen manuel test faturası öncesi ve sonrası salt-okunur snapshot + satır/kolon diff (`scripts/diff/compare-wolvox-db.ps1`)
- Ham diff: [wolvox-invoice-db-diff.md](wolvox-invoice-db-diff.md) · Trigger kaynakları: [schema/wolvox-trigger-sources-raw.txt](schema/wolvox-trigger-sources-raw.txt)
- Test: `TEST_CARI` (`PBE1624`, BLKODU 7197) · `TEST-STOK` (`ST06042`, BLKODU 12007) · 1 ADET × 100 TL · KDV %20 · iskonto yok

> Bu belge **tek bir** test senaryosundan çıkarılmıştır (e-Arşiv, tek satır, TL, döviz takibi açık cari/stok). İskonto, çok satır, farklı KDV oranları, e-Fatura mükellefi cari ve iptal/silme senaryoları henüz doğrulanmadı.

## 1. Tek satırlık bir satış faturası neleri yazıyor

Toplam **6 veri tablosuna INSERT**. Hiçbir mevcut satır UPDATE edilmiyor: `CARI` ve `STOK` kartlarında bakiye alanı güncellenmiyor, `FATURAFISSAYAC` değişmiyor.

| # | Tablo | Satır | ID kaynağı | Bağlantı |
|---|---|---|---|---|
| 1 | `FATURA` | 1 | `FATURA_GEN` (16025→16026) | `BLCRKODU` → CARI.BLKODU, `CARIKODU` |
| 2 | `FATURAHR` | satır başına 1 | `FATURAHR_GEN` | `BLFTKODU` → FATURA.BLKODU, `BLSTKODU` → STOK.BLKODU, `STOKKODU`, `SIRA_NO` |
| 3 | `FATURA_KDV` | KDV oranı başına 1 | `FATURA_KDV_GEN` | `BLFTKODU` → FATURA.BLKODU |
| 4 | `FATURA_KUR` | döviz başına 1 | `FATURA_KUR_GEN` | `BLFTKODU` → FATURA.BLKODU |
| 5 | `STOKHR` | satır başına 1 (`STOKHRK_ISLE=1` ise) | `STOKHR_GEN` | `BLSTKODU`, `BLFHKODU` → FATURAHR.BLKODU, `ENTEGRASYON='FT_<FATURA.BLKODU>'` |
| 6 | `CARIHR` | 1 (`CARIHRK_ISLE=1` ise) | `CARIHR_GEN` | `BLCRKODU`, `ENTEGRASYON='FTO_<FATURA.BLKODU>'`, `ISLEM_TURU=9`, `KPB_BTUT` = genel toplam (borç) |

Yan etkiler (trigger'lar):
- `WEBENTTRG_STOKHR` → `WEBENT_LOG_TABLE` (`MODUL='STOK'`, `DURUMU='I'`), `UPDATE OR INSERT … MATCHING(BLMODULKODU, MODUL)` ile. Aynı stok için mevcut log satırı yeni ID ile güncelleniyor.
- `WEBENTTRG_FATURA` her çalıştığında `WEBENT_LOG_TABLE_GEN` değeri tüketiyor. Log'a yalnızca **e-ticaret + e-Faturası gönderilmiş** faturaları yazıyor; bu fatura yazılmadı.
- `CARIHRK_ONINSERT` (BEFORE): `DOVIZ_BIRIMI2 / DVZ_BTUT2 / DOVIZ_ALIS2 / DOVIZ_SATIS2` alanlarını `AYAR.CARIHR_DOVIZ2_KULLAN` ayarına göre dolduruyor.
- `STOKHR_ONINSERT` (BEFORE): `KPB_CMIK_M / KPB_CFYT_M` (çıkış) veya `…G…_M` (giriş) maliyet alanlarını hesaplıyor.

## 2. Fatura numarası

- `FATURA.FATURA_NO = 'PBA000002634'`. Bu değer `SAYAC_EASF_43_GEN` (2633→2634) ile üretiliyor: `FATURA.BLSAYACKODU = 43`, önek `PBA` ve 9 haneli sıfır dolgulu numara.
- `EASF` = **e-Arşiv satış faturası** sayacı (bu faturada `EFATURA_TURU=2`). e-Fatura mükellefi cari için büyük olasılıkla farklı bir sayaç (`SAYAC_ESF_23_GEN`?) kullanılıyor; **doğrulanmadı**.
- Önek, basamak sayısı ve seri bilgileri `FATURAFISSAYAC` tablosunda (`BLKODU=43` satırı okunmalı).
- `CARIHR.EVRAK_NO` ve `STOKHR.EVRAK_NO` = `FATURA_NO`.
- **Uyarı:** Numara, WOLVOX ekranında fatura açılırken mi yoksa kaydedilirken mi alınıyor, bilinmiyor. Harici yazım aynı generator'ı kullanmalı ve WOLVOX kullanıcılarıyla eşzamanlı çalışmada boşluk veya çakışma olmamalı.

## 3. Tutarlar ve yuvarlama

| Alan | Değer | Not |
|---|---|---|
| `FATURAHR.KPB_FIYATI / KPB_ARA_TUTAR / KPB_TOPLAM_TUTAR` | 100 | KDV hariç |
| `FATURAHR.KPB_KDVLI_TUTAR` | 120 | |
| `FATURA.TOPLAM_ALT_KPB / TOPLAM_ARA_KPB` | 100 | |
| `FATURA.TOPLAM_KDV_KPB / HESAPLANAN_KDV_KPB` | 20 | |
| `FATURA.TOPLAM_GENEL_KPB` | 120 | |
| `FATURA_KDV` | oran 20, matrah 100, tutar 20 | |
| `FATURA.TOPLAM_GENEL_DVZ` | 2.4496 | **4 haneye yuvarlanmış** |
| `FATURAHR.DVZ_KDVLI_TUTAR` | 2.449534486383651 | **yuvarlanmamış** |

- Döviz: TL fatura, ancak cari ve stokta `DOVIZ_KULLAN=1 / $` olduğu için USD karşılıkları da yazılıyor. Kur `FATURA_KUR` tablosunda (alış 48.9008, satış 48.9889); `DVZ = KPB / DOVIZ_SATIS`.
- Kolonlar DOUBLE tipinde. Uygulama hesapları `Decimal` ile yapmalı; DB'ye WOLVOX ile aynı yuvarlama kuralıyla yazılmalı (KPB 2 hane?, DVZ başlık 4 hane, satır yuvarlanmıyor). Bu kural iskontolu ve çok satırlı senaryolarla netleştirilmeli.

## 4. e-Fatura / e-Arşiv alanları (kayıt anı)

`EFATURA_DURUM=1`, `EFATURA_TURU=2` (e-Arşiv), `EFATURA_TIPI='SATIS'`, `EFATURA_SENARYO=1`, `EFATURA_GONDTIPI=1`, `EFATURA_HESAP=1`, `OTO_EFATURA_GONDERIMI=1`. `EFATURA_GUID` ve `EFATURA_GOND_TARIHI` boş, yani fatura **henüz gönderilmemiş**. Bu değerler cari kartındaki e-Fatura alanlarından ve `EFATURA_AYAR` tablosundan türetiliyor.

## 5. Harici entegrasyon için anlamı

1. Doğrudan DB yazımı **teknik olarak mümkün** görünüyor: 6 tabloya INSERT, tek transaction, 5 generator + 1 sayaç generator'ı. FK yok, doğrulama tamamen bizde.
2. ID'ler `GEN_ID(<TABLO>_GEN, 1)` ile alınmalı (WOLVOX `SP_GEN_ID` procedure'unu kullanıyor). `MAX(BLKODU)+1` **kullanılmamalı**.
3. Idempotency: `FATURA_NO` unique değil. `external_id` için aday alanlar `FATURA.OFFLINE_GUID` (indeksli), `SOURCE_APP`, `SOURCE_APP_OTHER`; bu testte hepsi boş. Hangisinin WOLVOX'ta başka bir amaçla kullanılmadığı doğrulanmalı. Alternatif olarak kendi eşleme tablomuzda tutulabilir.
4. Yazılmayan ama WOLVOX'un beklediği alanlar olabilir (ör. `FATURA_KESILDI`, `IPTAL`, `SILINDI` bu testte NULL veya 0). Harici fatura, WOLVOX ekranında açılıp kaydedildiğinde hiçbir alanı değişmemeli; bu ayrıca test edilmeli.

## 6. Senaryo 2: düzenleme + %1 satır iskontosu + e-Arşiv (taslak) gönderimi

Ham diff: [wolvox-invoice-db-diff-2-edit-discount-earsiv.md](wolvox-invoice-db-diff-2-edit-discount-earsiv.md). Aynı fatura (BLKODU 16026) WOLVOX'ta düzenlendi (05:17:42) ve e-Arşiv'e gönderildi (05:17:56). Portala **taslak** olarak düştü (kullanıcı teyidi).

**Düzenleme semantiği**
- `FATURA` ve `FATURAHR` satırları **yerinde UPDATE** ediliyor; BLKODU'lar değişmiyor.
- `FATURA_KDV`, `FATURA_KUR`, `STOKHR`, `CARIHR` satırları **silinip yeni ID ile yeniden ekleniyor** (DELETE + INSERT). Bu tabloların generator'ları +2 arttı; yani bu işlemde kayıt iki kez yapıldı, ara satırlar da silindi.
- `DEGISTIREN` / `DEGISTIRME_TARIHI` dolduruluyor. `KAYIT_TARIHI` ve `TARIHI` korunuyor.

**İskonto (satır, %1)**
- `FATURAHR`: `ISK_TUTAR_STOK=1`, `ISK_SNTUTAR_STOK=99` (iskonto sonrası), `KPB_IND_FIYAT / KPB_IND_TUTAR / KPB_TOPLAM_TUTAR = 99`, `KPB_KDVLI_TUTAR = 118.8`
- `FATURA`: `ISK_KUL_STOK=1`, `ISK_TUTAR_STOK / TOPLAM_ISK_STOK / TOPLAM_ISK_KPB = 1`, `TOPLAM_ISK_YUZDESI = 1`, `TOPLAM_ALT_KPB = 100` (değişmedi), `TOPLAM_ARA_KPB = 99`, `TOPLAM_KDV_KPB = 19.8`, `TOPLAM_GENEL_KPB = 118.8`
- `FATURA_KDV`: matrah 99, KDV 19.8
- Yuvarlama: kayıtta `YUVARLAMA_KULLAN` 0→1 oldu ve DVZ satır değerleri **3 haneye** yuvarlandı (2.041278… → 2.041). İlk kayıtta DVZ satır değerleri yuvarlanmamıştı. Bunun e-Arşiv gönderiminden mi yoksa düzenlemeden mi kaynaklandığı ayrıştırılamadı.

**e-Arşiv gönderimi**
- `FATURA_NO`: `PBA000002634` → **`PBS2026000000125`** (GİB formatı: seri `PBS` + yıl + 9 hane). Eski ERP numarası `FATURA_NO_ERP` alanına taşındı. `CARIHR.EVRAK_NO` ve `STOKHR.EVRAK_NO` da yeni numarayla güncellendi.
- Hiçbir `SAYAC_*` generator'ı değişmedi. GİB numarası **entegratörden** geliyor veya başka bir mekanizmayla atanıyor; DB'deki sayaç tablolarında iz yok.
- Diğer alanlar: `EFATURA_DURUM` 1→2, `EFATURA_GUID` dolu, `EFATURA_FATURANO` = GİB no, `EFATURA_ACIKLAMA='SUCCEED'`, `EFATURA_GOND_TARIHI` dolu, `EFATURA_GIB_DURUM=-100` (taslak?), `EBELGE=1`, `ENTEGRATOR=2`, `EFATURA_KULLAN` 0→1.
- `WEBENT_LOG_TABLE`: STOK kaydı `DURUMU='U'`. Generator +11 arttı; trigger'lar her UPDATE'te bir değer tüketiyor.

**Entegrasyon için anlamı**
- Harici yazım e-Arşiv/e-Fatura **gönderimini yapmamalı**. Faturayı `EFATURA_DURUM=1` (gönderilecek) durumunda bırakıp gönderimi WOLVOX'a (otomatik veya elle) bırakmak en güvenli yol; GİB numarası ve UBL üretimi WOLVOX ile entegratör arasında kalır.
- Faturanın düzenlenmesi WOLVOX'ta alt tabloları yeniden yaratıyor. Harici bir "güncelleme" desteklenecekse aynı semantik izlenmeli; ilk fazda yalnızca **oluşturma** önerilir.

## 7. Senaryo 3: e-Fatura mükellefi cari + fatura altı iskonto, ve senaryo 4: iptal

Ham diff gerçek müşteri verisi içerdiği için git dışında tutuluyor: `docs/diff/wolvox-invoice-db-diff-3-scenarios.md`.

**Senaryo 3: yeni fatura BLKODU 16027** (production'dan kopyalanmış, e-Fatura mükellefi gerçek bir cari; tek satır `TEST-STOK`, %20 KDV)
- Sayaç: **`SAYAC_ESF_23_GEN`** (6340→6341), `BLSAYACKODU=23`. ERP numarası `PBE2021000006341`; sayaç tanımında yıl `2021` olarak sabit görünüyor, `FATURAFISSAYAC` 23 okunmalı.
- `EFATURA_TURU=1` (e-Fatura). Senaryo 1'de e-Arşiv için değer 2 ve sayaç `EASF_43` idi. Sayaç (belge serisi) faturada seçiliyor; varsayılan büyük olasılıkla carinin mükellefiyetine göre geliyor. Senaryo 5'te aynı test carisiyle `SF_22` kullanıldı (bkz. §8).
- Gönderim sonrası `FATURA_NO = EFATURA_FATURANO = PBE2026000000426` (entegratörden), `EFATURA_DURUM=2`, `EFATURA_GIB_DURUM=-100` (taslak).
- **Fatura altı iskonto %10:** `FATURA.ISK_KUL_1=1`, `ISK_TUTAR_1=10`, `TOPLAM_ISK_KPB=10`, `TOPLAM_ISK_YUZDESI=10`. İskonto satıra **dağıtılıyor**: `FATURAHR.ISK_TUTAR_1=10`, `ISK_SNTUTAR_1=90`, `KPB_IND_FIYAT=90`. Başlık: alt 100, ara 90, KDV 18, genel 108. `FATURA_KDV` matrahı 90.
- Döviz satır değerleri yine 3 haneye yuvarlanmış (`DVZ_FIYATI=2.041`), `YUVARLAMA_KULLAN=1`.
- Cari kartında değer değişmedi, ama `WEBENT_LOG_TABLE`'a `CARI/U` yazıldı. WOLVOX cariyi aynı değerlerle UPDATE ediyor, trigger'ı tetikliyor.

**Senaryo 4: fatura 16026 iptal edildi (silinmedi)**
- `FATURA.IPTAL` 0→1, `DEGISTIRME_TARIHI` güncellendi. `SILINDI` değişmedi.
- İptal edilen faturanın **`STOKHR` ve `CARIHR` hareketleri fiziksel olarak SİLİNDİ** (stok ve cari bakiyesinden düşüyor). `FATURAHR` satırı olduğu gibi kaldı. `FATURA_KDV` ve `FATURA_KUR` silinip yeniden oluşturuldu.
- `WEBENT_LOG_TABLE`: `STOK/D` (STOKHR silinmesinden).
- e-Arşiv alanları (`EFATURA_DURUM=2`, GUID, GİB no) **değişmedi**. WOLVOX'ta iptal, entegratördeki veya GİB'deki belgeyi iptal etmiyor; bu ayrı bir süreç.

## 8. Senaryo 5: çok satır + farklı KDV, ve senaryo 6: silme

Ham diff: `docs/diff/wolvox-invoice-db-diff-4-multiline-delete.md`

**Senaryo 5: fatura 16028** (`TEST_CARI`; 3 satır, aynı stok `TEST-STOK`, KDV satırda %1 / %10 / %20 olarak girildi, her biri 1 × 100 TL)
- Yazılanlar: `FATURA` 1, **`FATURAHR` 3** (`SIRA_NO` 1..3), **`STOKHR` 3** (her satıra bir tane, `BLFHKODU` → FATURAHR.BLKODU), **`FATURA_KDV` 3** (oran başına bir satır: 1/100/1, 10/100/10, 20/100/20), `FATURA_KUR` 1, `CARIHR` 1 (`KPB_BTUT=331`).
- Başlık: alt 300, ara 300, KDV 31, genel 331. `FATURA.KDV_ORANI=20`; çok oranlı faturada bu alanın anlamı belirsiz (son veya en yüksek oran olabilir).
- Satırdaki KDV oranı stok kartındakinden (%20) farklı olabiliyor; `FATURAHR.KDV_ORANI` belirleyici.
- **Sayaç: `SAYAC_SF_22_GEN`** (8690→8691), `BLSAYACKODU=22`, `FATURA_NO='008691'`, `FATURA_SERI='A'`. Bu, e-belge olmayan normal satış faturası serisi; `EFATURA_DURUM=1`, gönderilmedi. Aynı cariye senaryo 1'de `EASF_43` kullanılmıştı, yani **sayaç faturayı kesen kullanıcının seçimine bağlı**. Entegrasyon hangi sayacı kullanacağını **yapılandırmadan** almalı (e-Fatura → 23, e-Arşiv → 43, kağıt → 22 gibi) ve cari mükellefiyetiyle tutarlılığını kontrol etmeli.
- `ACIKLAMA` = satır stok adlarının virgülle birleşimi (`TEST-STOK,TEST-STOK,TEST-STOK`).

**Senaryo 6: iptal edilmiş fatura 16026 silindi**
- **Soft delete:** `FATURA.SILINDI` 0→1. `DEGISTIRME_TARIHI` yalnızca tarihe (saat 00:00) set edildi. Satır DB'de kalıyor.
- `FATURAHR`, `FATURA_KDV`, `FATURA_KUR` satırları değişmedi. `STOKHR` ve `CARIHR` hareketleri zaten iptalde silinmişti.
- **Sonuç:** Okuma sorgularında `COALESCE(SILINDI,0)=0 AND COALESCE(IPTAL,0)=0` filtresi şart. Duplicate kontrolünde silinmiş veya iptal edilmiş faturalar ayrı değerlendirilmeli.

**Senaryo 7: iptal edilmemiş fatura 16027 silindi; önceden silinmiş 16026 kalıcı olarak kaldırıldı** (ham diff: `docs/diff/wolvox-invoice-db-diff-5-direct-delete.md`)
- 16027 (iptal edilmemiş, e-Fatura taslağı gönderilmiş): `FATURA.SILINDI` 0→1, `DEGISTIRME_TARIHI` yalnızca tarih. İptalden farklı olarak `STOKHR` ve `CARIHR` hareketleri **fiziksel olarak silinmedi, `SILINDI=1` ile işaretlendi**. `FATURAHR`, `FATURA_KDV` ve `FATURA_KUR` olduğu gibi kaldı. e-Fatura alanları değişmedi; portaldaki silme DB'ye yansımıyor.
- 16026 (önceden iptal + `SILINDI=1`): `FATURA`, `FATURAHR`, `FATURA_KDV` ve `FATURA_KUR` satırları **fiziksel olarak silindi**. İki aşamalı silme var gibi görünüyor: önce soft delete, sonra kalıcı silme. Kullanıcı 16026'yı bir kez "direkt sildiğini" hatırlıyor. DB'de ise iki ayrı adım var: senaryo 6'da `SILINDI=1`, bu senaryoda (16027 silinirken) fiziksel silme. **Kullanıcı teyidi:** WOLVOX'ta silme iki aşamalı. "Sil" kaydı işaretliyor (`SILINDI=1`), silinen kaydın ayrıca **"veritabanından sil"** ile kalıcı olarak kaldırılması gerekiyor. 16026'nın fiziksel silinmesi bu ikinci işlemin sonucu. Kullanıcı ardından 16027 (işaretli) ve 16028 (aktif) faturalarını da veritabanından sildi; etkisi senaryo 8'de.

**Özet: fatura yaşam döngüsü (DB etkisi)**

| İşlem | FATURA | FATURAHR / KDV / KUR | STOKHR / CARIHR |
|---|---|---|---|
| Kaydet | INSERT | INSERT | INSERT |
| Düzenle | UPDATE | HR: UPDATE; KDV/KUR: DELETE + INSERT | DELETE + INSERT |
| İptal | `IPTAL=1` | KDV/KUR yeniden oluşturulur | **fiziksel DELETE** |
| Sil (iptal edilmemiş) | `SILINDI=1` | değişmez | `SILINDI=1` |
| Sil (iptal edilmiş) | `SILINDI=1` | değişmez | (zaten yok) |
| Veritabanından sil | fiziksel DELETE | fiziksel DELETE | işaretli hareketler de fiziksel DELETE (senaryo 8) |

**Senaryo 8: "veritabanından sil" (16027)** (ham diff: `docs/diff/wolvox-invoice-db-diff-6-purge.md`)
- Daha önce işaretlenmiş (`SILINDI=1`) 16027'nin tüm satırları fiziksel olarak silindi: `FATURA`, `FATURAHR` (1), `FATURA_KDV` (1), `FATURA_KUR` (1), ayrıca işaretli `STOKHR` (62384) ve `CARIHR` (27010) hareketleri. `WEBENT_LOG_TABLE`: `STOK/D`.
- Kullanıcı 16028'i de veritabanından sildiğini belirtti, ancak snapshot anında 16028 **değişmemiş olarak duruyordu** (`SILINDI=0`, hareketleri yerinde). Aktif bir faturanın doğrudan kalıcı silinmesi bu yüzden **doğrulanmadı**.

**Sonuçlar**
- `CARIHR` ve `STOKHR` tablolarında da `SILINDI` var. Bakiye ve hareket okumalarında `COALESCE(SILINDI,0)=0` filtresi gerekli.
- Bir fatura WOLVOX'tan kalıcı olarak silinebildiği için, `external_id` ile işlenmiş faturanın kaydı **yalnızca WOLVOX'a güvenilerek tutulamaz**. Entegrasyonun kendi deposu (SQLite `submissions`) esas kaynak olmalı.

## 9. Yazma planı (DRY_RUN) ve referans karşılaştırması

Kod: `src/Wolvox.Invoice.Adapters.Wolvox/Write/`. **Veritabanına uygulayan kod yok.**

- `InvoicePlanBuilder`: saf fonksiyon. Normalize fatura + hesap + CARI/STOK detayları + `AYAR` + `FATURAFISSAYAC` + kur → tablo/kolon/değer planı. Generator değerleri takma adla (`FATURA#1`, `SAYAC` …), türetilmiş değerler (`FATURA_NO`, `ENTEGRASYON`, `BLFTKODU`, `BLFHKODU`) formülle tutuluyor.
- `WolvoxWriteContextReader`: READ ONLY okuma.
  - `AYAR`: `SF_KDV_ORANI`, `DEPO_ADI`, `FT_CARIHRK_ISLE`, `FT_STOKHRK_ISLE`, `SF_KPBDVZ_CR`, `SF_OTO_ACIKLAMA*`, `PARA_HASSASIYETI`, `DOVIZ_HASSASIYET`
  - `FATURAFISSAYAC`: sayaç tanımı
  - `DOVIZ_HAREKET`: fatura anındaki son kur (`TARIHI <= an`)
  - CARI ve STOK detayları
- `GoldenInvoiceReader` + `PlanComparer`: WOLVOX'un kaydettiği bir faturayı okuyup planla kolon kolon karşılaştırır. Plan, referansın gerçek ID'leriyle çözülür. NULL / boş / 0 eşdeğer kabul edilir, sayısal tolerans göreli 1e-12'dir (WOLVOX DOUBLE saklıyor).
- CLI: `plan <json> --counter <id>` ve `compare-golden <json> --golden <FATURA.BLKODU>` (rapor: `docs/diff/plan-vs-golden-<id>.md`).

**Sonuç (2026-09-30):** Referans 16028 (TEST_CARI; 3 satır; KDV %1/%10/%20; sayaç 22; kur $) ile **277/277 kolon eşleşti**. Planın yazmadığı 10 kolonu trigger'lar dolduruyor: `STOKHR.KPB_CMIK_M/KPB_CFYT_M`, `CARIHR.DVZ_BTUT2/DOVIZ_ALIS2/DOVIZ_SATIS2/DOVIZ_BIRIMI2`.

Doğrulanan kurallar:
- `FATURA_NO = BASINA_EKLE + LPAD(GEN_ID(SAYAC_<TIP>_<BLKODU>_GEN), BASAMAK_SAYISI) + SONUNA_EKLE`; `FATURA_SERI` ve `BLSAYACKODU` sayaç tanımından geliyor.
- Kur: `DOVIZ_HAREKET`'te carinin döviz simgesi (`$`) için fatura anından önceki son kayıt.
- Satır döviz değerleri `KPB / DOVIZ_SATIS` (yuvarlanmaz). Başlık döviz toplamları, satırların `DOVIZ_HASSASIYET` (4) haneye yuvarlanmış değerlerinin toplamı; genel = ara + KDV.
- `ACIKLAMA`: `SF_OTO_ACIKLAMA=1` ise stok adları virgülle, en fazla `SF_OTO_ACIKLAMA_ADET` satır.
- `FATURA.KDV_ORANI = AYAR.SF_KDV_ORANI`, `KUL_STOK_FIYATI = CARI.STOK_FIYATI`, `VERGI_NO = CARI.VERGI_NO` (yoksa `TC_KIMLIK_NO`), adres alanları `CARI.*_1`.
- `EFATURA_TURU = CARI.EFATURA_KULLAN`, `EFATURA_SENARYO/GONDTIPI/HESAP` cariden, `EFATURA_DURUM=1`.
- `FATURAHR.BIRIMLER = STOK.BIRIMLER` (BLOB, `V01`).

**Referans 16029 (2026-09-30):** TEST_CARI, sayaç 43 (e-Arşiv, gönderilmedi), 2 satır: 3 × 33,335 KDV %10 + %5 hareket iskontosu; 2,5 × 12,40 KDV %20; kur $ 49,0013. Fatura kaydedildikten sonra düzenlenmiş (00:28 → 00:32). Sonuç: **220 kolon eşleşti.** Farkların tamamı düzenlemeden ya da uygulanmamış oranlardan kaynaklanıyor:
- `DEGISTIREN` / `DEGISTIRME_TARIHI`: düzenleme.
- `FATURA.ISK_ORAN_ALT=10` ve `ISK_ORAN_CARI=10`: oran girilmiş ama tutarı 0, toplamlara uygulanmamış.
- 1. satırda (`FATURAHR`/`STOKHR`) `DOVIZ_ALIS` = satış kuru (49,0013). 2. satır doğru (48,9131). Düzenlenen satıra özgü görünüyor; ilk kayıttan kalma bir referansla doğrulanmalı.

16029 ile doğrulanan kurallar (hesaplayıcı ve plan buna göre güncellendi):
- **Tutar hassasiyeti:** satır tutarları, iskonto ve satır KDV'si **yuvarlanmıyor** (100,005; 5,00025; 104,505225). `FATURA_KDV.KDV_TUTARI` oran bazında `PARA_HASSASIYETI` (4) haneye yuvarlanıyor (9,5005). `TOPLAM_KDV_KPB = Σ oran KDV'si`, `TOPLAM_GENEL_KPB = round4(ARA + KDV)` (141,7053). Kaynak sistemle karşılaştırma kuruş düzeyinde yapılıyor (141,71).
- **Satır iskontosu = hareket iskontosu 1:** `FATURAHR.ISK_ORAN_1/ISK_TUTAR_1/ISK_TUTAR_1_DVZ`. Faturada herhangi bir satırda varsa **tüm satırlara** `ISK_SNTUTAR_1(_DVZ)` yazılıyor. Başlıkta `ISK_KUL_1=1`, `ISK_TUTAR_1`, `TOPLAM_ISK_STOK`, `TOPLAM_ISK_YUZDESI` (2 hane).
- Düzeltme: senaryo 2'deki `ISK_TUTAR_STOK` **stok kartı iskontosu**, senaryo 3'teki `ISK_TUTAR_1` ise fatura altı değil **hareket iskontosu 1** idi. Uygulanmış bir fatura altı iskonto (`ISK_*_ALT`) örneği henüz yok; bu yüzden doğrulayıcı `invoice.discount_rate != 0` isteğini reddediyor.
- **Döviz başlık toplamları (iskontolu):** `ISK_DVZ = Σ iskonto / kur` (yuvarlanmaz), `ARA_DVZ = ALT_DVZ − ISK_DVZ`, `GENEL_DVZ = ARA_DVZ + KDV_DVZ`.
- Sayaç 43: `PBA` + 9 hane (`PBA000002635`), `FATURA_SERI` boş.

**Referans 16030 (2026-09-30):** TEST_CARI, sayaç 22; fatura notu var; dövizsiz; iskontosuz; **kapalı fatura (kasa PRODOS)**. 3 × 33,335, KDV %10, genel 110,0055. Kaydedildikten sonra düzenlenmiş (00:42 → 00:43). Snapshot diff'i: `docs/diff/wolvox-invoice-db-diff-7-closed-invoice.md`. `compare-golden` sonucu: **141 kolon eşleşti.** Farkların tamamı düzenlemeden, uygulanmamış oranlardan ya da dövizsiz faturadaki arayüz kalıntılarından geliyor.

16030 ile doğrulanan kurallar:
- **Fatura notu → `FATURA.ACIKLAMA_2`.** `ACIKLAMA` yine otomatik (stok adları). İstekteki `invoice.description` artık `ACIKLAMA_2`'ye yazılıyor.
- **Kapalı fatura:** Normal borç kaydına (`CARIHR`, `FTO_`) ek olarak:
  - `CARIHR` tahsilat: `ENTEGRASYON='FTK_' || FATURA.BLKODU`, `ISLEM_TURU=3`, `KPB_ATUT` = genel toplam, `KASA_ADI`, `TARIHI` = fatura zamanı (milisaniyeli), `EVRAK_NO` = fatura no.
  - `KASAHR`: `KPB_GLTUT` = genel toplam, `KASA_ADI`, `BLCHKODU` → tahsilat `CARIHR.BLKODU`, `BLCRKODU` → cari, `EVRAK_NO`.
  - Ek generator'lar: `CARIHR_GEN` +1, `KASAHR_GEN` +1. `FATURA` tablosunda "kapalı" işareti yok; bağlantı `FTK_` ve `BLCHKODU` üzerinden.
  - `AYAR.KASA_ADI` boş, kasa adı yapılandırmadan alınıyor (`WOLVOX_CASH_NAME`).
- **Dövizsiz fatura:** `FATURA.DOVIZ_KULLAN=0`, başlık döviz toplamları 0. `FATURA_KUR` yine yazılıyor. Buna karşılık WOLVOX satır, stok, cari ve kasa kayıtlarında tutarsız kalıntılar bırakıyor: satırda alış = satış kuru, satırda başka faturaya ait `ISK_SNTUTAR_PRM_DVZ`, cari ve kasada euro kuru. **Plan bu kalıntıları yazmıyor**; `DOVIZ_KULLAN=0` iken raporlar döviz alanlarını kullanmamalı.

**Referans 16031 (2026-09-30):** e-Fatura mükellefi cari (production kopyası **gerçek** cari; entegratöre e-Fatura taslağı olarak gönderildi, kullanıcıdan silmesi istendi), sayaç 23, 1 × 100 TL, KDV %20, %10 iskonto, senaryo **ticari**, harcama birimi vergi no dolu. Düzenlenip gönderilmiş. `compare-golden`: **127 kolon eşleşti.** Farkların tamamı e-belge gönderiminden (`FATURA_NO` → GİB no, `EFATURA_*`, `EBELGE`, `ENTEGRATOR`, döviz alanlarının 3 haneye yuvarlanması + `YUVARLAMA_KULLAN=1`) ya da düzenlemeden geliyor.

16031 ile doğrulanan kurallar:
- **Fatura yüzde iskontosu = cari iskontosu.** `FATURA.ISK_KUL_CARI=1`, `ISK_ORAN_CARI`, `ISK_TUTAR_CARI(_DVZ)`, `TOPLAM_ISK_STOK`. Satırda `ISK_ORAN_CARI`, `ISK_TUTAR_CARI`, `ISK_SNTUTAR_CARI(_DVZ)`. KDV öncesi. İstekteki `invoice.discount_rate` buna eşlendi. Satır iskontosuyla birlikte kullanımı (uygulama sırası) doğrulanmadığı için reddediliyor.
- **e-Fatura senaryosu:** `EFATURA_SENARYO` 1 = temel, 2 = ticari. İstekte `invoice.scenario` (`TEMEL`/`TICARI`), boşsa cari kartındaki değer.
- **Harcama birimi (kamu):** `FATURA.EFATURA_HBIRIMI_VERGINO`. İstekte `invoice.spending_unit_tax_number` (VKN/TCKN kontrol hanesi doğrulanır). WEB 2025+: 342 KAMU faturasının hepsinde `CARI.KAMU_KURUMU=1` ⇔ harcama birimi dolu, 341'inde = carinin VKN'si → plan kurulurken `EInvoiceTypeCheck.CheckPublicInstitution` (ayrıntı `docs/edm-integration.md` "KAMU faturası").
- **Satır barkodu:** `FATURAHR.BARKODU` = `STOK.BARKODU` (ek barkodla seçilen satırda WOLVOX o barkodu yazar; API stok koduyla → ana barkod). 16016/16015 `compare-golden` farksız.
- **Belge para birimi:** `FATURA.EFATURA_HESAP` = 1 (TL belge) / 2 (USD belge). İstek `invoice.document_currency`, boşsa cari kartı (`CARI.EFATURA_HESAP`). USD yalnızca dolar takipli caride (değilse `DOCUMENT_TYPE_MISMATCH`). 16016 (USD, PBE2026000000423) `compare-golden`: para birimi ve kur alanları eşleşti; kalan farklar gönderim alanları ve elle değiştirilmiş satır adı.
- **Kur:** istekte `invoice.exchange_rate` verilirse `FATURA_KUR`, `FATURAHR`, `STOKHR`, `CARIHR` (ve kapalı faturada tahsilat/kasa) `DOVIZ_ALIS = DOVIZ_SATIS = kur` (WOLVOX'ta elle girilen kur; USD belgelerin 313/337'si). Verilmezse fatura anındaki `DOVIZ_HAREKET` alış/satış (TL belgelerin 1337/1415'i). `DOVIZ_HAREKET` bazen eski kurla güncelleniyor (bkz. `docs/edm-integration.md` "Dolar (USD) belge").
- **e-Fatura sayacı:** `SAYAC_ESF_23_GEN` → `PBE2021` + 9 hane. `EFATURA_TURU = CARI.EFATURA_KULLAN` (1).
- **Gönderim sonrası:** Döviz alanları 3 haneye yuvarlanıyor ve `YUVARLAMA_KULLAN=1` oluyor (WOLVOX'un gönderim işlemi; plan ilk kayıt halini üretir).

**Referans 16032 (2026-09-30):** Cari 429 (gönderilmedi), sayaç 22, **temel senaryo**, **dövizli kapalı fatura (kasa)**, 1 × 100 TL KDV %20 = 120. Kaydedildikten sonra düzenlenmiş. `compare-golden`: **175 kolon eşleşti.** Kalan farklar yalnızca `DEGISTIREN/DEGISTIRME_TARIHI` ile tahsilat/kasa `KAYIT_TARIHI` (ödeme penceresi 17 sn sonra kaydedilmiş).
- **Dövizli kapalı faturada** tahsilat `CARIHR` ve `KASAHR`'e de döviz alanları yazılıyor: `DOVIZ_KULLAN=1`, `DOVIZ_BIRIMI`, `DOVIZ_ALIS/SATIS` (fatura kuru), `DVZ_ATUT` / `DVZ_GLTUT = round4(genel toplam / satış kuru)` (120 / 49,0013 → 2,4489). Borç kaydındaki `DVZ_BTUT` ise başlık döviz toplamı (satır bazlı yuvarlama, 2,4490 olabilir).
- `EFATURA_SENARYO=1` (temel) doğrulandı.

**Kapalı fatura ödeme şekli (kullanıcı):** Peşin ödenen faturalarda tahsilat nakit, banka, POS vb. seçilebiliyor. Doğrulanan yalnızca **nakit/kasa** (16030, 16032). Banka ve POS için WOLVOX'ta banka tanımları gerekiyor; **canlıya geçişte ele alınacak** (kullanıcı kararı).

**Referansla henüz doğrulanmayan yollar:**
- [ ] İlk kaydı yapılmış, **düzenlenmemiş** iskontolu fatura (`DOVIZ_ALIS` farkını netleştirmek için)
- [ ] Satır iskontosu + fatura iskontosu birlikte (uygulama sırası)
- [ ] Kapalı faturada banka ve POS tahsilatı
- [ ] e-Fatura mükellefi **test** carisiyle, gönderilmemiş ilk kayıt

## 9b. İlk test yazımı (2026-09-30)

Kod: `WolvoxPlanExecutor` + `WriteGuard` + `DefaultValueProfile`, CLI `write-test`.
- **Korumalar:** `ALLOW_DIRECT_DB_WRITE=true` + `DRY_RUN=false` + `WOLVOX_WRITE_ALLOWED_DB` = hedef DB + hedef ≠ production + `--target test` + `--confirm <external_id>`. Korumaların yazmayı reddettiği önce gösterildi; birim testleri var.
- **Yazım:** Tek WRITE transaction. Generator'lar plan sırasıyla `GEN_ID(g, 1)` ile alınıyor (transaction dışı, rollback'te boşta kalır). Parametreli INSERT; tanımlayıcılar `^[A-Z0-9_]+$` ve `RDB$GENERATORS` ile doğrulanıyor. Hata olursa ROLLBACK ve SQLite'ta `FAILED` (tekrar denenebilir). Başarıda `CREATED` + fatura kimliği/numarası. Yazımdan önce durum `SENDING_TO_WOLVOX`; commit ile depo güncellemesi arasında çökme olursa aynı `external_id` duplicate olarak engellenir.
- **Varsayılan 0/'' profili:** `config/wolvox-default-zeros.json`, `capture-defaults 16028 16030 16032` ile WOLVOX faturalarından çıkarıldı. Planın doldurmadığı ve WOLVOX'un açıkça 0 veya '' yazdığı kolonlar aynı şekilde yazılıyor; trigger kolonları hariç.
- **Sonuç:** `ENT-TEST-0001` → **FATURA 16033, no 008694**, 6 kayıt, WEB test şirketi (yedek kullanıcı tarafından alındı). Geri okuma: planla 143/143 eşleşme (+6 trigger). `null-profile 16033 16028`: yalnızca `CARIHR.DVZ_ATUT(2)` 0 ↔ NULL, zararsız. Yazma izni hemen ardından kapatıldı.
- **Kullanıcı kontrolü: tamam.** WOLVOX'ta listede görünüyor, açılıyor; cari ekstresi (120 TL borç) ve stok hareketi (1 çıkış) doğru.
- **WOLVOX'ta düzenleme testi:** Kullanıcı 16033'te fiyatı 100 → 200 yaptı, nota satır ekledi. WOLVOX faturayı kendi faturası gibi işledi:
  - Tutarlar tutarlı güncellendi: satır 200, `FATURA_KDV` 200/40, `STOKHR` 200, `CARIHR` 240, `DVZ_BTUT` 4,8978 (= 4,0815 + 0,8163, kural doğrulandı).
  - `FATURAHR` yerinde UPDATE edildi. `FATURA_KDV`, `FATURA_KUR`, `STOKHR`, `CARIHR` yeni ID ile yeniden oluşturuldu (WOLVOX düzenleme semantiği).
  - `KAYDEDEN=ENTEGRASYON` korundu, `DEGISTIREN=uzak` eklendi.
  - Düzenlenen satırda `DOVIZ_ALIS` doğru kaldı (48,9131); 16029'daki "alış = satış" durumu her düzenlemede oluşmuyor.
  - Not `ACIKLAMA_2`'ye **yeni satır** olarak eklendi (çok satırlı not destekleniyor).

**İkinci test yazımı: 4 fatura (2026-09-30).** Toplu script: yazma iznini aç, sırayla yaz, ilk hatada dur, her durumda izni kapat. Tümü TEST_CARI, sayaç 22.

| external_id | Yol | FATURA / No | Kayıt | Geri okuma |
|---|---|---|---|---|
| ENT-TEST-0002 | kapalı fatura (kasa PRODOS), dövizli | 16034 / 008695 | 8 | 330 eşleşme, 0 fark |
| ENT-TEST-0003 | dövizsiz | 16035 / 008696 | 6 | 266 eşleşme, 0 fark |
| ENT-TEST-0004 | satır iskontosu %5, kuruşlu, 2 satır (141,7053) | 16036 / 008697 | 9 | 407 eşleşme, 0 fark |
| ENT-TEST-0005 | fatura iskontosu %10 (cari iskontosu), KDV 1/10/20 (297,90) | 16037 / 008698 | 12 | 534 eşleşme, 0 fark |

`null-profile` ile WOLVOX referanslarına karşı: 16037 ↔ 16031 **0 fark**. 16034 ve 16036'da yalnızca `CARIHR.DVZ_ATUT(2)` 0 ↔ NULL (zararsız). **16035'te bulgu:** dövizsiz faturada başlık döviz toplamları (`TOPLAM_*_DVZ`, `HESAPLANAN_KDV_DVZ`) NULL yazılmıştı, WOLVOX 0 yazıyor. **Düzeltildi:** plan artık 0 yazıyor. 16035 test kaydı NULL olarak kaldı.

**Referans faturaların durumu (2026-09-30):** Kullanıcı 16028–16032'yi WOLVOX'ta "sil" ile işaretledi (16031 ayrıca iptal). Kayıtlar DB'de duruyor (`SILINDI=1`); karşılaştırma araçları çalışıyor ve temel değerler birim testlerinde sabit. Silinen kapalı faturada `KASAHR` da `SILINDI=1` oluyor. `PlanComparer` artık `SILINDI/IPTAL/DEGISTIREN/DEGISTIRME_TARIHI` farklarını ayrı bir kategoride (`Lifecycle`) raporluyor.

## 10. İş kuralları (kullanıcı, 2026-09-30)

- **Düzenleme yalnızca taslakta.** Fatura ancak e-belge olarak gönderilmemişken (`EFATURA_DURUM=1`, `EFATURA_GUID` boş) düzenlenebilir. Entegrasyon gönderilmiş/resmi faturaya hiçbir koşulda yazmaz.
- **Kapalı fatura seçeneği.** WOLVOX'ta sonradan düzenleme ihtiyacı varsa resmi faturaya müdahale edilmez. Bunun yerine fatura *kapalı fatura* olarak kesilebilir: cari borçlandırılır ve tahsilatı aynı anda yapılır. DB etkisi (tahsilat hareketi `CARIHR`, kasa/banka hareketi `KASAHR`/`BANKAHR`?) referans kapalı faturayla doğrulanacak.

- **İskonto sırası.** WOLVOX'ta KDV sonrası fatura altı iskonto uygulanamıyor. Hareket (satır) bazlı iskonto, fatura altı iskonto ve cari iskontosu KDV öncesi uygulanıyor. Hesaplayıcı bununla uyumlu (satır → fatura altı, ikisi de KDV öncesi).
- **Döviz takibi (karar):** Varsayılan **cari kartına göre dövizli** (kullanıcı genelde $ ile takip ediyor): `WOLVOX_CURRENCY_TRACKING=cari`. Dolar istenmeyen faturada istekte `invoice.currency_tracking: false` gönderilir; fatura dövizsiz kesilir.
- **Kapalı fatura (öneri, varsayılan olarak uygulandı):** Kaynak sistem ödendi bilgisini `invoice.closed: true` ile gönderir; tahsilat `WOLVOX_CASH_NAME` kasasına işlenir. Banka tahsilatı doğrulanmadı.
- **Cari iskontosu** (`ISK_ORAN_CARI` / `ISK_TUTAR_CARI`): modelde yok. Cari kartındaki iskontonun kullanılıp kullanılmadığı ve entegrasyonun uygulayıp uygulamayacağı kullanıcıya soruldu. Öneri: uygulanmasın, iskontoyu kaynak sistem belirlesin.

## 11. Doğrulanması gereken senaryolar (sonraki diff'ler)

- [x] Çok satır + farklı KDV oranları (%1 / %10 / %20) (senaryo 5). %0 / KDV istisnası doğrulanmadı
- [x] Satır iskontosu (senaryo 2) ve fatura altı iskonto (senaryo 3)
- [x] e-Fatura mükellefi cari → `SAYAC_ESF_23_GEN`, `EFATURA_TURU=1` (senaryo 3)
- [ ] Döviz takibi kapalı cari/stok (TL-only) → `FATURA_KUR` yazılıyor mu
- [x] Faturanın WOLVOX'ta düzenlenmesi (senaryo 2)
- [x] İptal (senaryo 4)
- [x] Silme → soft delete (`SILINDI=1`) (senaryo 6, 7)
- [x] Kalıcı silmeyi tetikleyen WOLVOX işlemi → "veritabanından sil" (kullanıcı teyidi)
- [x] Veritabanından silme, işaretli fatura → tüm satırlar ve hareketler fiziksel silinir (senaryo 8, 16027)
- [ ] Aktif (işaretlenmemiş) faturanın doğrudan veritabanından silinmesi (16028 snapshot'ta değişmemişti)
- [ ] KDV %0 / istisna kodu (`ISTISNA_KODU`), tevkifat
- [x] `FATURAFISSAYAC` 22 / 23 / 43 satırları (önek, basamak, yıl): §12
- [x] `FATURAFISSAYAC` BLKODU=43 satırı (önek, basamak); e-Arşiv gönderim sonrası alanlar §6
- [x] Geriye tarihli fatura: §12
- [ ] Entegrasyonun yazdığı A seri faturanın WOLVOX'tan EDM'ye gönderimi (resmi numara, `FATURA_NO_ERP`)
- [ ] Geriye tarihli faturanın WEB'e gerçek yazımı + WOLVOX'ta açılıp kaydedilmesi

## 12. Sayaçlar, belge türü ve geriye tarihli fatura (production geçmişi, 2026-10-01)

WEB kopyasında salt okunur analiz (`scripts/discovery/counter-usage.sql`, `einvoice-registry.sql`, `backdated-invoices.sql`; çıktılar `docs/schema/*-web-raw.txt`, cari bilgisi yok).

**Sayaçlar:** 22 `WOLVOX_SF` "Satış Faturası Sayacı" (SF, 6 hane, seri A), 23 `WOLVOX_ESF` (ESF, 9 hane, `PBE2021`), 43 `WOLVOX_EASF` (EASF, 9 hane, `PBA`). 25 alış faturası. 22 ile açılan faturaların tamamı A seri `008…` ile kaydediliyor; gönderilince EDM numarası `FATURA_NO`'ya, A no `FATURA_NO_ERP`'ye geçiyor. 23/43 ile açılanlar `PBE2021…`/`PBA…` ile başlıyor. Yılda ~250 fatura 22 ile, ~1000–1350 fatura 23 ile, ~320–350 fatura 43 ile. e-belge türünü gönderimde `EFATURA_TURU` belirliyor (22'den iki türde de gönderim var). **Karar: entegrasyon 22 kullanır.**

**Belge türü:** `CARI.EFATURA_KULLAN` 1 = e-Fatura, 2 = e-Arşiv (FATURA.EFATURA_TURU'ya kopyalanır). `EFATURA_FIRMA` (GİB listesi) ~773 bin satır. Kart e-Arşiv + listede: 51 cari (2025+ 3 fatura). Kart e-Fatura + listede değil: 208 cari, 434 fatura sorunsuz gönderilmiş → liste eksik. Uygulama: `EInvoiceTypeCheck`.

**Geriye tarihli fatura** (2025+ satış sayaçları, kayıt günü > fatura günü; en sık 7 gün):

| Alan | WOLVOX |
|---|---|
| `FATURA.TARIHI` | seçilen gün + kayıt anının saati (ms dahil); birkaç faturada saat elle |
| `FATURA.KAYIT_TARIHI` | kayıt anı |
| `FATURA.VADESI` | 60 faturanın 45'inde kayıt günü (arayüz varsayılanı), kalanında fatura günü |
| `CARIHR` borç (`FTO_`) | `TARIHI` = fatura anı (saniye), `KAYIT_TARIHI` = kayıt anı (saniye), `VADESI` = `FATURA.VADESI` |
| `STOKHR` | `TARIHI` = fatura anı (saniye), `KAYIT_TARIHI` = kayıt anı |
| Tahsilat (`FTK_`) + `KASAHR` | 2 örnek: `TARIHI` = fatura anı, `VADESI` = fatura günü, `KAYIT_TARIHI` = kayıt anı |
| `FATURA_KUR` | 2025 örneklerinde fatura anındaki kur; birkaçında elle girilmiş kur |

`InvoicePlanBuilder` bunu `RecordTime` ile uygular; `compare-golden` 16028 279/279 değişmedi.

## 13. e-Arşiv işareti ve gönderim: 16039 (2026-10-01)

16039 (ENT-TEST-0006, entegrasyonun yazdığı 28.09 tarihli A seri 008700, TEST_CARI, dövizli) WOLVOX'ta **gönderilemedi**: fatura ekranındaki **e-Arşiv** kutusu işaretsizdi. Kullanıcı kutuyu işaretleyip kaydetti (01:05), WOLVOX "e-Arşiv gönderimi yapılsın mı?" diye sordu, Evet (01:09). Önce/sonra: `show-invoice` + snapshot (`docs/diff/wolvox-invoice-db-diff-10-earsiv-send.md`, 01:08:57 → 01:13:47 yalnızca gönderim).

**Kutu = `FATURA.EFATURA_KULLAN`** (e-Fatura carisinde etiket "e-Fatura"). Production geçmişi: gönderilmiş ~1850 faturanın (2 istisna dışında) tamamında 1; gönderilmemiş A seri 258 faturada 0 (`scripts/discovery/ebelge-flags.sql`).

| Adım | Değişenler |
|---|---|
| İşaretle + kaydet (düzenleme) | `EFATURA_KULLAN` 1, `YUVARLAMA_KULLAN` 1, `DEGISTIREN/DEGISTIRME_TARIHI`; döviz değerleri **3 haneye yuvarlandı** (`FATURAHR.DVZ_*` 2.045910… → 2.046, `STOKHR.DOVIZ_FIYATI/TUTARI`, `FATURA.TOPLAM_ALT/ARA_DVZ` 2.0459 → 2.046, `TOPLAM_GENEL_DVZ` 2.4552, `CARIHR.DVZ_BTUT` 2.4552); `FATURA_KDV/FATURA_KUR/STOKHR/CARIHR` yeni BLKODU ile yeniden yazıldı (§6 düzenleme semantiği) |
| Gönderim | yalnızca UPDATE: `FATURA_NO` = `EFATURA_FATURANO` = **PBA2026000000009**, `FATURA_NO_ERP` = 008700, `EFATURA_DURUM` 2, `EBELGE` 1, `ENTEGRATOR` 2, `EFATURA_GUID`, `EFATURA_GOND_TARIHI`, `EFATURA_ACIKLAMA='SUCCEED'`, `EFATURA_GIB_DURUM=-100`; `CARIHR/STOKHR.EVRAK_NO` yeni no; `WEBENT_LOG_TABLE`. Yeni satır yok, `FATURAHR` değişmedi |

28.09 tarihli fatura EDM'de **PBA** serisine kabul edildi (PBS'de 30.09 tarihli fatura var). §6'daki 16026'nın `YUVARLAMA_KULLAN` 0→1 belirsizliği çözüldü: düzenleme/kayıttan geliyor, gönderimden değil.

**Çözüldü (16040, 16041):** Kutu ilk kayıtta işaretliyse WOLVOX sayacı kendisi **43 (EASF)**'e çeviriyor, `YUVARLAMA_KULLAN=1` ve yuvarlama ilk kayıtta yapılıyor. 16041 (TEST_CARI, 3 × 33,335 %5 iskonto KDV %10 + 2,5 × 12,40 KDV %20, kur 49,0184) kuralları: iskonto tutarı `PARA_HASSASIYETI`'ne (5,00025 → **5,0003**, net 95,0047, genel 141,7052; işaretsiz 16029'da 5,00025 / 141,7053); döviz birim fiyatı `AYAR.STOK_FIYAT_HASSASIYETI` (3) haneye (0,680 / 0,253), döviz tutarları yuvarlanmış fiyattan (brüt = miktar × fiyat, iskonto round4, KDV Σ round4). Ayarlar: `EFATURA_AYAR.FATURA_HAREKET_FIYAT_YUVARLA=1`, `AYAR.STOK_FIYAT_HASSASIYETI=3`. Uygulama: `InvoiceCalculator(eBelgeRounding)`, `InvoicePlanBuilder(EBelge)`, `.env WOLVOX_EBELGE=true` (sayaç `WOLVOX_COUNTER_EFATURA`=23 / `WOLVOX_COUNTER_EARSIV`=43). **compare-golden 16041: 226/226.** Fatura (cari) iskontosunun yuvarlaması ve kapalı faturada tahsilat döviz tutarı ayrıca doğrulanmadı. `OTO_EFATURA_GONDERIMI` yazılmaz (gönderimi entegrasyon EDM'ye doğrudan yapacak).

**Eski not:** WOLVOX'ta kutu **ilk kayıtta** işaretliyse yuvarlama da ilk kayıtta mı yapılıyor? Geçmişte düzenlenmemiş gönderilmiş faturaların çoğunda `YUVARLAMA_KULLAN=1` (23: 969/980, 43: 274/278), 15'inde 0. Referans fatura gerekli: TEST_CARI, dövizli, kutu ilk kayıtta işaretli, gönderime "Hayır".

## 14. Alıştan iade faturası: 16046 (2026-10-02)

Kullanıcı WOLVOX'ta TEST_CARI'ye alıştan iade faturası kesti (e-Arşiv işaretli, gönderime "Hayır"); iadeye konu fatura **e-Fatura Detaylar → Fatura Bilgileri** sekmesine elle girildi (YZA2026000000001, 28.09.2026). Snapshot farkı: `docs/diff/wolvox-invoice-db-diff-12-iade.md`.

Satış faturasından farklar: `FATURA.FATURA_DURUMU` **6** (satış 1), `EFATURA_TIPI` **IADE**, `STOKHR.IADE` **1** (çıkış, `KPB_CMIK`), `CARIHR.FATURA_DURUMU` **6** (borç `KPB_BTUT`), yeni tablo **`FATURA_TEVKIFAT_IADE`** (`BLKODU` ← `FATURA_TEVKIFAT_IADE_GEN`, `BLFTKODU`, `TARIHI` = iadeye konu fatura tarihi, `EVRAK_NO` = iadeye konu fatura no). Sayaç, e-Arşiv kutusu, yuvarlama satışla aynı. Gerçek iade faturalarında da aynı tablo (13441 → DT32025000015716, 13358 → BLA2025000015715). `FATURA_DURUMU` dağılımı (2025+): 6+IADE 30 (alıştan iade), 5+IADE 469 (büyük olasılıkla satıştan iade; doğrulanmadı), 2+IADE 12.

Uygulama: API `invoice.type = "PURCHASE_RETURN"` + `invoice.return_of { invoice_no, invoice_date }` → `InvoicePlanBuilder` iade alanları + `FATURA_TEVKIFAT_IADE` satırı. **compare-golden 16046: 150/150** (iade tablosu 4/4). Kapalı iade ve internet satışlı iade reddedilir (doğrulanmadı).
## 15. Cari ve stok kartı (Kolay Fatura "Cari ekle" / "Stok ekle", 2026-10-06)

Kullanıcı kararı (2026-10-06): Kolay Fatura'dan WOLVOX'a yeni cari (firma ünvanı, VKN/TCKN, vergi dairesi, adres, il/ilçe, telefon, e-posta) ve stok (ad, barkod, satış fiyatı, KDV) kartı açılabilsin; kod WOLVOX'un sayacından gelsin. Fiyat birimi formda seçilir (varsayılan $), KDV dahil/hariç formda seçilir; referans olarak WOLVOX'un açtığı mevcut kartlar kullanıldı (yeni elle kart açılmadı).

**Kanıt:** TEST_CARI / TEST-STOK açılış farkı (`docs/wolvox-diff-test-cards.md`): yalnızca `CARI` / `STOK` + trigger'ın yazdığı `WEBENT_LOG_TABLE`; generator'lar `CARI_GEN`, `STOK_GEN`, `SAYAC_CR_1_GEN`, `SAYAC_ST_12_GEN`. Sayaç tanımları `FATURAFISSAYAC` 1 (`WOLVOX_CR`, CR, ön ek `PBE`, 4 hane) ve 12 (`WOLVOX_ST`, ST, ön ek `ST`, 5 hane). Fiyat girilen kartta WOLVOX `STOK_FIYAT`'a 8 satır yazıyor (ALIŞ FİYATI -1..-4, SATIŞ FİYATI -1..-4; `ALIS_SATIS` 1/2, `FIYAT_NO` 1–4, `HESAP` 'TL' ya da '$', `KPB_MI` 1 = TL / 2 = döviz); fiyatsız kartta (12007) hiç yok. Trigger'lar: `STOK_FIYAT_INSERT` `FIYAT_DEG_TARIHI`'ni doldurur; `STOK_FIYATUPDATE` fiyat değişince satışta `SF_ETIKET_BASILACAK=1`, alışta `ALIS_FIYATI_DEGISTI=1` yapar (WOLVOX önce 0'lı satırları yazıp sonra güncelliyor). Kart varsayılanları `AYAR`'dan (`DEPO_ADI`, `STOK_BIRIMI`, `STOK_SIP_*`, `STOK_BARKOD_TIPI`, `STOK_SERILOT_MLYESLS`, `CARI_KREDI_LIMIT_UYARI`, `CARI_KAREKOD_TRSALAN`); muhasebe kodları (120/320; 153/600/601/610/621), döviz `$`, `BIRIMLER='V01'`, `ENTRYKDVDEPARTMAN=-1` tüm son kartlarda aynı (sabit). Ayrıntılı ham çıktılar git dışı `docs/diff/card-*.txt` (`scripts/discovery/card-defaults.sql`, `card-prices.sql`, `card-settings.sql`).

**e-belge türü:** son 300 VKN'li cari: e-Fatura (`EFATURA_KULLAN=1`) carilerinde senaryo çoğunlukla 2 (TİCARİ), e-Arşiv'de 1. Yerel GİB listesi (`EFATURA_FIRMA`) eksik: listede olup kartı e-Arşiv olan 28, listede olmayıp e-Fatura olan 65 kart var. Kural: listedeyse e-Fatura (e-Arşiv seçilemez), değilse e-Arşiv; kullanıcı formda e-Fatura seçebilir (uyarılır).

**Uygulama:** `CardValidator` (Core, saf: Türkçe büyük harf il/ilçe/vergi dairesi, telefon yalnızca rakam, VKN/TCKN kontrol hanesi; TCKN'de ad = son kelime hariç, soyad = son kelime) → `CardPlanBuilder` (saf) → `CardWriteService` (mükerrer VKN/TCKN, barkod — `STOK.BARKODU` + `STOK_BARKOD`; sıradaki kod `GEN_ID(g, 0)` ile okunur) → `WolvoxPlanExecutor.ExecuteRowsAsync` (tek transaction) → `GoldenCardReader` ile geri okuma + `PlanComparer`. Profil: `config/wolvox-default-zeros.json`'a CARI 17, STOK 14, STOK_FIYAT 1 sıfır kolonu (`capture-card-defaults --cari 7195,7196,7197 --stok 12007,12006`).

**card-plan --golden (WEB):** CARI 7195 (VKN, e-Arşiv) 31/32; 7196 (VKN, e-Fatura) 30/35; STOK 12007 (fiyatsız) **28/28**; 12006 (8 fiyat satırı) 100/101; 11841'de sonradan eklenen 9. fiyat satırı (alış faturasından TL alış fiyatı) sırayı kaydırıyor. **Bilinçli farklar:** `CARI.WEB_USER_PASSW` (WOLVOX'un B2B web portalı şifresi, WOLVOX kendisi üretiyor) yazılmaz; `EIRSALIYE_KULLAN` (e-İrsaliye mükellefiyeti yerel listede yok), `CEP_TEL`, `POSTA_KODU_1` formda yok; `TEL1` yalnızca rakam (WOLVOX yazıldığı gibi saklıyor); `STOK.WEBDE_GORUNSUN` kullanıcı kutusu, yazılmaz.

**Yazma izni:** `WriteGuard` + ayrıca `.env WOLVOX_ALLOW_CARD_WRITE=true` (varsayılan false; fatura yazımından bağımsız). CLI `card-write-test` yalnızca WEB test DB'sine. Yazımlar tek tek (kilit); aynı adda stok kullanıcı onay kutusu işaretlemeden kaydedilmez.

**WEB test yazımı (2026-10-06, kullanıcı yedek aldı):** Kolay Fatura arayüzünden (yalıtılmış yerel kopya, yalnızca kart yazımı açık) stok **ST06043** (BLKODU 12008, satış fiyatı 1.101,392 $). Geri okuma planla birebir. Snapshot farkı (`docs/diff/wolvox-diff-card-write.md`): yalnızca `STOK` +1, `STOK_FIYAT` +8 (39175–39182, WOLVOX'un son satırı 39174'ün devamı → `STOK_FIYAT_GEN` doğrulandı), `WEBENT_LOG_TABLE` +1 (9 trigger çağrısı, `UPDATE OR INSERT … MATCHING` ile tek satır); generator'lar `SAYAC_ST_12_GEN` +1, `STOK_GEN` +1, `STOK_FIYAT_GEN` +8, `WEBENT_LOG_TABLE_GEN` +9. Başka tabloya dokunulmadı (TEST-STOK açılış farkıyla aynı desen). Cari yazımı WEB'de denenmedi (plan referansla doğrulandı). Canlıda açma kullanıcı kararı (2026-10-06): sunucu `.env`'ine `WOLVOX_ALLOW_CARD_WRITE=true` (kullanıcı uygular).

## 16. Alış faturası (gelen e-faturadan) — keşif (2026-10-09, yalnızca okuma, yazım yok)

Kullanıcı isteği: Gelen Faturalar'da yeşil onay → e-faturayı WOLVOX'ta tedarikçi carisine **alış faturası** olarak işle. Kararlar (2026-10-08): satır satır stoğa eşle (seçim hatırlanır), fatura no = tedarikçinin e-fatura numarası. Kullanıcı (2026-10-09): "tam anlayınca yazarız"; keşif **001'den salt okunur** (geliştirme `.env`'i sunucu kopyası olduğu için adresi düzeltilmiş, yazma/EDM bayrakları kapalı geçici kopya; `run-schema-discovery.ps1 -EnvFile`).

**WOLVOX alış faturası (001, `scripts/discovery/purchase-*.sql`, git dışı `docs/diff/purchase-*`):** `FATURA_DURUMU` **5**, sayaç **25** (AF, `AF0xxxx`; tedarikçi numarası yazılan örnek 15371 `KBE…`, sayaç 3), `EFATURA_TIPI` 'IADE' (WOLVOX varsayılanı), `EFATURA_TURU` 1, `EFATURA_DURUM` 1, `EFATURA_KULLAN` yok. 2025+ 416 tutarlı alış faturası (cari $), 32 tutarsız (yalnızca miktar: 15530, 15666). Referans 15513 (2 satır, $): `FATURAHR` satıştaki alanların aynısı; `STOKHR` **giriş** (`KPB_GMIK`, `KPB_GTUT`, `TUTAR_TURU` 1, `MALIYETE_EKLE` 1, trigger `KPB_GMIK_M`/`KPB_GFYT_M`), `ENTEGRASYON` `FT_<id>`; `CARIHR` **alacak** (`KPB_ATUT`, `DVZ_ATUT`, `ISLEM_TURU` 9, `FATURA_DURUMU` 5), `ENTEGRASYON` `FTO_<id>`; `EVRAK_NO` = `FATURA_NO`, `STOKHR/CARIHR.ACIKLAMA` = `FATURA.ACIKLAMA`. Satır fiyatının girildiği para birimi `FATURAHR.KPBDVZ`: 0 = döviz (1028 satır; 15660: 69 $ × 45,2714 = 3123,7266 TL), 1 = TL (200 satır; 15513: döviz = TL / satış kuru). Döviz karşılığı WOLVOX `DOVIZ_HAREKET` kuruyla (eski 45,2714 burada da).

**Gelen e-fatura (EDM, `edm-incoming`, `edm-incoming-get`; okundu bilgisi değişmez):** son 30 günde 70 fatura; TEMEL/TICARI, SATIS/ISTISNA, TRY/USD/EUR; bazıları `WAIT_APPLICATION_RESPONSE`. Referans çift **KBE2026000001056 ↔ 16013** (aynı gün, 21.517,03): e-faturada 4 satır (C62, KDV %20, satıcı ürün kodu = üretici parça no, alıcı kodu boş), WOLVOX'a **tek özet satır** (genel stok ST00724, satır €) girilmiş. Satıcı VKN = 16013 carisinin VKN'si. Satıcı ürün kodları 001 stok kartlarının hiçbir alanında yok → satır eşleme ilk seferde kullanıcı seçimiyle, "tedarikçi VKN + satıcı ürün kodu" olarak hatırlanmalı. WOLVOX'un `EFATURA_ESLESTIRME` tablosu tedarikçi bazında (40 kayıt, stok/hizmet eşlemesi boş) → kullanılmaz.

**Kararlar (kullanıcı, 2026-10-09):** dövizli e-faturada kur = **e-faturadaki kur** (`PricingExchangeRate`, yasal TL karşılığı; WOLVOX'a elle kur, alış = satış = kur; kur yoksa TCMB); eşlenmeyen satır → ekranda mevcut stok seçilir ya da **satırdan yeni stok kartı** açılır (Stok ekle kuralları); aynı cari + tarih + tutarda alış faturası WOLVOX'ta varsa **uyar, onayla devam**. **Açık:** tevkifat/iskonto/istisna (referans yok → açık hata); AF sayacı tüketilir mi (diff gerekir). Yazma modeli için taze bir referans (001'de tedarikçi numaralı, satır satır stoklu, tutarlı alış faturası) kullanıcı girdiğinde `compare-golden`.

**Plan kurucu (2026-10-09, yazım yok):** `InvoiceRequest.Invoice.Type = "PURCHASE"` + `supplier_invoice_no` (→ `FATURA_NO`/`EVRAK_NO`, AF sayacı tüketilmez, `BLSAYACKODU` 25 = `WOLVOX_COUNTER_PURCHASE`) + satırda `unit_price_fx` (fiyat dövizden: `KPBDVZ` yazılmaz, `DVZ_FIYATI` tam). Alışa özel: `AYAR.AF_*` (`AF_KDV_ORANI`, `AF_OTO_ACIKLAMA`, `AF_OTO_ACIKLAMA_ADET`, `AF_KPBDVZ_CR`, `AF_OTO_ACIKLAMA_BSL` → açıklamada stok adı başına ilk 10 karakter); `EFATURA_TURU` 1, `EFATURA_TIPI` 'IADE', senaryo/gönderim tipi yok; `STOKHR` giriş (`KPB_GMIK`, `KPB_GTUT`, `TUTAR_TURU` 1); `CARIHR` alacak (`KPB_ATUT`, `DVZ_ATUT`, `MUH_DURUM` 1, `KPBDVZ` yok); **döviz KDV toplamı önce toplanıp sonra yuvarlanır** (satışta Σ round4). e-belge işaretli / kapalı / iskontolu alış açık hata; geriye tarih sınırı 366 gün. **compare-golden (001, salt okunur):** 15513 **210/210**, 15660 (fiyat $'dan) **146/146**, 15510 520 eşleşme + yalnızca sonradan yeniden adlandırılan bir stok kartının adı (ve ondan türeyen açıklama). Testler `PurchasePlanTests`.

**Önizleme (2026-10-09, yazım yok):** Kolay Fatura → Gelen Faturalar → "Alışa işle" (`Web/IncomingPurchaseService.cs`, ayrıntı `docs/web-ui.md`). Gelen e-fatura → istek: `external_id` = `GELEN-<ETTN 32 hex>`, `supplier_invoice_no` = e-fatura no, `invoice_date` = e-fatura tarihi, satır KDV'si e-faturadan, birim stok kartından, miktar en fazla 3 ondalık (fazlası açık hata). TL e-faturada `unit_price` = e-faturadaki fiyat, 8 haneye yuvarlanmış (KDV dahilden geri hesaplanan fiyat devirli kesir olabilir: HFT2026000000296'da 3.500 ₺ / 1,20 = 2.916,6666…; önceden açık hataydı, 2026-10-10 canlıda görüldü → yuvarlama, toplam e-faturayla kuruş düzeyinde karşılaştırılır: 3.500,00 birebir); USD e-faturada $ takipli tedarikçide `unit_price_fx` = $ fiyat (6 haneye yuvarlanmış), `unit_price` = $ × kur (8 hane), `exchange_rate` = e-faturanın kuru (4 haneden fazla ondalık açık hata); TL caride $ fiyat TL'ye çevrilir (uyarı); € vb. takipli tedarikçi açık hata. TL e-faturada $ takipli tedarikçide kur TCMB satış ya da kullanıcının kuru (kur yoksa hata). Alışta satışa özgü "geriye tarihli / EDM serisi" uyarısı üretilmez (`InvoiceProcessor`). Mükerrer sorgusu `WolvoxWriteContextReader.ReadPurchaseCandidatesAsync` (salt okunur: `FATURA_DURUMU = 5`, silinmemiş, `FATURA_NO` = e-fatura no ya da `EFATURA_GUID` = ETTN ya da aynı `BLCRKODU` + gün). Eşleme deposu `submissions.db` → `purchase_item_map`. **Yazım (kullanıcı kararı 2026-10-09: "yazma izinlerini açalım, canlıya geçelim"):** "İşle" = `POST /incoming/purchase` → değerlendirme yeniden yapılır → kaydet (`GELEN-<ETTN>`) → `ApproveAsync(uploadEInvoice:false)`; alışta e-belge adımı hiç çalışmaz (EDM'ye bir şey gönderilmez). Koşullar: `.env WOLVOX_ALLOW_PURCHASE_WRITE=true` (ayrı bayrak; `ApproveAsync` her kaynaktan gelen PURCHASE için denetler, kapalıyken `PURCHASE_WRITE_DISABLED`) + satıştaki `ALLOW_DIRECT_DB_WRITE` / `DRY_RUN` / `WriteGuard` (production: `WOLVOX_ALLOW_PRODUCTION_WRITE` + izinli DB). Kesimde: hatasız değerlendirme, "onay gerekir" mükerrer uyarısı varsa `accept_duplicate`, önizlemede görülen TL toplam (`expected_total`, kaynak toplamı olarak kuruş kontrolü), TL e-faturada önizlemedeki kur kilitlenir. Yazım sonrası `PlanComparer` doğrulaması (satıştaki gibi). Yazılınca kullanıcının seçtiği eşlemeler hatırlanır.
- **Kanıtlar (001, salt okunur, 2026-10-09):** (1) **15475** — tedarikçi numaralı (NAF…), sayaç 25, `FATURA_DURUMU 5`: `compare-golden` 120 eşleşme; farklar yalnızca (a) kullanıcının yapıştırdığı numaranın başındaki sekme karakteri, (b) satırdaki stok kartı **€** takipli (cari $): WOLVOX satırı stok kartının dövizine göre yazıyor (`FATURAHR/STOKHR.DOVIZ_BIRIMI €`, ikinci `FATURA_KUR` satırı, `STOKHR.DVZ_GMIK/DVZ_GTUT`, `DOVIZ_HES_ISLE`, başlık döviz toplamları yuvarlanmamış) ve (c) `EBELGE` / `DVZ_HSISLE_*` = 1 (2025+ alışların 12/469'unda `EBELGE` = 1, `DVZ_HSISLE_*` 43/469; WOLVOX varsayılanı boş/0 korunur). (2) **Satır dövizi** (`scripts/discovery/purchase-line-currency.sql`): 2025+ alış satırlarının 1345/1362'sinde satır dövizi = cari dövizi ($); € takipli stok 9 satır (8'inde €). Satışta da € takipli stok $ caride 33/33 satıra € yazılmış → **€ (ya da carininkinden farklı dövizli) stok kartı alışta açık hata** (`InvoiceWriteService.CheckPurchaseLineCurrency`; TL caride $ stok da). (3) **AF sayacı** (`purchase-counter-gaps.sql`): 2026'da 4 tedarikçi numaralı kayıt iki çift hâlinde; her çiftin çevresinde AF sırası 1 atlıyor (iki kayıt, bir atlama) → kayıt başına tüketim yok; plan sayacı tüketmez (FATURA_NO tedarikçinin; AF iç numarası olmayan alışta boşluk zararsız).
- **Kur:** USD e-fatura → e-faturanın `PricingExchangeRate`'i. TL e-fatura + $ takipli tedarikçi → **fatura tarihinin** TCMB döviz satışı (`TcmbRates.UsdOnAsync`, arşiv bülteni `kurlar/yyyyMM/ddMMyyyy.xml`, bülten yoksa önceki günler) ya da kullanıcının kuru.
- **İlk canlı alış faturası** dikkatle incelenmeli: WOLVOX ekranında fatura, stok hareketi (giriş), cari alacak ve $ karşılığı; `verification.clean`.
