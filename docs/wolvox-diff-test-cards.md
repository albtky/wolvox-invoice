# WOLVOX Manuel Fatura DB Diff

- ÖNCE : `176.240.28.12/3050:C:\AKINSOFT\Wolvox9\Database_FB\WEB\2022\WOLVOX.FDB` @ 2026-09-29T04:44:01 (snapshot-before-0435)
- SONRA: `176.240.28.12/3050:C:\AKINSOFT\Wolvox9\Database_FB\WEB\2022\WOLVOX.FDB` @ 2026-09-29T05:02:19 (snapshot-before)
- Yöntem: salt okunur snapshot. <= 1000 satırlı tablolarda kolon bazlı, büyük tablolarda HASH bazlı karşılaştırma. BLOB: yalnızca uzunluk. Generator: GEN_ID(g, 0).

## Değişen tablolar

| Tablo | PK | Eklenen | Silinen | Güncellenen | Not |
|---|---|---|---|---|---|
| `CARI` | BLKODU | 1 | 0 | 0 | satır: 7041 → 7042 |
| `STOK` | BLKODU | 1 | 0 | 0 | satır: 11197 → 11198 |
| `WEBENT_LOG_TABLE` | BLKODU | 2 | 0 | 0 | satır: 18355 → 18357 |

## Generator değişimleri

| Generator | Önce | Sonra | Fark |
|---|---|---|---|
| `CARI_GEN` | 7196 | 7197 | 1 |
| `SAYAC_CR_1_GEN` | 1623 | 1624 | 1 |
| `SAYAC_ST_12_GEN` | 6041 | 6042 | 1 |
| `STOK_GEN` | 12006 | 12007 | 1 |
| `WEBENT_LOG_TABLE_GEN` | 163255 | 163257 | 2 |

## Satır detayları

### CARI

**Eklendi** `BLKODU = 7197`

| Kolon | Değer |
|---|---|
| BLKODU | `7197` |
| CARIKODU | `PBE1624` |
| KAYIT_TARIHI | `2026-09-29 00:00:00.0000` |
| ADI | `TEST` |
| SOYADI | `CARI` |
| TICARI_UNVANI | `TEST_CARI` |
| VERGI_DAIRESI | `TEPECİK` |
| TEL1 | `2623333333` |
| E_MAIL | `test@test.com` |
| DOVIZ_KULLAN | `1` |
| DOVIZ_BIRIMI | `$` |
| KREDI_LIMIT_UYARI | `1` |
| MUHKODU_ALIS | `120` |
| MUHKODU_SATIS | `320` |
| ADRESI_1 | `İZMİT` |
| ILI_1 | `KOCAELİ` |
| ILCESI_1 | `İZMİT` |
| STOK_FIYATI | `1` |
| YASLANDIRMA_GRUBU | `1` |
| TC_KIMLIK_NO | `11111111111` |
| UYRUGU | `T.C.` |
| KAYDEDEN | `uzak` |
| WEB_USER_PASSW | `<gizli>` |
| AKTIF | `1` |
| ULKESI_1 | `TÜRKİYE` |
| EFATURA_KULLAN | `2` |
| ALICI_GRUBU | `1` |
| EFATURA_SENARYO | `1` |
| EFATURA_GONDTIPI | `1` |
| EFATURA_HESAP | `1` |
| POSTA_KODU_1 | `41300` |
_(NULL / boş / 0 değerli kolonlar gösterilmedi)_

### STOK

**Eklendi** `BLKODU = 12007`

| Kolon | Değer |
|---|---|
| BLKODU | `12007` |
| STOKKODU | `ST06042` |
| STOK_ADI | `TEST-STOK` |
| BIRIMI | `ADET` |
| KDV_ORANI | `20.00000000000000` |
| KAYIT_TARIHI | `2026-09-29 00:00:00.0000` |
| DOVIZ_KULLAN | `1` |
| DOVIZ_BIRIMI | `$` |
| DEPO_ADI | `PRODOSMAGAZA` |
| SIPARIS_EKLE | `1` |
| SIPARIS_MINIMUM_MIKTAR | `3` |
| SIPARIS_EKLENECEK_MIKTAR | `3` |
| MUH_ALIS | `153` |
| MUH_SATIS_YI | `600` |
| MUH_SATIS_YD | `601` |
| MUH_IADE_YI | `610` |
| MUH_IADE_YD | `610` |
| KAYDEDEN | `uzak` |
| BIRIMLER | `3` |
| ENTRYKDVDEPARTMAN | `-1` |
| AKTIF | `1` |
| SIPARIS_DURUMU | `1` |
| KDV_ORANI_ALIS | `20.00000000000000` |
| MUH_MALIYET_HESABI | `621` |
| SERILOT_MALIYET_ESLESTIR | `1` |
| KDV_ORANI_SATIS_TPT | `20.00000000000000` |
| BARKOD_TIPI | `1` |
_(NULL / boş / 0 değerli kolonlar gösterilmedi)_

### WEBENT_LOG_TABLE

**Eklendi** `BLKODU = 163256`

| Kolon | Değer |
|---|---|
| BLKODU | `163256` |
| BLMODULKODU | `7197` |
| MODUL | `CARI` |
| TARIHI | `2026-09-29 04:57:25.0000` |
| DURUMU | `I` |
_(NULL / boş / 0 değerli kolonlar gösterilmedi)_

**Eklendi** `BLKODU = 163257`

| Kolon | Değer |
|---|---|
| BLKODU | `163257` |
| BLMODULKODU | `12007` |
| MODUL | `STOK` |
| TARIHI | `2026-09-29 04:58:02.0000` |
| DURUMU | `I` |
_(NULL / boş / 0 değerli kolonlar gösterilmedi)_
