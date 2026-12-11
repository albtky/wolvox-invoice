# Kolay Fatura — PHP sürümü

Kolay Fatura'nın paylaşımlı hosting'de (cPanel vb.) çalışan ön yüzü. Ekran, adımlar ve tasarım .NET web arayüzüyle aynıdır (aynı HTML/CSS/JS dosyaları).

```
[Tarayıcı] ── HTTPS ──▶ [PHP: giriş + 2FA + oturum]  (hosting)
                               │ HTTPS + geçit anahtarı, yalnızca hosting'in IP'sinden
                               ▼
                 [.NET servisi: PHP geçidi /gateway/v1]  (WOLVOX sunucusu)
                               ├── Firebird ─▶ [WOLVOX]
                               ├── EDM (taslak)
                               └── Yapay zekâ (mesajdan doldurma)
```

- **PHP'nin yaptığı:** giriş (şifre + doğrulama kodu), oturum, CSRF, deneme sınırı, sayfalar.
- **WOLVOX sunucusunda kalan:** cari/stok arama, "Bunu mu demek istediniz?" önerileri, mesajdan doldurma, kur, önizleme ve fatura kesme. Bunlar .NET servisinin **PHP geçidinden** yapılır.
- **PHP'nin dokunmadığı:** WOLVOX veritabanı ve EDM. Yazma, doğrulanmış tek yoldan (onay akışı, yazma kilidi, `DRY_RUN`) geçer.
- **Gizli bilgiler:**
  - Yapay zekâ anahtarı ve EDM bilgileri hosting'e hiç gitmez.
  - Hosting'de yalnızca geçit anahtarı ve kullanıcı veritabanı bulunur.

## Gereksinimler

- PHP **8.1+** ve `pdo_sqlite`, `curl`, `mbstring` eklentileri. cPanel'de "MultiPHP Manager" ve "Select PHP Version" ekranlarından ayarlanır.
- Hosting'de SSL: AutoSSL, encryptssl.com ya da Let's Encrypt.
- WOLVOX sunucusunda .NET servisi (`WolvoxInvoiceApi`) ve dışarıdan erişilebilen bir geçit portu (örnek: 9443).

## 1. WOLVOX sunucusu: PHP geçidini açın

Servisin `.env` dosyasına aşağıdaki satırlar eklenir. Örnek dosya: depo kökündeki `.env.example`.

```
GATEWAY_ENABLED=true
GATEWAY_URLS=https://0.0.0.0:9443
GATEWAY_API_KEY=<en az 32 karakter, API_KEY'den farklı>
GATEWAY_ALLOWED_IPS=<hosting'in çıkış IP'si>
```

- **Sertifika:** web arayüzüyle ortaktır (`WEB_CERT_PATH`, `WEB_CERT_KEY_PATH`, `WEB_CERT_CHAIN_PATH`; ayrıntı `docs/web-ui.md` → SSL). Sertifikanın alan adı, `GATEWAY_URL`'deki adla aynı olmalı.
- **Anahtar:** rastgele üretin ve hiçbir dosyaya ya da sohbete yazmayın:

```bash
powershell -Command "$b = New-Object byte[] 36; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)"
```

- **Hosting'in çıkış IP'si:** hosting firmasına sorun. Geçit bu listede olmayan her IP'yi 403 ile reddeder.
- **Ağ:** modemde/güvenlik duvarında yalnızca geçit portu (9443) bu makineye yönlendirilir; mümkünse yalnızca hosting IP'sine açılır. API portu (5080) ve Firebird portu (3050) **dışarıya açılmaz**.
- **Kapsam:** geçit yalnızca `/gateway/v1` uçlarına hizmet verir. Entegrasyon API'si (`/api/v1`) localhost'ta kalır ve geçit anahtarı ona erişemez.

Servisi yeniden başlatın. Günlükte `PHP geçidi=https://0.0.0.0:9443, izinli: …` satırı görünmeli.

### 1b. Cloudflare Tunnel ile (port açmadan, sertifikasız)

Alan adının DNS'i Cloudflare'de olmalı.

1. **Servis `.env`:** geçit yalnızca makinenin içine açılır. IP listesi gerekmez; tünel loopback'ten bağlanır.

   ```
   GATEWAY_ENABLED=true
   GATEWAY_URLS=http://localhost:9091
   GATEWAY_API_KEY=<en az 32 karakter, API_KEY'den farklı>
   ```

