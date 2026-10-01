-- Fatura ekranındaki "e-Arşiv" / "e-Belge" işaretleri hangi kolonlar? (read-only; cari bilgisi yok)
-- Satış sayaçları, 2025+: sayaç x e-belge durumu x aday bayrak kolonları
-- Kullanım: run-schema-discovery.ps1 -Sql ebelge-flags.sql -Out ebelge-flags-raw.txt [-Target test|prod]
SET TRANSACTION READ ONLY;

SELECT F.BLSAYACKODU AS SAYAC, F.EFATURA_TURU AS TUR, F.EFATURA_DURUM AS DURUM,
       COALESCE(F.EFATURA_KULLAN, -1) AS EFATURA_KULLAN,
       COALESCE(F.OTO_EFATURA_GONDERIMI, -1) AS OTO_GONDERIM,
       COALESCE(F.EBELGE, -1) AS EBELGE,
       COALESCE(F.ENTEGRATOR, -1) AS ENTEGRATOR,
       COUNT(*) AS ADET
FROM FATURA F
WHERE F.BLSAYACKODU IN (22, 23, 43) AND F.TARIHI >= '2025-01-01'
  AND COALESCE(F.SILINDI, 0) = 0 AND COALESCE(F.IPTAL, 0) = 0
GROUP BY 1, 2, 3, 4, 5, 6, 7
ORDER BY 1, 2, 3, 4, 5, 6, 7;

-- Gönderilmiş faturalar: hiç düzenlenmemiş (DEGISTIREN boş) olanlarda YUVARLAMA_KULLAN ne?
-- (16039'da e-Arşiv işaretleyip kaydetme YUVARLAMA_KULLAN=1 ve DVZ 3 hane yuvarlama getirdi; gönderim için gerekli mi?)
SELECT F.BLSAYACKODU AS SAYAC, F.EFATURA_DURUM AS DURUM,
       CASE WHEN COALESCE(F.DEGISTIREN, '') = '' THEN 'DUZENLENMEMIS' ELSE 'DUZENLENMIS' END AS DUZENLEME,
       COALESCE(F.YUVARLAMA_KULLAN, -1) AS YUVARLAMA, COUNT(*) AS ADET
FROM FATURA F
WHERE F.BLSAYACKODU IN (22, 23, 43) AND F.TARIHI >= '2025-01-01'
  AND COALESCE(F.SILINDI, 0) = 0 AND COALESCE(F.IPTAL, 0) = 0
GROUP BY 1, 2, 3, 4
ORDER BY 1, 2, 3, 4;
