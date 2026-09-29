# WOLVOX Şema Özeti (read-only keşif)

- Tarih: 2026-09-29
- Kaynak: `scripts/discovery/run-schema-discovery.ps1` çıktısı, [schema/wolvox-schema-raw.txt](schema/wolvox-schema-raw.txt)
- DSN: `176.240.28.12/3050:C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB`
- Yalnızca sistem tabloları okundu (READ ONLY transaction, ROLLBACK). Veri satırı okunmadı, yazma yapılmadı.

> Not: WOLVOX istemci ayarındaki `PORT=3055` Firebird portu değil. WERP9 veritabanına **3050** portundan bağlanıyor; 3055 başka bir AKINSOFT servisine ait.

## Veritabanı

| Alan | Değer |
|---|---|
| Firebird | 2.5.6, ODS 11.2, SQL dialect 3, page size 4096, forced writes açık |
| Charset | WIN1254 |
| DB oluşturma | 2024-10-17 |
| Tablo / View | 421 tablo, 0 view |
| Foreign key | **Yok.** Referans bütünlüğü tamamen uygulama (WERP9) tarafında |
| Stored procedure | 73 adet (ilk sürümde Türkçe `I` ayrıştırma hatası yüzünden 20 yazıyordu); çoğu rapor, bakiye ve fiyat hesabı (`CARI_BAKIYE`, `FATURA_KF`, `STOK_ENVANTER`, `P_SATIS_FIYATI_BUL` …). `SP_GEN_ID(ad, artım)` generator erişimi için kullanılıyor (trigger'larda). Fatura oluşturan bir procedure **yok** |

## Fatura ile ilgili tablolar

| Tablo | Kolon | Anahtar | Not |
|---|---|---|---|
| `FATURA` | 229 | PK `BLKODU` | Fatura başlığı. `FATURA_NO` indeksli ama **UNIQUE değil**. `OFFLINE_GUID` (indeksli), `SOURCE_APP`, `SOURCE_APP_OTHER`, `FATURA_NO_ERP` kolonları external_id taşımaya aday; anlamları diff ile doğrulanmalı |
| `FATURAHR` | 152 | PK `BLKODU`, `BLFTKODU` → FATURA | Fatura satırları. `BLSTKODU` → STOK.BLKODU, `STOKKODU` |
| `FATURA_KDV` | 10 | `BLFTKODU` | KDV oranı bazında matrah ve tutar kırılımı |
| `FATURA_KUR`, `FATURA_SERINO`, `FATURA_ASORTI`, `FATURA_TEVKIFAT_IADE` … | | | Yardımcı tablolar |
| `FATURAFISSAYAC` | 19 | PK `BLKODU` | Fatura numara sayaç tanımları (seri, basamak, ön ek/son ek, e-Fatura map/şablon) |
| `CARIHR` | 61 | PK `BLKODU`, `BLCRKODU` | Cari hareket. Fatura kaydı cari hareket üretiyor olabilir (`FATURA.CARIHRK_ISLE`) |
| `STOKHR` | 64 | PK `BLKODU`, `BLFHKODU` indeksli | Stok hareket. Fatura satırı stok hareketi üretiyor olabilir (`FATURA.STOKHRK_ISLE`) |
| `EFATURA_AYAR`, `EFATURA_ESLESTIRME`, `EFATURA_FIRMA` … | | | e-Fatura ayar ve eşleştirme tabloları |

`FATURA` içinde e-Fatura durum alanları da var: `EFATURA_KULLAN`, `EFATURA_DURUM`, `EFATURA_GUID`, `EFATURA_FATURANO`, `EFATURA_SENARYO`, `EFATURA_TIPI`, `EBELGE`, `ENTEGRATOR`, `OTO_EFATURA_GONDERIMI` …

## Cari / Stok

| Tablo | Anahtar | Eşleştirme alanları |
|---|---|---|
| `CARI` (176 kolon) | PK `BLKODU`, UNIQUE `CARIKODU` | `VERGI_NO`, `TC_KIMLIK_NO` (**indeks yok**), `TICARI_UNVANI`, `ADI`/`SOYADI`, `E_MAIL`, `AKTIF`, `SILINDI`, `EFATURA_KULLAN`, `EFATURA_SENARYO`, `EFATURA_POSTA_KUTUSU` |
| `STOK` (117 kolon) | PK `BLKODU`, UNIQUE `STOKKODU` | `BARKODU` (indeksli), `STOK_ADI`, `BIRIMI`, `KDV_ORANI`, `AKTIF`, `WEBDE_GORUNSUN`, `TEVKIFAT_KODU`, `KDV_ISTISNA_KODU` |

### Cari kimlik verisi kalitesi (WEB kopyası, 2026-09-29)

Veriler production'dan kopyalanmış WEB şirketinde ölçüldü; değerler yazdırılmadan sayıldı:

| Alan | Kayıt | Kontrol hanesi geçerli | Not |
|---|---|---|---|
| `VERGI_NO` 10 hane (VKN) | 1892 | 1531 (%81) | Geçmeyen 361 kaydın 213'ü tüm haneleri aynı yer tutucu (ör. `1111111111`), 2'si 0 ile başlıyor, 146'sı muhtemel yazım hatası |
| `VERGI_NO` 11 hane (TCKN) | 214 | 199 | Şahıs carilerinde TCKN `VERGI_NO` alanında da tutuluyor |
| `TC_KIMLIK_NO` | 714 | 631 | |

Sonuç: Entegrasyon geçersiz VKN/TCKN ile gelen isteği reddeder (`VALIDATION_ERROR`). WOLVOX'ta VKN'si hatalı kayıtlı bir cari VKN ile bulunamaz; bu cariler için ya kart düzeltilmeli ya da istekte `customer.code` kullanılmalı. İsimle eşleştirme yapılmaz.

## Trigger'lar (27 kullanıcı trigger'ı)

- **`WEBENTTRG_*`** (AFTER INSERT OR UPDATE [+DELETE]): `FATURA`, `CARI`, `STOK`, `STOKHR`, `STOK_FIYAT*`, `STOK_ISKONTO*`, `STOK_KATEGORI`, `SERI_NO`, `BASIT_URETIM*`, `STOK_BLOKE`, `STOK_ALTERNATIF`, `STOK_UYUMLU_MARKALAR`. Bunlar **WOLVOX Web Entegrasyon** altyapısına ait; değişiklikler büyük olasılıkla `WEBENT_LOG_TABLE` tablosuna (`MODUL`, `BLMODULKODU`, `DURUMU`, `CLIENTKODU`) yazılıyor. Trigger kaynağı henüz okunmadı.
- `CARIHRK_ONINSERT` (CARIHR, BEFORE INSERT OR UPDATE), `STOKHR_ONINSERT` (STOKHR, BEFORE INSERT OR UPDATE), `STOKHR_MALIYET_ONINSERT`
- `STOK_FIYAT_*`, `STOK_FIYAT_LISTE_DT_*`, `TRG_SA_ENT` (SATINALMA_ENTEGRASYON)

Sonuç: `FATURA` tablosuna yapılacak her doğrudan yazma, Web Entegrasyon log/senkron mekanizmasını da tetikler.

## Generator'lar (165 adet)

> Düzeltme (2026-09-29): İlk sürümde 78 generator ve "`CARI_GEN` / `CARIHR_GEN` yok" yazıyordu. Bu yanlıştı: ham çıktı ayrıştırılırken PowerShell regex'i Türkçe kültürde `[A-Z]` aralığıyla `I` harfini eşleştirmediği için adında `I` geçen generator'lar atlanmıştı. Doğru sayı 165. WEB test şirketindeki generator kümesi production ile birebir aynı.

- Tablo ID'leri: `CARI_GEN`, `CARIHR_GEN`, `FATURA_GEN`, `FATURAHR_GEN`, `FATURA_KDV_GEN`, `FATURA_KUR_GEN`, `STOK_GEN`, `STOKHR_GEN`, `WEBENT_LOG_TABLE_GEN` …
- Kart/belge kod sayaçları: `SAYAC_<KOD>_<N>_GEN` (45 adet). Diff ile **doğrulananlar**: `SAYAC_CR_1_GEN` → cari kodu (ör. `PBE1624`), `SAYAC_ST_12_GEN` → stok kodu (ör. `ST06042`). Diğerlerinin (`SAYAC_SF_22_GEN`, `SAYAC_ESF_23_GEN`, `SAYAC_EASF_43_GEN` …) anlamı test faturasıyla doğrulanacak.

## Veri tipleri – dikkat

- Tutar, fiyat, KDV ve miktar kolonları **DOUBLE PRECISION** (`FATURA` içinde 73, `FATURAHR` içinde 88 kolon). Uygulama tarafında hesaplar `Decimal` ile yapılmalı. DB'ye yazarken yuvarlama kuralı (2 hane mi, WOLVOX ayarı mı) manuel faturalarla karşılaştırılarak belirlenmeli.
- Kimlikler `BIGINT`.

## Doğrudan DB yazımı için açık sorular

1. ~~`CARI` / `CARIHR` `BLKODU` üretim yöntemi~~ → `CARI_GEN` / `CARIHR_GEN` (cari kartı için diff ile doğrulandı)
2. Fatura numarası: `FATURAFISSAYAC` ile hangi `SAYAC_*_GEN` generator'ının ilişkisi
3. Bir satış faturası kaydedildiğinde hangi tablolara kaç satır yazıldığı (`FATURA`, `FATURAHR`, `FATURA_KDV`, `CARIHR`, `STOKHR`, `WEBENT_LOG_TABLE` …)
4. `WEBENTTRG_FATURA` ve `CARIHRK_ONINSERT` trigger'larının kaynak kodu
5. `OFFLINE_GUID` / `SOURCE_APP` alanlarının WOLVOX'taki kullanımı (external_id için güvenli mi?)

Bu soruların hepsi, **test DB üzerinde** manuel fatura öncesi ve sonrası alınacak snapshot'ların karşılaştırılmasıyla (`docs/wolvox-invoice-db-diff.md`) cevaplanmalı.