2. **Tünel:** Cloudflare Zero Trust → Networks → Tunnels → Create a tunnel (cloudflared) → Windows.
   - Gösterilen `cloudflared service install <token>` komutunu WOLVOX sunucusunda yönetici olarak çalıştırın. Token'ı hiçbir dosyaya ya da sohbete yazmayın.
   - Public hostname: `fatura-servis.<alan-adı>` → Service: `http://localhost:9091`.
3. **Erişimi kilitleyin:**
   - Zero Trust → Access → Service Auth → **Create Service Token** ile bir anahtar oluşturun.
   - Access → Applications → **Self-hosted** uygulama ekleyin: `fatura-servis.<alan-adı>`, policy **Service Auth**, bu token'a izin.
   - Böylece tünel adresine yalnızca token'ı bilen hosting girer; geçit anahtarı ikinci kilit olur.
4. **Hosting `.env`:**

   ```
   GATEWAY_URL=https://fatura-servis.<alan-adı>
   GATEWAY_API_KEY=<servisteki ile aynı>
   CF_ACCESS_CLIENT_ID=<service token Client ID>
   CF_ACCESS_CLIENT_SECRET=<service token Client Secret>
   ```

5. **Hosting alan adı da Cloudflare'den geçiyorsa (turuncu bulut):**
   - SSL/TLS modu **Full (strict)** olmalı. "Flexible" seçilirse HTTPS yönlendirmesi döngüye girer.
   - Hosting `.env`'de `CLIENT_IP_HEADER=CF-Connecting-IP` yapın. Yoksa giriş deneme sınırı herkesi tek IP sayar.
6. **E-posta:** MX kaydının gösterdiği ad (ör. `prodos.com.tr` ya da `mail.`) Cloudflare'de **gri bulut (DNS only)** olmalı. Turuncu bulutta posta alınamaz.

## 2. Paket

Depo kökünde:

```bash
powershell -ExecutionPolicy Bypass -File scripts\php\package.ps1
```

Çıktı `publish\kolay-fatura-php.zip`. İçinde iki klasör var:

| Klasör | Nereye | İçerik |
|---|---|---|
| `kolay-fatura/` | Hosting'de **web kökünün dışına** (ör. `/home/kullanici/kolay-fatura`) | Uygulama kodu, `.env`, `data/` (kullanıcılar, oturumlar) |
| `public_html/` | Web kökü (`public_html`) ya da bir alt klasör/alt alan adı | `index.php`, `login.php`, `api.php`, CSS/JS/logo |

`kolay-fatura` klasörü web kökünün içinde olursa uygulama çalışmaz ("Güvenlik: … web kökünün içinde" hatası). Bu, `.env` dosyasının ve kullanıcı veritabanının indirilmesini önler.

## 3. Hosting'de kurulum

1. Zip'teki iki klasörü yukarıdaki yerlere yükleyin.
2. `kolay-fatura/.env.example` dosyasını `kolay-fatura/.env` olarak kopyalayın, sonra `GATEWAY_URL` ve `GATEWAY_API_KEY` değerlerini doldurun.
3. cPanel'de "Force HTTPS Redirect" ayarını açın. `public_html/.htaccess` de HTTPS'e yönlendirir.
4. İlk kullanıcıyı ekleyin. cPanel'de "Terminal" ekranını kullanın:

```bash
php ~/kolay-fatura/bin/kf-user.php add muhasebe --name "Muhasebe"
```

Şifre gizli sorulur. Ardından iki adımlı doğrulama anahtarı **bir kez** gösterilir; Google/Microsoft Authenticator'a "Kurulum anahtarı gir" ile ekleyin.

Diğer komutlar:

```
php ~/kolay-fatura/bin/kf-user.php list
php ~/kolay-fatura/bin/kf-user.php password muhasebe
php ~/kolay-fatura/bin/kf-user.php disable muhasebe
php ~/kolay-fatura/bin/kf-user.php enable muhasebe
php ~/kolay-fatura/bin/kf-user.php unlock muhasebe
php ~/kolay-fatura/bin/kf-user.php reset-2fa muhasebe
php ~/kolay-fatura/bin/kf-user.php audit --limit 20
```

`audit` başarısız girişlerin nedenini gösterir: `BAD_PASSWORD`, `BAD_CODE`, `NO_TOTP`, `LOCKED`, `INACTIVE`, `NO_USER`.

**Terminal yoksa:** kullanıcı veritabanı .NET'in `data/web.db` dosyasıyla aynı yapıdadır.
1. Windows'ta .NET `web-user` komutuyla ayrı bir dosyada kullanıcı oluşturun: `.env`'de geçici olarak `WEB_USERS_DB=data/php-users.db` yapın.
2. Bu dosyayı hosting'e `kolay-fatura/data/users.db` olarak yükleyin.

