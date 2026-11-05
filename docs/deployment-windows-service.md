# Sunucu Kurulum Kılavuzu — WOLVOX Fatura Entegrasyon API (Windows servisi)

Bu kılavuz, entegrasyon API'sini WOLVOX sunucusuna (veya aynı ağdaki bir Windows makinesine) **Windows servisi** olarak kurmak, güncellemek ve kaldırmak içindir. Konuşma geçmişine ihtiyaç duymadan baştan sona izlenebilir.

> **Önemli (2026-09-30):** Production'a (şirket 001) yazma **henüz onaylanmadı**. İlk kurulumda servis `DRY_RUN=true` ve `ALLOW_DIRECT_DB_WRITE=false` ile çalışmalı. Bu modda faturaları doğrular ve onay bekletir, WOLVOX'a yazmaz. Kod ayrıca production DB'ye yazmayı engelliyor (`WriteGuard`); production yazımı ayrı bir aşamada açılacak (bkz. production hazırlık dokümanı).

---

## 1. Genel bakış

```
[Kaynak sistem / PHP]  ⇄  HTTP/JSON (X-Api-Key)  ⇄  [WolvoxInvoiceApi servisi]  ⇄  Firebird 3050  ⇄  [WOLVOX DB]
                                                      C:\WolvoxInvoiceApi\
                                                        Wolvox.Invoice.Api.exe
                                                        .env              ← ayarlar + DB şifresi (yalnız servis + yönetici okur)
                                                        config\           ← WOLVOX varsayılan 0/'' profili
                                                        data\             ← submissions.db (external_id geçmişi, audit)
                                                        logs\             ← günlük log dosyaları
```

- Servis adı: `WolvoxInvoiceApi`. Hesap: sanal servis hesabı `NT SERVICE\WolvoxInvoiceApi` (yönetici değil).
- Varsayılan dinleme: `http://localhost:5080`. Yalnızca aynı makineden erişilir.
- Başlatma: gecikmeli otomatik. Çökerse 1 dk, 1 dk, 5 dk sonra kendiliğinden yeniden başlar.

## 2. Ön koşullar (sunucu)

| Gereksinim | Not |
|---|---|
| Windows Server 2016+ / Windows 10+ (x64) | WOLVOX sunucusu ya da WOLVOX DB'ye yerel ağdan erişen bir makine |
| .NET runtime | **Varsayılan paket runtime gömülüdür** (paket kökünde `SELF_CONTAINED.txt`); sunucuya .NET kurmak **gerekmez**. Yalnızca `-FrameworkDependent` ile üretilmiş küçük paket için "ASP.NET Core Runtime 8.0.x (x64)" gerekir (kontrol: `dotnet --list-runtimes` → `Microsoft.AspNetCore.App 8.0.x`). IIS/Hosting Bundle gerekmez. |
| Yönetici (Administrator) oturumu | Kurulum betikleri yönetici PowerShell'de çalışır |
| Firebird erişimi | Servis makinesinden WOLVOX DB'ye `3050` portu. WOLVOX sunucusundaysa `localhost` kullanılır |
| Güncel WOLVOX yedeği | Kurulumdan önce (servis yazmasa bile iyi pratik) |

## 3. Paketi hazırlama (geliştirme bilgisayarında)

Depo kökünde:

```bash
powershell -ExecutionPolicy Bypass -File scripts\deploy\publish.ps1
```

