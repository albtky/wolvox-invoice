-- Rapor modülü keşfi (read-only; ad/tutar yok): FATURA_DURUMU kodlarının anlamı stok/cari yönünden çıkarılır.
-- Satış: stok çıkış + cari borç · Alış: stok giriş + cari alacak · Satıştan iade: giriş + alacak · Alıştan iade: çıkış + borç
SET TRANSACTION READ ONLY;

-- 1) 2025+ dağılım: durum × tip × sayaç × e-belge tipi
SELECT F.FATURA_DURUMU, F.FATURA_TIPI, F.BLSAYACKODU, F.EFATURA_TIPI, COUNT(*) AS ADET
FROM FATURA F
WHERE F.TARIHI >= '2025-01-01' AND COALESCE(F.SILINDI, 0) = 0
GROUP BY 1, 2, 3, 4
ORDER BY 1, 5 DESC;

-- 2) Durum başına stok yönü (STOKHR giriş/çıkış miktarı dolu satır sayısı)
SELECT F.FATURA_DURUMU,
       SUM(IIF(COALESCE(S.KPB_GMIK, 0) <> 0, 1, 0)) AS STOK_GIRIS,
       SUM(IIF(COALESCE(S.KPB_CMIK, 0) <> 0, 1, 0)) AS STOK_CIKIS
FROM FATURA F JOIN STOKHR S ON S.ENTEGRASYON = 'FT_' || F.BLKODU
WHERE F.TARIHI >= '2025-01-01' AND COALESCE(F.SILINDI, 0) = 0
GROUP BY 1
ORDER BY 1;

-- 3) Durum başına cari yönü (CARIHR borç/alacak)
SELECT F.FATURA_DURUMU,
       SUM(IIF(COALESCE(C.KPB_BTUT, 0) <> 0, 1, 0)) AS CARI_BORC,
       SUM(IIF(COALESCE(C.KPB_ATUT, 0) <> 0, 1, 0)) AS CARI_ALACAK
FROM FATURA F JOIN CARIHR C ON C.ENTEGRASYON = 'FTO_' || F.BLKODU
WHERE F.TARIHI >= '2025-01-01' AND COALESCE(F.SILINDI, 0) = 0
GROUP BY 1
ORDER BY 1;

-- 4) KDV dökümü kapsamı: FATURA_KDV satırı olan faturalar ve oranlar (muhasebe dökümünde oran bazında matrah/KDV)
SELECT K.KDV_ORANI, COUNT(*) AS ADET, SUM(IIF(COALESCE(K.TEVKIFAT_TUTARI, 0) <> 0, 1, 0)) AS TEVKIFATLI
FROM FATURA_KDV K JOIN FATURA F ON F.BLKODU = K.BLFTKODU
WHERE F.TARIHI >= '2025-01-01' AND COALESCE(F.SILINDI, 0) = 0
GROUP BY 1
ORDER BY 1;