### E-posta ile giriş kodu (isteğe bağlı)

Giriş ekranının 2. adımında Authenticator ve WhatsApp'ın yanında **E-posta** seçeneği: kod `MAIL_FROM` adresinden (ör. `fatura@prodos.com.tr`) kullanıcının e-postasına gider (6 hane, 5 dk geçerli, 5 yanlış denemede geçersiz, 60 sn'de bir yeniden, kullanıcı başına saatte 5; WhatsApp koduyla aynı kurallar ve aynı `login_otps` tablosu).

1. `.env`'e (0600) ekleyin: `MAIL_FROM=fatura@prodos.com.tr`, `MAIL_SMTP_HOST` (cPanel → E-posta Hesapları → fatura@ → **Connect Devices / Mail Client Manual Settings**'teki giden sunucu, ör. `cp29.hostagen.com`), `MAIL_SMTP_PORT=465` (SSL; 587 → STARTTLS), `MAIL_SMTP_USER=fatura@prodos.com.tr`, `MAIL_SMTP_PASSWORD=<kutunun şifresi>`. Sunucu sertifikası doğrulanır: sertifikası sunucu adına ait olan adı kullanın. Şifre saklamak istemezseniz `MAIL_TRANSPORT=mail` (PHP `mail()`, cPanel'in yerel posta sunucusu; `MAIL_SMTP_*` gerekmez).
2. Kullanıcının adresini tanımlayın (terminal yoksa yerelde .NET'le, sonra `users.db` yüklenir): `web-user email emrullahyz ad@firma.com` (ya da `php bin/kf-user.php email emrullahyz ad@firma.com`; `--remove` kaldırır; adres değişince açık oturumlar kapanır).
3. Giriş ekranında "Devam" → **E-posta** → "Kodu e-postaya gönder" → gelen kodu yazın. Gönderilemezse ekranda SMTP durumu görünür (şifre/adres yazılmaz), `kf-user audit` / `web_audit` `login_email` `SEND_FAILED`.

### Telefonla QR okutarak giriş (2026-12-11)

Giriş ekranında kullanıcı adı / şifre formunun altında **"Telefonla QR okutarak giriş"**: bilgisayarda bir QR kodu ve 2 haneli bir numara çıkar. Kolay Fatura'da **oturumu açık** telefonun kamerasıyla QR okutulur → telefonda `qr.php` onay sayfası açılır (bilgisayarın IP'si, tarayıcısı, hesap, kalan süre) → kullanıcı bilgisayardaki numarayı üç seçenek arasından seçer → bilgisayar (2 sn'de bir yoklar) telefonun kullanıcısıyla oturum açar. Telefonda oturum kapalıysa QR önce giriş ekranına götürür (`login.php?qr=…`), girişten sonra onay sayfasına döner. Şifreyle giriş aynen kalır.

- **Güvenlik:** istek 2 dk geçerli ve **tek kullanımlık**; QR belirteci ve yoklama sırrı 256 bit rastgele, veritabanında yalnızca SHA-256 özeti (`users.db` → `qr_logins`). Yoklama sırrı yalnızca isteği açan tarayıcının oturumunda durur: QR'ı gören başka bir tarayıcı oturum alamaz. **Numara eşleştirme:** yanlış numara isteği iptal eder (tahminle onay yok; QR'ı başka bir sayfadan okutturma girişimine karşı ek kontrol). Telefonda "Reddet, ben değilim" isteği iptal eder. Onaydan sonra şifre / 2FA değişir ya da hesap pasifleşirse (güvenlik damgası) oturum açılmaz. CSRF her iki tarafta; deneme sınırları: IP başına 5 dk'da 20 istek / 240 yoklama, telefon kullanıcısı başına 5 dk'da 30 işlem. İşlem kaydı `web_audit`: `login_qr` (`START`, `APPROVED`, `BAD_CODE`, `REJECTED`, `NOT_FOUND`, `STALE`) ve `login` `OK (qr)`.
- **Kapatmak:** `.env` `QR_LOGIN=false` (seçenek giriş ekranından kalkar, uçlar 404).
- QR ile açılan oturum, telefondaki oturumun 2FA'sına dayanır (bilgisayarda ayrıca kod istenmez). Yalnızca PHP sürümünde; .NET arayüzünde seçenek görünmez.

#### Ayarlar sayfası (2026-10-14): posta sunucusu ve kullanıcılar tarayıcıdan

Kullanıcı adına tıklayınca **Ayarlar** açılır (yalnızca PHP sürümü). Herkes kendi hesabını görür; **yöneticiler** ayrıca şunları yapar:

- **Posta sunucusu:** gönderen adresi/adı, SMTP sunucusu (alan adı; IP kabul edilmez), port (yalnızca 465 SSL / 587 STARTTLS), kullanıcı adı, şifre; "E-posta ile giriş kodunu etkinleştir" anahtarı ve "Test e-postası gönder" (yöneticinin kendi adresine). Bilgileri cPanel → E-posta Hesapları → **Connect Devices / Mail Client Manual Settings**'ten alın. Burada kaydedilen değerler `.env`'deki `MAIL_*` değerlerinin **yerine** geçer (tamamı bağımsızdır; `.env` karışmaz). Anahtar kapatılırsa e-posta kodu kapanır, değerler saklı kalır.
- **Kullanıcılar:** liste (yönetici/pasif/kilitli, yöntemler), yeni kullanıcı (kullanıcı adı, **e-posta zorunlu**, şifre, rastgele şifre üretici, yönetici kutusu), e-posta düzenleme, pasifleştirme, yönetici yapma/kaldırma, kilit açma. Sayfadan açılan kullanıcının Authenticator'ı yoktur; kullanıcı adı + şifre + e-postaya gelen kodla girer.
- **Yönetici kim:** `.env` `ADMIN_USERS=emrullahyz` (virgülle; ilk yönetici için komut satırı gerekmez) ya da `users.is_admin` (`php bin/kf-user.php admin muhasebe`, sayfadan "Yönetici yap").
- **Güvenlik:** değiştiren her işlem yöneticinin **şifresini yeniden ister** (yanlış şifre giriş denemesi sayılır, 5'te hesap kilitlenir); CSRF; yönetici dışına 403; işlem kaydı (`web_audit`: `settings_mail`, `settings_mail_test`, `settings_auth`, `user_add`, `user_email`…; **değer/şifre yazılmaz**). SMTP şifresi veritabanında **AES-256-GCM ile şifreli** (`.env` `APP_SECRET` ≥ 32 karakter önerilir; yoksa `data/app.key` otomatik üretilir ve 0600'dır, yalnızca veritabanı yedeği sızmasına karşı korur). `APP_SECRET` değişirse kayıtlı şifre çözülemez: şifreyi sayfadan yeniden girin. Şifre hiçbir yanıtta dönmez. Sayfadan yalnızca 465/587 ve alan adı kabul edilmesi, yönetici oturumu ele geçirilse bile sunucunun rastgele adres/porta bağlanmasını engeller.
- **Güvenlik notu (kullanıcı kararı 2026-10-14):** e-posta kodu Authenticator'a eşdeğer ikinci adım sayılır; posta kutusunu ele geçiren, şifreyi de biliyorsa girebilir. Yönetici hesaplarında Authenticator'ı da tanımlı tutun, posta hesabında 2FA açın, `p=quarantine` DMARC'a geçin.

- **Şirket başına ayarlar (2026-11-05):** aynı sayfada **Mali müşavir**, **Şirket bilgileri** (teklif / sipariş PDF'inin firma bloğu, banka / IBAN, koşullar, **logo**) ve **Modül Ayarları** (modülleri aktif / pasif yap) sekmeleri. Üçü de `X-Company` ile **şirket başına** .NET geçidinde tutulur; PHP yalnızca yönetici + **şifre yeniden girişi** denetimini yapıp aktarır (`Admin::COMPANY_SCOPED`: `/settings/accountant[/delete]`, `/settings/company-profile[/logo[/delete]]`, `/settings/modules`; şifre geçide gitmez, işlem kaydı `settings_*`). Logo yükleme gövdesi 2 MB'a kadar kabul edilir (`Admin::LARGE_BODY_BYTES`; diğer istekler 256 KB). Pasif modülün ucu geçitte **423** döner ve PHP bunu aynen aktarır (yapılandırma hatasına çevirmez). Ayrıntı: `docs/module-settings.md`, `docs/document-print.md`.
- **Teklif / sipariş PDF'i:** `GET api.php?r=/documents/<id>/pdf` ikili içeriği aktarır (`Content-Disposition` dosya adı yeniden temizlenir; 20 istek / dk), `GET …/documents/price?type=&code=` satır fiyatını. Gerçek PHP + gerçek geçit denemesi: `bash tests/real-stack/run.sh`.

Yerel deneme: `python -I tests/fake_smtp.py 2526` + `KF_SMTP_TEST_PORT=2526 php tests/run.php` (sahte SMTP sunucusu; `MAIL_SMTP_SECURE=none` yalnızca localhost'ta kabul edilir).

## 4. Deneme

- `https://<alan-adınız>/` adresi giriş sayfasını açar. Giriş yapın.
- Üstteki rozetler servisin durumunu gösterir: "Test ortamı" ve "Prova modu".
- "Fatura servisine ulaşılamadı" görünürse "Sorun giderme" bölümüne bakın.
- Kesilen faturalar servisin işlem kaydına `php:<kullanıcı>` olarak yazılır ve "Son kesilenler" listesinde görünür.

## Güvenlik

| Katman | Uygulama |
|---|---|
| Aktarım | HTTPS zorunlu: localhost dışında HTTP isteği yönlendirilir, API reddeder. HSTS açık. Geçide yalnızca HTTPS; sertifika doğrulanır (`GATEWAY_CA_FILE` yalnızca özel CA için) |
| Giriş | Şifre PBKDF2-SHA256 600.000 tur, en az 12 karakter. TOTP iki adımlı doğrulama (aynı kod iki kez geçmez). 5 hatada 15 dk kilit. IP başına 5 dk'da 10 deneme. Hata nedeni ekranda söylenmez. Telefonla QR girişi: 2 dk, tek kullanımlık, numara eşleştirmeli, isteği açan oturuma bağlı |
| Oturum | `__Host-kf` çerezi (HttpOnly, Secure, SameSite=Strict). İşlemsiz 30 dk, mutlak 12 saat. Girişte oturum kimliği yenilenir. Şifre/2FA değişimi ve pasifleştirme açık oturumları düşürür. Oturum dosyaları `kolay-fatura/data/sessions` altında (paylaşımlı /tmp değil) |
| İstek | CSRF belirteci (`X-CSRF-TOKEN`) + Origin / Sec-Fetch-Site denetimi. Gövde en fazla 256 KB. Kullanıcı başına dakikada 300 istek, 20 yapay zekâ isteği |
| Başlıklar | CSP (`script-src 'self'`, satır içi betik/stil yok), X-Frame-Options DENY, nosniff, Referrer-Policy no-referrer, noindex |
| Geçit | Ayrı port, ayrı anahtar (API_KEY değil), IP listesi. Anahtar yalnızca PHP sunucusunda. Geçidin 401/403'ü tarayıcıya "yapılandırma hatası" olarak döner |
| Dosyalar | `.env`, `data/` ve kod web kökünün dışında. Ayrıca `.htaccess` ile kapalı. Paket betiği `.env`/veritabanı/oturum dosyası paketlemez |

## Yerel deneme (geliştirici)

1. **WOLVOX sunucusu / geliştirme makinesi:** servisin `.env` dosyasına `GATEWAY_ENABLED=true`, `GATEWAY_URLS=http://localhost:9090` ve bir `GATEWAY_API_KEY` ekleyin. Düz HTTP yalnızca localhost'ta kabul edilir.
2. **Arayüz dosyaları:** `scripts\php\package.ps1 -Dev` komutu şablonları ve CSS/JS/logoyu `php/kolay-fatura` altına kopyalar.
3. **PHP ayarı:** `php/kolay-fatura/.env` dosyasında `GATEWAY_URL=http://localhost:9090` ve aynı anahtar olmalı.
4. **Sunucuyu başlatın:** `php -S localhost:8080 -t public` (`php/kolay-fatura` klasöründe) ve `http://localhost:8080` adresini açın.
5. **Testler:** `php tests/run.php`. Testler TOTP RFC vektörlerini, .NET şifre biçimi uyumunu, giriş/kilit akışını, deneme sınırını ve ayar denetimini kapsar.

## Sorun giderme

| Ekrandaki / kayıttaki | Neden |
|---|---|
| "Fatura servisine ulaşılamadı" (`BACKEND_UNAVAILABLE`) | Geçit portu kapalı ya da yönlendirilmemiş, servis durmuş, sertifika geçersiz ya da alan adı uyuşmuyor. Ayrıntı PHP hata günlüğünde |
| "Fatura servisi bu sunucuyu tanımadı" (`BACKEND_CONFIG`) | `GATEWAY_API_KEY` iki tarafta farklı ya da hosting IP'si `GATEWAY_ALLOWED_IPS`'te yok. Servis günlüğünde "Geçit: izinsiz IP …" ya da "anahtar hatalı" satırı görünür |
| "Güvenlik: kolay-fatura klasörü … web kökünün içinde" | Uygulama klasörü yanlış yerde |
| "Sayfa şablonu yok" | Paket betiğiyle paketlenmemiş; geliştirmede `package.ps1 -Dev` çalıştırılmamış |
| Giriş hep başarısız | `php bin/kf-user.php audit` komutu nedeni gösterir. Telefon saati kaymışsa `BAD_CODE` |
