-- Sayaç kullanımı (read-only): faturalar hangi sayaçla kesilmiş ve e-belge olarak gönderilmiş mi?
-- Kullanım: run-schema-discovery.ps1 -Sql counter-usage.sql -Out counter-usage-raw.txt [-Target test|prod]
SET TRANSACTION READ ONLY;

SELECT * FROM FATURAFISSAYAC S
WHERE S.BLKODU IN (SELECT DISTINCT F.BLSAYACKODU FROM FATURA F WHERE F.FATURA_TIPI = 1)
ORDER BY S.BLKODU;

-- FATURA_TIPI = 1 alış faturalarını da içeriyor (sayaç 25 "Alış Faturası"); satış sayaçları 22/23/43.
-- GIB_NO: gönderimde resmi numara almış (EFATURA_FATURANO dolu).
SELECT EXTRACT(YEAR FROM F.TARIHI) AS YIL, F.BLSAYACKODU, F.EFATURA_TURU,
       COUNT(*) AS ADET,
       SUM(CASE WHEN COALESCE(F.EFATURA_FATURANO, '') <> '' THEN 1 ELSE 0 END) AS GIB_NO,
       MAX(F.TARIHI) AS SON_TARIH
FROM FATURA F
WHERE F.FATURA_TIPI = 1 AND COALESCE(F.SILINDI, 0) = 0 AND COALESCE(F.IPTAL, 0) = 0
GROUP BY 1, 2, 3
ORDER BY 1, 2, 3;

-- 2025+ satış sayaçları: ilk (ERP) numaranın biçimi ve e-belge durumu (1 gönderilecek, 2 gönderildi).
-- ERP_ONEK: gönderilmişse FATURA_NO_ERP, değilse FATURA_NO'nun ilk 3 karakteri.
SELECT F.BLSAYACKODU, F.EFATURA_TURU, F.EFATURA_DURUM,
       SUBSTRING(COALESCE(NULLIF(F.FATURA_NO_ERP, ''), F.FATURA_NO) FROM 1 FOR 3) AS ERP_ONEK,
       COUNT(*) AS ADET
FROM FATURA F
WHERE F.BLSAYACKODU IN (22, 23, 43) AND F.TARIHI >= '2025-01-01'
  AND COALESCE(F.SILINDI, 0) = 0 AND COALESCE(F.IPTAL, 0) = 0
GROUP BY 1, 2, 3, 4
ORDER BY 1, 2, 3, 4;
