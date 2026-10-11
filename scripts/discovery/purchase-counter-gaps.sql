-- Alış faturasında tedarikçi numarası elle yazılınca AF sayacı (25) ilerliyor mu? (read-only; ad/tutar yok)
-- Yöntem: sayaç 25 ile kaydedilmiş faturalar kayıt sırasıyla (BLKODU); AF numaraları ardışıksa ve aralarına tedarikçi
-- numaralı kayıt giriyorsa, AF numarasında boşluk olup olmadığına bakılır. Silinenler de listelenir (boşluk nedeni olabilir).
SET TRANSACTION READ ONLY;

SELECT BLKODU, SAYACTIPI, BASAMAK_SAYISI, BASINA_EKLE FROM FATURAFISSAYAC WHERE BLKODU IN (3, 25);


SELECT F.BLKODU, F.FATURA_DURUMU, IIF(F.FATURA_NO STARTING WITH 'AF', 'AF', 'TEDARIKCI') AS TUR,
       IIF(F.FATURA_NO STARTING WITH 'AF', F.FATURA_NO, '') AS AF_NO, CHAR_LENGTH(TRIM(F.FATURA_NO)) AS UZ,
       COALESCE(F.SILINDI, 0) AS SIL, F.KAYDEDEN, F.KAYIT_TARIHI
FROM FATURA F
WHERE F.BLSAYACKODU = 25 AND F.KAYIT_TARIHI >= '2026-01-01'
ORDER BY F.BLKODU;
