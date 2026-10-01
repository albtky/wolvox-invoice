-- GİB e-Fatura mükellef listesi (EFATURA_FIRMA) ile cari kartlarının (CARI.EFATURA_KULLAN) tutarlılığı (read-only).
-- Yalnızca sayılar; cari bilgisi içermez.
-- Kullanım: run-schema-discovery.ps1 -Sql einvoice-registry.sql -Out einvoice-registry-raw.txt [-Target test|prod]
SET TRANSACTION READ ONLY;

-- Liste dolu mu, ne kadar güncel? (SURUM: liste sürümü olabilir, doğrulanmadı)
SELECT COUNT(*) AS LISTE_ADET, COUNT(DISTINCT VERGI_NO) AS FARKLI_VKN, MIN(SURUM) AS MIN_SURUM, MAX(SURUM) AS MAX_SURUM
FROM EFATURA_FIRMA;

-- Aktif cariler: kart e-Fatura işareti x GİB listesinde var mı
SELECT X.KART_EFATURA, X.GIB, COUNT(*) AS CARI_ADET
FROM (SELECT COALESCE(C.EFATURA_KULLAN, -1) AS KART_EFATURA,
             CASE WHEN EXISTS (SELECT 1 FROM EFATURA_FIRMA E
                               WHERE E.VERGI_NO = C.VERGI_NO OR E.VERGI_NO = C.TC_KIMLIK_NO) THEN 'LISTEDE' ELSE 'LISTEDE_DEGIL' END AS GIB
      FROM CARI C
      WHERE COALESCE(C.VERGI_NO, '') <> '' OR COALESCE(C.TC_KIMLIK_NO, '') <> '') X
GROUP BY X.KART_EFATURA, X.GIB
ORDER BY 1, 2;

-- 2025+ satış faturaları: fatura e-belge türü x alıcının GİB listesinde olup olmadığı
SELECT X.EFATURA_TURU, X.GIB, COUNT(*) AS FATURA_ADET
FROM (SELECT F.EFATURA_TURU,
             CASE WHEN EXISTS (SELECT 1 FROM EFATURA_FIRMA E WHERE E.VERGI_NO = F.VERGI_NO) THEN 'LISTEDE' ELSE 'LISTEDE_DEGIL' END AS GIB
      FROM FATURA F
      WHERE F.BLSAYACKODU IN (22, 23, 43) AND F.TARIHI >= '2025-01-01'
        AND COALESCE(F.SILINDI, 0) = 0 AND COALESCE(F.IPTAL, 0) = 0) X
GROUP BY X.EFATURA_TURU, X.GIB
ORDER BY 1, 2;
