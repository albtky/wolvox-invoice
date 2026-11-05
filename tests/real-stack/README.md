# Gerçek yığın denemesi (PHP sitesi + gerçek .NET servisi, iki şirket)

**Amaç:** birim testlerin ve `tests/ui-harness`in göremediği bağlantıları denemek: tarayıcı → **gerçek PHP sitesi** (oturum, CSRF, `Admin.php` yönetici + şifre, `api.php` aktarımı) → **gerçek .NET geçidi** (`GatewaySetup`, `CompanyRuntime` şirket kapsayıcıları, DI kayıtları, `ModuleGuard`) → iki şirketin SQLite depoları. Ayrıca .NET web arayüzünün gerçek `WebSetup` rotaları. (CLAUDE.md: "yeni servis / uç eklenince yalıtılmış örnekle bir gerçek istek at" — yalnızca `CompanyRuntime`'a kaydedilen servis tüm geçit yollarını 500 yapar, birim testi bunu yakalamaz.)

| Parça | Gerçek mi? |
|---|---|
| .NET servisi (`dotnet publish` çıktısı), iki şirket **001 + 007**, PHP geçidi, .NET web arayüzü | **gerçek** |
| PHP sitesi (`php -S`, depodaki `php/kolay-fatura` + `wwwroot` arayüzü) | **gerçek** |
| İşlem kaydı (SQLite, şirket başına ayrı dosya), modül ayarları, şirket profili + logo | **gerçek** |
| WOLVOX (Firebird) | **yok**: adresler sahte, bağlantı reddedilir → PDF stok kodu + cari ünvanıyla üretilir (yumuşak düşme de denenmiş olur); `/documents/price` 500 verir (nedeni Firebird, DI değil: betik günlükten doğrular) |
| Kullanıcılar / anahtarlar | Her koşuda rastgele; hiçbir gizli değer dosyaya / depoya yazılmaz; geçici klasör bitince silinir |

## Çalıştırma
```bash
bash tests/real-stack/run.sh          # ~40 sn; KF_KEEP=1 geçici klasörü korur (günlükler, indirilen PDF'ler: <klasör>/out)
```
`KF_SINGLE_FILE=1 bash tests/real-stack/run.sh`: servisi sunucu paketiyle **aynı biçimde** (tek dosya + gömülü runtime + sıkıştırma; Linux hedefli) yayımlayıp aynı 43 denetimi koşar — paketlemeden önce tek dosyaya özgü sorunları (gömülü yazı tipi, yerel SQLite, `Assembly.Location`) yakalamak için.
Gerekenler: `dotnet` SDK 8, `php` 8.1+, `node` + `playwright` (bulut oturumlarında hazır), `python3`, poppler (`pdftotext`, `pdfimages`). Portlar: `KF_PORT_API` 5191, `KF_PORT_GATEWAY` 9291, `KF_PORT_WEB` 8091, `KF_PORT_PHP` 8081.

## Neleri denetler (43 denetim)
- PHP girişi, 15 menü bağlantısı, şirket seçici (001 / 007)
- **Teklif PDF'i**: PHP üzerinden indirme (dosya adı, `%PDF`), şirket bilgisi, iskontolu toplam, Türkçe karakter, WOLVOX yokken yumuşak düşme; **Yazdır** aynı PDF'i getirir (metin birebir)
- **Şirket sınırı**: 007'de yalnızca 007'nin belgesi / unvanı / logosu; başka şirketin belge kimliği 404
- **Şirket bilgileri + logo** (PHP `Admin.php` + şifre + geçit; yanlış şifre reddi; `data_base64` alanı; 256 KB'ı aşan istek gövdesi): çıktıya yansır
- **Modül Ayarları** (şirket başına): Banka kapat → menü anında kalkar, 423 `MODULE_INACTIVE` PHP'den aktarılır (yapılandırma hatasına dönüşmez), açıklama paneli, yenilemede kalıcı, 001 etkilenmez; Teklifler kapat (bağlı Üretim işaretlenir) → teklif uçları 423 / sipariş ucu açık → yeniden açınca **veri geri gelir**
- Yönetici olmayan kullanıcı: sekmeler yok, `GET /settings/modules` ve `/settings/company-profile` 403
- **.NET web arayüzü**: `/web/api/me` modül listesi, PDF rotası, `/documents/price` (türsüz 400), yönetim ucu yok; PHP'den kapatılan modül burada da 423 (aynı şirket deposu)
