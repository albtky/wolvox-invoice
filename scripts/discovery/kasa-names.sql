-- Kapalı fatura kasası (WOLVOX_CASH_NAME): KASA kartları ve kullanım (read-only)
SET TRANSACTION READ ONLY;

-- Kasa kartları
SELECT K.BLKODU, '[' || K.KASA_ADI || ']' AS KASA_ADI FROM KASA K ORDER BY K.BLKODU;

-- 2025+ kasa hareketlerinde kullanılan kasa adları (kapalı fatura tahsilatı dahil)
SELECT '[' || H.KASA_ADI || ']' AS KASA_ADI, COUNT(*) AS HAREKET, MAX(H.TARIHI) AS SON
FROM KASAHR H WHERE H.TARIHI >= '2025-01-01'
GROUP BY 1 ORDER BY 2 DESC;