- Varsayılan: .NET runtime exe'nin içine gömülü (tek dosya, ~40–70 MB). Küçük paket için `-FrameworkDependent` (sunucuda runtime gerekir).
- Önce tüm testler çalışır; başarısızsa paket üretilmez.
- Çıktılar: `publish\WolvoxInvoiceApi\` ve `publish\WolvoxInvoiceApi-<tarih>.zip`
- Pakette `.env`, `data\`, `logs\` ve gerçek veri **bulunmaz** (betik kontrol eder).

Zip dosyasını sunucuya kopyalayın (ör. `C:\Kurulum\`) ve bir klasöre açın.

## 4. İlk kurulum (sunucuda)

1. **Yönetici** olarak PowerShell açın, paketin açıldığı klasöre geçin.
2. Kurulum betiğini çalıştırın:
   ```bash
   powershell -ExecutionPolicy Bypass -File scripts\install-service.ps1
   ```
   İlk çalıştırmada `C:\WolvoxInvoiceApi\.env` yoksa betik şablondan oluşturur ve **servisi kurmadan durur**.
3. `C:\WolvoxInvoiceApi\.env` dosyasını **5. bölüme** göre doldurun.
4. Betiği **tekrar** çalıştırın. Servis kurulur, başlatılır ve `/api/health` kontrol edilir.

Farklı klasör veya servis adı için: `-InstallDir D:\WolvoxInvoiceApi -ServiceName WolvoxInvoiceApi`.

## 5. `.env` ayarları

| Anahtar | Önerilen değer | Açıklama |
|---|---|---|
| `APP_ENV` | `production` | Bilgi amaçlı |
| `API_KEY` | **rastgele, ≥ 24 karakter** | Kaynak sistemin `X-Api-Key` başlığı. Üretmek için aşağıdaki komut |
| `API_URLS` | `http://localhost:5080` | Dışarıya açmayın (bkz. 9. bölüm) |
| `WOLVOX_API_TARGET` | `prod` (veya test için `test`) | Hangi DB anahtarlarının kullanılacağı |
| `WOLVOX_HOST` / `WOLVOX_PORT` | `localhost` / `3050` (WOLVOX sunucusundaysa) | Production Firebird |
| `WOLVOX_DATABASE` | `C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB` | Aktif şirket/dönem DB'si |
| `WOLVOX_USER` / `WOLVOX_PASSWORD` | ayrı, yetkisi kısıtlı Firebird kullanıcısı | **SYSDBA kullanmayın** (production hazırlık dokümanı) |
| `WOLVOX_TEST_*` | yalnızca test hedefinde | WEB test şirketi |
| `WOLVOX_COUNTER_ID` | `22` | Fatura sayacı. **22 (WOLVOX_SF, A seri) production için de karar verildi**: gönderimde EDM numarası alır; e-Fatura/e-Arşiv ayrımını cari kartı belirler. 23/43 da kullanılabilir (cariyle uyumsuzsa onay reddedilir). |
| `WOLVOX_WRITE_USER` | `ENTEGRASYON` | Kayıtlarda "Kaydeden" |
| `WOLVOX_CURRENCY_TRACKING` | `cari` | Cari kartına göre dövizli ($); `off` dövizsiz |
| `WOLVOX_CASH_NAME` | `PRODOS` | Kapalı fatura tahsilat kasası |
| `AUTO_INVOICE` | `false` | Otomatik yazım yok; her fatura onay bekler |
| `DRY_RUN` | **`true`** | Production yazımı onaylanana kadar |
| `ALLOW_DIRECT_DB_WRITE` | **`false`** | Production yazımı onaylanana kadar |
| `WOLVOX_WRITE_ALLOWED_DB` | boş | Yazılabilecek tek DB (yazma açıldığında) |
| `SUBMISSION_DB_PATH` | `data/submissions.db` | Göreli yol: kurulum klasörüne göre |
| `LOG_RETENTION_DAYS` | `30` | Log saklama (gün) |

API anahtarı üretmek için (değeri `.env` dosyasına yapıştırın, başka yere kaydetmeyin):

```bash
powershell -NoProfile -Command "$b=New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b).TrimEnd('=').Replace('+','-').Replace('/','_')"
```

Kurulum betiği `.env` izinlerini daraltır: yalnızca SYSTEM, Yöneticiler ve servis hesabı okuyabilir.

## 6. Doğrulama

```bash
Invoke-WebRequest http://localhost:5080/api/health -UseBasicParsing | Select-Object -ExpandProperty Content
```

Beklenen: `{"status":"ok","store":"ok","wolvox":"ok"}`. `wolvox: down` ise 10. bölüme bakın.

API anahtarıyla örnek (cari arama):

```bash
Invoke-RestMethod "http://localhost:5080/api/v1/customers/search?code=PBE1624" -Headers @{ "X-Api-Key" = "<API_KEY>" }
```

Tüm uç noktalar: `docs\api.md`.

## 7. Günlük işletim

| İş | Komut |
|---|---|
| Durum | `Get-Service WolvoxInvoiceApi` |
| Durdur / Başlat / Yeniden başlat | `Stop-Service WolvoxInvoiceApi` · `Start-Service WolvoxInvoiceApi` · `Restart-Service WolvoxInvoiceApi` |
| Loglar | `C:\WolvoxInvoiceApi\logs\wolvox-api-YYYYMMDD.log` (başlangıçta hedef DB, DRY_RUN ve yazma izni yazılır) |
| Başlamazsa | Olay Görüntüleyicisi → Windows Günlükleri → Uygulama |
| `.env` değişikliği | Kaydettikten sonra `Restart-Service WolvoxInvoiceApi` (ayarlar açılışta okunur) |

**Yedekleme:** `C:\WolvoxInvoiceApi\data\submissions.db` hangi `external_id`'nin hangi WOLVOX faturasına dönüştüğünü tutar (çift fatura koruması); `data\web.db` faturayı kimin kestiğini. İkisi de yeniden üretilemez → **günlük yedek görevi** (`scripts\backup-data.ps1`):

