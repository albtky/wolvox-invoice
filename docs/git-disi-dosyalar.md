# Git dışı dosyalar ve gizli değerler (envanter)

Git'e girmeyen her şeyin **nerede durduğu, içinde gizli bilgi olup olmadığı ve kaybolursa nasıl geri geldiği**.

**Bu dosyada hiçbir gizli değer yoktur, olmamalıdır.** Şifre, anahtar ve token yalnızca kullanıldıkları `.env` dosyalarında durur. Asıl kopyalar kullanıcının parola yöneticisinde (kasa) tutulmalı (bölüm 3). Claude değerleri hiçbir dosyaya, belgeye ya da hafızaya yazmaz.

Güncel: 2026-10-06.

---

## 1. Gizli değerler: hangi değer nerede kullanılıyor

| Değer (`.env` anahtarı) | Geliştirme `.env` | Sunucu `.env` | Hosting `.env` | Başka yer | Değişirse / kaybolursa |
|---|---|---|---|---|---|
| Firebird SYSDBA şifresi (`WOLVOX_PASSWORD`, `WOLVOX_TEST_PASSWORD`) | var | var | – | WOLVOX/Firebird sunucusu | Firebird yöneticisi değiştirir; iki `.env` güncellenir, servis yeniden başlatılır. İleride kısıtlı kullanıcıya geçilecek (`docs/production-readiness.md` §1) |
| EDM kullanıcı / şifre (`EDM_API_USER`, `EDM_API_PASSWORD`) | var, **şifre eski** | var (güncel, 2026-10-05) | – | EDM portalı; WOLVOX `EFATURA_AYAR.WS_USER` / `WS_PWD` (şifreli) | EDM portalından değişir → WOLVOX e-Fatura ayarı + sunucu `.env` + geliştirme `.env` |
| Entegrasyon API anahtarı (`API_KEY`, `/api/v1`) | var | var (2026-10-04'te değiştirildi) | – | kaynak sistemler (henüz bağlanmadı) | Rastgele üretilir (≥ 32 karakter); kaynak sistemlere yeni değer verilir |
| PHP geçidi anahtarı (`GATEWAY_API_KEY`) | yalnızca yerel deneme | var (2026-10-04'te değiştirildi) | var (**sunucuyla aynı değer**) | – | Rastgele üretilir (≥ 32, `API_KEY`'den farklı); sunucu + hosting birlikte |
| Cloudflare Access service token (`CF_ACCESS_CLIENT_ID`, `CF_ACCESS_CLIENT_SECRET`) | – | – | var | Cloudflare Zero Trust → Service tokens: **kolay-fatura-hosting** (secret yalnızca oluşturulurken gösterilir) | Yeni token üretilir, hosting `.env` güncellenir, Access politikası yeni token'a izin verir |
| Cloudflare tünel token'ı | – | `cloudflared` Windows servisi (`service install` ile) | – | Cloudflare → Tunnels: **wolvox-fatura** | Panelden yeni komut alınıp sunucuda yeniden kurulur |
| Yapay zekâ anahtarı (`AI_API_KEY`, Experiential Labs) | var | var | – | Kökteki `ChatGPT-5.6-luna API REQUEST.txt` (**silinmeli**) | Sağlayıcı panelinden yenilenir; iki `.env` |
| KAMU faturası firma IBAN'ı | `config/edm-kamu.local.json` | `config\edm-kamu.local.json` | – | EDM'deki gönderilmiş KAMU faturası | `edm-get` + `edm-extract-config … --kamu` |
| Giriş kodu e-postası SMTP şifresi (`MAIL_SMTP_PASSWORD`; `MAIL_FROM`/`MAIL_SMTP_USER` = fatura@prodos.com.tr, `MAIL_SMTP_HOST`) | – | – | **eklenecek** (kullanıcı) | cPanel → E-posta Hesapları → fatura@prodos.com.tr (şifre kullanıcıda) | cPanel'de kutunun şifresi değiştirilir, hosting `.env` güncellenir. Şifresiz seçenek: `MAIL_TRANSPORT=mail` |
| Web kullanıcı şifreleri + TOTP sırları | `data/web.db` (.NET: `emrullahyz`, `claude-test`) | – (`WEB_ENABLED=false`) | `data/users.db` (PHP: `emrullahyz`) | Authenticator uygulaması; `C:\Users\W11\kolay-fatura-kullanici\users.db` (hosting'deki dosyanın kaynağı) | Şifre: kullanıcı bilir. .NET: `web-user password/reset-2fa`. PHP: `kolay-fatura-kullanici` klasöründeki .NET CLI (`web-user …`; sahte `.env` `WEB_USERS_DB`'yi bu `users.db`'ye yönlendirir, yapı aynı) ya da PHP 8.1'le `bin/kf-user.php` ile yerelde güncellenip hosting'e yüklenir (cPanel'de terminal yok) |
| Satış kapısı anahtarı (`PARTNER_SALES_KEY_MYP`; kaynak başına `PARTNER_SALES_KEY_<KAYNAK>`) | yalnızca yerel deneme | eklenecek | – | Mila yönetim panelinin (YP) anahtar dosyası (**aynı değer**) | Rastgele üretilir (≥ 32, `API_KEY` / `GATEWAY_API_KEY`'den farklı); sunucu `.env` ile YP anahtar dosyası birlikte güncellenir, servis yeniden başlatılır. Gizli olmayan ayarlar: `PARTNER_SALES_COMPANIES`, `SALES_ADMINS` (`docs/satis-kapisi.md`) |
| ASP.NET veri koruma anahtarı | `data/keys/` | `data\keys\` | – | – | Silinirse kendiliğinden yeniden oluşur; açık oturumlar düşer |

Projede **olmayan**, kullanıcının bildiği hesaplar: cPanel (`pdgrup`), Cloudflare, EDM portalı, GitHub (`Prodos-Bilisim`), Experiential Labs.

---

## 2. Makine bazında git dışı dosyalar

### 2.1 Geliştirme bilgisayarı (`C:\Users\W11\Documents\GitHub\wolvox-invoice`)

| Yol | İçerik | Gizli | Kaybolursa | Not |
|---|---|---|---|---|
| `.env` | Tüm ayarlar + gizliler (hedef: WEB test) | **evet** | `.env.example` + kasadaki değerler | EDM şifresi eski → güncellenmeli |
| `.env.bak-20260929040843` | Eski `.env` yedeği (2026-09-29) | **evet** | – | Gereksizse silinmeli |
| `env-kaynak.env` | Sunucu `.env`'ini tamamlamak için kopya (2026-10-05) | **evet** | – | **Silinmeli** |
| `ChatGPT-5.6-luna API REQUEST.txt` | Yapay zekâ anahtarı düz metin | **evet** | – | **Silinmeli** |
| `data/submissions.db` | Geliştirme/WEB test kayıtları (idempotency) | az (test) | Yeniden oluşur; test kayıtlarının geçmişi kaybolur | |
| `data/web.db` | .NET web kullanıcıları, denetim | **evet** (şifre özeti, TOTP) | `web-user add` | |
| `data/keys/` | Veri koruma anahtarı | **evet** | Kendiliğinden | |
| `logs/` | Günlükler (fatura içeriği yazılmaz) | hayır | – | |
| `publish/` | Sunucu ve hosting paketleri | hayır (paketlerde `.env`/db yok; betikler kontrol eder) | `scripts\deploy\publish.ps1`, `scripts\php\package.ps1` | |
| `docs/diff/` | **Gerçek müşteri verisi:** EDM referans XML/PDF, DB snapshot'ları | kişisel/ticari veri | EDM'den `edm-get`; snapshot'lar yeniden üretilemez | Paylaşılmaz |
| `config/edm-supplier.local.json` | Firma bilgisi (production'dan gönderilmiş referanstan) | ticari | `edm-extract-config --supplier` | Sunucuda da var |
| `config/edm-xslt/` | WOLVOX'un e-belge XSLT şablonu | hayır | `edm-extract-config` | Sunucuda da var |
| `config/edm-kamu.local.json` | KAMU IBAN | hassas | `edm-extract-config --kamu` | Sunucuda da var |
| `companies/<kod>/config/` (007: `edm-supplier.local.json`, `edm-xslt/`) | Çok şirketli: şirkete özel satıcı bilgisi ve XSLT (007 = Emrullah Yolasığmaz, TCKN) | ticari | 007'nin EDM'den gönderilmiş UBL'inden `edm-extract-config … --company 007` | Sunucuda `C:\WolvoxInvoiceApi\companies\007\config\` (ayrı zip `WolvoxInvoiceApi-007-yapilandirma-*.zip`) |
| `companies/<kod>/docs/diff/` | Şirkete özel referans UBL/golden çıktıları (gerçek müşteri verisi) | **gerçek müşteri verisi** | CLI `--company` komutları | Yalnızca bu bilgisayar |
| `.env` içindeki `COMPANY_007_*` | 007 Firebird kullanıcı/şifre, EDM kullanıcı/şifre, yazma bayrakları | **gizli** | elle / `scripts\deploy\add-company-007.ps1` (sunucu) | Sunucu `.env` + yerel kopya; değerler parola yöneticisinde |
| `publish/env.hosting`, `publish/env.sunucu`, `publish/env.sunucu-edm.txt` | Kullanıcıya verilen `.env` şablonları (gizli değer içerebilir) | **gizli** | Claude / elle | Yalnızca geçici; hedefe aktarıp **sil** (`publish/` git dışı) |
| `.claude/settings.local.json`, `.claude/launch.json` | Claude Code yerel ayarları | hayır | – | |
| `php/kolay-fatura/templates/`, `public/{css,js,img}/` | Yerel PHP denemesi kopyaları | hayır | `scripts\php\package.ps1 -Dev` | |
| `C:\Users\W11\kolay-fatura-kullanici\` (depo dışı) | `cli/` (CLI derlemesi), `.env` (sahte), `users.db` (PHP kullanıcısı), `kontrol/` | **evet** (`users.db`) | – | Hosting `users.db`'sinin kaynağı; yeni PHP kullanıcısı buradan |
| `C:\xampp\php\` | PHP 8.0 (yalnızca söz dizimi kontrolü) | hayır | – | Testler PHP 8.1 ister |

### 2.2 WOLVOX sunucusu (PBServer)

| Yol | İçerik | Gizli | Kaybolursa | Not |
|---|---|---|---|---|
| `C:\WolvoxInvoiceApi\.env` | **Canlı ayarlar + gizliler** (hedef prod, yazma ve EDM açık) | **evet** | Kasadaki değerler + `CLAUDE.md`'deki ayar listesi | Değişiklik kullanıcıda |
| `C:\WolvoxInvoiceApi\.env.canli-oncesi`, `.env.yazma-oncesi`, `.env.aktarim-oncesi` | Geçiş öncesi `.env` yedekleri (bazılarında eski anahtarlar) | **evet** | – | Geri dönüş için tutuluyor; gerekmiyorsa silinmeli |
| `C:\WolvoxInvoiceApi\data\submissions.db` | **Canlı fatura kayıtları:** idempotency'nin esas kaynağı, EDM UUID'leri, Faturalar sayfası; gelen e-fatura → alış için hatırlanan ürün eşlemeleri (`purchase_item_map`) | iş verisi | **Yeniden üretilemez** → `C:\WolvoxYedek` | Günlük yedek (aşağıda); güncelleme betiği de her güncellemede `_backup\` altına kopyalar |
| `C:\WolvoxInvoiceApi\data\submissions-007.db` ve `submissions.db` içindeki yeni tablolar (2026-11-05) | **`module_settings`** (modül aktif / pasif), **`company_profile`** (teklif / sipariş PDF'i için şirket bilgileri + **logo BLOB'u**, koşullar) — şirket başına; gizli değer yok | iş verisi | Yeniden girilir (logo yeniden yüklenir) | Günlük yedek `data\submissions*.db`'yi zaten kapsar; ek bir dosya yok |
| `C:\WolvoxInvoiceApi\data\web.db` | Web denetim kaydı (Faturalar sayfasındaki "Kesen" ve kesim zamanı) | az | Yeniden üretilemez | `submissions.db` ile birlikte yedeklenmeli |
| `C:\WolvoxInvoiceApi\data\keys\` | Veri koruma anahtarı | **evet** | Kendiliğinden | |
| `C:\WolvoxInvoiceApi\data\keys\secret.key` | **Mali müşavir GİB parolasını şifreleyen AES anahtarı** (32 bayt; 001 ve 007 aynı dosyayı kullanır, şifreli parola şirketin kendi deposunda: `submissions*.db` → `accountant_settings`) | **evet** (parola çözümü) | Kaybolursa kayıtlı GİB parolaları çözülemez → Ayarlar → Mali müşavir'den yeniden girilir. Günlük yedekle `keys\` aynı yedek klasörüne kopyalanır (anahtar ile veri aynı yerde) → yedek klasörünün erişimi kısıtlı kalmalı | |
| `C:\WolvoxInvoiceApi\config\` | `edm-supplier.local.json`, `edm-xslt\`, `edm-kamu.local.json` (+ paketten `wolvox-default-zeros.json`) | hassas (IBAN) | Geliştirme bilgisayarından `edm-config.zip` ile | |
| `C:\WolvoxInvoiceApi\logs\` | Günlükler | hayır | – | |
| `C:\WolvoxInvoiceApi\_backup\<zaman>\` | Her güncellemeden önceki sürüm + `submissions.db` kopyası | iş verisi | – | Birikir; ara ara temizlenebilir |
| `C:\WolvoxYedek\<yyyyMMdd-HHmm>\` | **Günlük yedek** (`scripts\backup-data.ps1`, zamanlanmış görev "WolvoxInvoiceApi Gunluk Yedek", 03:00): `data\submissions.db*`, `web.db*`, `keys\`, `config\`; `.env` yok. 30 gün tutulur; günlük `C:\WolvoxYedek\yedek.log`. Klasör yalnızca SYSTEM + Yöneticiler | iş verisi, hassas | – | Aynı diskte; ikinci konum (`-CopyTo`) önerilir |
| `C:\kurulum\` | Kurulum/güncelleme paketleri | hayır | `publish\` | |
| `cloudflared` Windows servisi | Tünel bağlantısı (token servis yapılandırmasında) | **evet** | Bölüm 1 | |

### 2.3 Hosting (cPanel `pdgrup`)

| Yol | İçerik | Gizli | Kaybolursa | Not |
|---|---|---|---|---|
| `/home/pdgrup/kolay-fatura/.env` (0600) | `GATEWAY_URL`, `GATEWAY_API_KEY`, `CF_ACCESS_CLIENT_ID/SECRET`, oturum/2FA ayarları, WhatsApp (`WHATSAPP_*`), e-posta kodu (`MAIL_*`, SMTP şifresi) | **evet** | `php/kolay-fatura/.env.example` + kasa | Yalnızca PHP anahtarları olmalı |
| `/home/pdgrup/kolay-fatura/data/users.db` (0600) | PHP kullanıcıları (şifre özeti, TOTP, e-posta, yönetici), deneme sınırı, denetim, Ayarlar sayfası ayarları (`app_settings`: posta sunucusu; SMTP şifresi şifreli) | **evet** | Yerel `kolay-fatura-kullanici\users.db` yeniden yüklenir; Ayarlar'daki posta bilgileri yeniden girilir | |
| `/home/pdgrup/kolay-fatura/data/app.key` (0600) | Ayarlar sayfasındaki SMTP şifresini şifreleyen anahtar (`.env` `APP_SECRET` verilmediyse otomatik üretilir) | **evet** (users.db ile birlikte) | Kaybolursa SMTP şifresi çözülemez: Ayarlar'dan yeniden girilir | `.env APP_SECRET` (≥ 32 karakter) önerilir; değeri parola yöneticisinde |
| `/home/pdgrup/kolay-fatura/.env` → `ADMIN_USERS`, `APP_SECRET` | Ayarlar sayfasını yönetebilen kullanıcılar; sır şifreleme anahtarı | – | Parola yöneticisi | Değerler dosyaya/sohbete yazılmaz (`APP_SECRET` gizli) |
| `/home/pdgrup/kolay-fatura/data/sessions/` | Oturum dosyaları | **evet** (kısa ömürlü) | Kendiliğinden | |
| `/home/pdgrup/public_html/fatura.prodos.com.tr/` | Sayfalar (git'teki dosyaların kopyası) | hayır | Paket | Eski zip ve boş klasörler silinecek |

### 2.4 Dış hizmetler

| Hizmet | Ne var | Not |
|---|---|---|
| Cloudflare | DNS (`prodos.com.tr`), tünel **wolvox-fatura** (`fatura-servis.prodos.com.tr` → `localhost:9091`), service token **kolay-fatura-hosting** | Access uygulaması + Service Auth politikası **doğrulanmadı**. `mail` DNS kaydına dokunulmaz |
| EDM portalı | Seriler (PBS/PBA, PBE/PBB/PRO/PRE, internet satışı PDE), taslaklar | Test taslakları silinir (`CLAUDE.md`) |
| Experiential Labs | Yapay zekâ anahtarı, model `gpt-5.6-luna` | |
| GitHub | `Prodos-Bilisim/wolvox-invoice` (private), dal `main` | |
| Authenticator uygulaması | "Kolay Fatura Web" (PHP, canlı), "PRODOS WOLVOX Fatura" (.NET, yerel) | Telefon kaybolursa: PHP'de yerelde 2FA sıfırlanıp `users.db` yüklenir; .NET'te `web-user reset-2fa` |

---

## 3. Parola yöneticisinde (kasa) tutulması önerilenler

Asıl kopyalar burada olmalı; `.env` dosyaları buradan doldurulur:

1. Firebird SYSDBA şifresi
2. EDM kullanıcı adı + şifresi
3. `API_KEY`
4. `GATEWAY_API_KEY` (sunucu + hosting aynı)
5. Cloudflare service token: Client ID + Client Secret
6. Yapay zekâ anahtarı (Experiential Labs)
7. Hesaplar: cPanel, Cloudflare, EDM portalı, GitHub, Experiential Labs
8. (Varsa) web sertifikası şifresi

---

## 4. Yapılacak temizlik ve önlemler

- [ ] Geliştirme bilgisayarı: `env-kaynak.env`, `.env.bak-20260929040843`, `ChatGPT-5.6-luna API REQUEST.txt` silinsin (değerler kasaya alındıktan sonra).
- [ ] Geliştirme `.env`: `EDM_API_PASSWORD` güncel değere.
- [ ] Sunucu: eski `.env.*` yedekleri için karar (sakla / sil).
- [ ] Sunucu: günlük yedek görevini kur (`scripts\backup-data.ps1 -Install`; servis 03:00'te birkaç saniye durur, kopyalanır, başlatılıp sağlık denetlenir) ve bir kez elle dene. İkinci konum (başka disk / ağ paylaşımı, `-CopyTo`) belirlenince görevi `-CopyTo` ile yeniden kur.
- [ ] Ara ara yedekten geri dönüş denemesi (yedekteki `submissions.db` başka bir klasörde açılabiliyor mu).
- [ ] Hosting: eski zip ve boş klasörler silinsin.
- [ ] Cloudflare: Access uygulaması + Service Auth politikası doğrulansın.
