-- KAMU e-Fatura PaymentMeans IBAN'ı WOLVOX'ta nereden geliyor? (read-only; değer okunmaz)
-- Sonuç (WEB, 2026-10-02): IBAN kolonları yalnızca BANKA_HESAP.IBAN_NO (5 kartta boş), CARI.BANKA_1/2_IBAN, BANKAHR_IMPORT*;
-- EFATURA_OPSALAN'da ödeme alanı yok. KAMU faturasındaki firma IBAN'ı yalnızca bir kamu carisinin banka alanına elle girilmiş
-- → kaynak sayılmadı; IBAN gönderilmiş KAMU referansından git dışı config/edm-kamu.local.json'a çıkarılır.
SET TRANSACTION READ ONLY;

-- Adında IBAN / ödeme / e-Fatura banka-hesap geçen kolonlar
SELECT TRIM(RF.RDB$RELATION_NAME) AS TABLO, TRIM(RF.RDB$FIELD_NAME) AS KOLON
FROM RDB$RELATION_FIELDS RF JOIN RDB$RELATIONS R ON R.RDB$RELATION_NAME = RF.RDB$RELATION_NAME
WHERE COALESCE(R.RDB$SYSTEM_FLAG, 0) = 0 AND R.RDB$VIEW_BLR IS NULL
  AND (RF.RDB$FIELD_NAME LIKE '%IBAN%' OR RF.RDB$FIELD_NAME LIKE '%ODEME_S%' OR RF.RDB$FIELD_NAME LIKE '%ODEME_K%'
       OR RF.RDB$FIELD_NAME LIKE 'EFATURA%BANKA%' OR RF.RDB$FIELD_NAME LIKE 'EFATURA%HESAP%')
ORDER BY 1, 2;

-- e-Fatura opsiyonel alanlar
SELECT O.BLKODU, O.ALAN_ADI, O.ALAN_ADI_XML, O.MODUL_KODU FROM EFATURA_OPSALAN O ORDER BY O.BLKODU;

-- Firma banka hesaplarında IBAN dolu mu (değer yazdırılmaz; BANKA_HESAP API_* kolonları okunmaz)
SELECT B.BLKODU, B.HESAP_TURU, CASE WHEN COALESCE(B.IBAN_NO, '') <> '' THEN 'DOLU' ELSE '' END AS IBAN
FROM BANKA_HESAP B ORDER BY B.BLKODU;