- SQLite WAL modunda; servis açıkken düz kopya tutarsız olabilir. Betik servisi birkaç saniye durdurur ve **tüm şirketleri ve modülleri** kapsayan şunları `C:\WolvoxYedek\<yyyyMMdd-HHmm>\`'e kopyalar: `data\` klasörünün **tamamı** (her şirketin işlem kaydı `submissions.db` / `submissions-007.db` / … + WAL, içinde faturalar, sipariş/teklif, banka, tahsilat, sayım, periyodik planlar; `web.db`; `keys\`), `config\` (varsayılan şirket), `companies\<kod>\config\` (diğer şirketler; `docs` hariç), `.env`'de `data\` dışına yönlendirilmiş veritabanları (`extra\`) ve bir `yedek-ozeti.txt` (şirketler + dosya listesi). Sonra boyutları doğrular, servisi başlatıp `/api/health` denetler. `.env` varsayılan olarak kopyalanmaz (gizli değerler parola yöneticisinde); `-IncludeEnv` ile eklenebilir.
- 30 günden eski yedek klasörleri silinir. Günlük: `C:\WolvoxYedek\yedek.log`. Klasör yalnızca SYSTEM + Yöneticiler.
- Kurulum (yönetici PowerShell): `powershell -ExecutionPolicy Bypass -File C:\WolvoxInvoiceApi\scripts\backup-data.ps1 -Install` → her gün 03:00, SYSTEM hesabıyla. Saat `-At`, ikinci konum `-CopyTo \\sunucu\paylasim\klasor` (aynı diskteki yedek disk arızasına karşı korumaz).
- Deneme: `Start-ScheduledTask -TaskName 'WolvoxInvoiceApi Gunluk Yedek'`, sonra `Get-Content C:\WolvoxYedek\yedek.log -Tail 10`.
- WOLVOX'un kendi DB yedeği ayrıdır (WOLVOX tarafında).

## 8. Güncelleme

1. Geliştirme bilgisayarında yeni paketi üretin (3. bölüm) ve sunucuya kopyalayıp açın.
2. Yönetici PowerShell'de, **yeni paketin** klasöründen:
   ```bash
   powershell -ExecutionPolicy Bypass -File scripts\update-service.ps1
   ```
   - Servis durdurulur. Mevcut sürüm ve `submissions.db`, `C:\WolvoxInvoiceApi\_backup\<zaman>\` altına yedeklenir.
   - Yeni dosyalar kopyalanır; `.env`, `data\` ve `logs\` **ezilmez**.
   - Servis başlatılır ve `/api/health` kontrol edilir. **Yanıt yoksa eski sürüme otomatik dönülür.**

## 9. Güvenlik notları

- Servis varsayılan olarak **yalnızca localhost**'u dinler. Kaynak sistem (PHP) başka bir sunucudaysa iki seçenek var:
  - **Pull modeli (önerilen):** Servis PHP'den siparişleri kendisi çeker, dışarıya port açılmaz (henüz geliştirilmedi).
  - **Push modeli:** API'nin önüne **HTTPS** (IIS/nginx ters vekil + sertifika) veya VPN konur. `API_URLS` doğrudan internete açılmamalı.
- Firebird `3050` portu internete açık olmamalı (keşifte yüksek risk olarak işaretlendi). Servis DB ile aynı makinede/ağdaysa port dışarıya kapatılabilir.
- `.env` dosyası hiçbir zaman e-posta, Git veya paylaşımlı klasöre konmamalı.
- Loglarda şifre, API anahtarı veya bağlantı dizesi bulunmaz.

## 10. Sorun giderme

| Belirti | Olası neden / çözüm |
|---|---|
| Betik: "ASP.NET Core Runtime 8 bulunamadı" | Framework-dependent paket kullanılıyor: runtime'ı kurun ya da varsayılan (runtime gömülü) paketi kullanın |
| Servis hemen duruyor | `.env` yok / `API_KEY` kısa → logs ve Olay Görüntüleyicisi. Kurulum klasöründe `.env` olmalı |
| `health` → `wolvox: down` | Firebird adresi/portu (`3050`), kullanıcı/şifre, DB yolu, güvenlik duvarı. Test: `Test-NetConnection <host> -Port 3050` |
| `health` → `store: down` | `data\` klasörüne servis hesabının yazma izni (`icacls C:\WolvoxInvoiceApi\data`) |
| Port 5080 kullanımda | `.env` → `API_URLS=http://localhost:5081`, servisi yeniden başlatın |
| Türkçe karakter bozuk | DB karakter seti WIN1254 olmalı (kod bunu varsayar) |
| 401 UNAUTHORIZED | İstekte `X-Api-Key` başlığı `.env` `API_KEY` ile aynı olmalı |

## 11. Kaldırma

```bash
powershell -ExecutionPolicy Bypass -File scripts\uninstall-service.ps1
```

Servis silinir. `.env`, `data\` ve `logs\` korunur. `-RemoveFiles` ile program dosyaları da silinir (`.env` ve `data\` yine korunur).

## 12. Kurulum kontrol listesi

- [ ] WOLVOX yedeği alındı
- [ ] Paket runtime gömülü (`SELF_CONTAINED.txt` var) **veya** ASP.NET Core Runtime 8 (x64) kuruldu
- [ ] Paket `publish.ps1` ile üretildi (testler geçti) ve sunucuya kopyalandı
- [ ] `.env` dolduruldu: `API_KEY` rastgele, `DRY_RUN=true`, `ALLOW_DIRECT_DB_WRITE=false`, kısıtlı Firebird kullanıcısı
- [ ] `install-service.ps1` çalıştı, servis **Running**
- [ ] `/api/health` → `ok`
- [ ] `data\submissions.db` günlük yedeklemeye eklendi
- [ ] Firebird 3050 dışarıya kapalı (veya planlandı)
