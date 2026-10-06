# Web arayüzü: 4 adımda kolay fatura

Aynı Windows servisinin (Wolvox.Invoice.Api) içinde, entegrasyon API'sinden **ayrı portta** çalışan, giriş korumalı fatura sihirbazı. Fatura mevcut onay akışından geçer: doğrulama → WOLVOX'a yazım (`WriteGuard`) → `WOLVOX_EBELGE=true` ve `EDM_SEND_ENABLED=true` ise EDM'ye numaralı taslak. GİB'e gönderimi kullanıcı EDM portalından yapar.

## Adımlar

1. **Cari:** ad, VKN/TCKN ya da cari kodu ile WOLVOX'ta arama (Türkçe harf duyarsız: "şeker" = "SEKER"). Kartta e-Fatura/e-Arşiv ve kamu kurumu bilgisi görünür.
2. **Ürünler:** stok arama (ad, kod, barkod); satırda adet, birim fiyat, **KDV dahil** seçimi, KDV oranı (stok kartından). Kalem düzeni kalem alanının genişliğine göre (CSS container query, ekran genişliğine göre değil): alan ≥ 900 px tek satır tablo; daha darsa ürün (seçim/arama) tam satır, altında adet / fiyat / KDV / tutar; ≤ 460 px 2×2. Yan panelli düzende ana sütun ~780 px olduğu için masaüstünde de ürün tam satır görünür.
3. **Fatura bilgileri:** tarih (bugün ya da en fazla 7 gün geri), not, peşin tahsilat (kapalı fatura, kasa).
4. **Kontrol ve kes:** sunucu önizlemesi (doğrulama, eşleştirme, tutarlar, e-belge türü/KAMU, yazma planı; WOLVOX'a yazılmaz) → onay → "Faturayı kes".

**Seçenek çubuğu** (adım çubuğunun altı, 2026-10-06): adım çubuğu gibi **tek satır** ve aynı yükseklik. Açıklamalar `title` ipucunda (EDM için ekran okuyucu metni de var). Telefonda kısa etiket ("EDM"/"WOLVOX"), PDF düğmeleri yalnızca simge. Geniş ekranda (≥1200 px) her öğenin solunda simge.
- **EDM'ye taslak gönder** (aç/kapa, varsayılan açık). Yalnızca `WOLVOX_EBELGE=true` ve `EDM_SEND_ENABLED=true` iken etkindir (`/me` → `edm_upload`). Kapalıyken `send_to_edm:false` gider. Fatura WOLVOX'a e-belge olarak yazılır ("gönderilecek" durumda), EDM'ye yüklenmez, kayıt `CREATED` kalır. UUID ayrılmadığı için `e-invoice/retry` de yüklemez. Kullanıcı e-belgeyi WOLVOX'un kendi gönderim ekranından gönderir. Bu durumda UBL WOLVOX'unkidir: eski `DVZ_KUR` gibi bilinçli farklar uygulanmaz. Eski sunucu `edm_upload` göndermez; anahtar o zaman gizlenir.
- **Fatura ₺ TL / $ USD** (tek seçim): fiyat ve belge para birimini birlikte ayarlar. USD yalnızca $ takipli caride seçilebilir. Karma durum (dolar fiyat + TL belge ya da tersi) 2./3. adımdaki ayrıntılı seçicilerle kurulur; çubuk bunu ipucu olarak gösterir.
- **PDF önizle / indir:** kesilip EDM'ye yüklenen faturada açılır (`/invoices/{id}/pdf`). Önizleme bir pencerede `blob:` iframe'iyle gösterilir; CSP'ye `frame-src blob:` eklendi (.NET ve PHP). PDF bir kez alınır, önizle ve indir aynı kopyayı kullanır. "Son kesilenler"deki PDF düğmesi de önizleme açar.

**Faturalar sayfası** (üst çubukta rozetlerin sağında "Faturalar"; `#faturalar`, aynı sayfa içinde görünüm, 2026-10-06):
- Kolay Fatura'dan kesilen, **WOLVOX'a yazılmış** faturalar (`WEB-…` kayıtları; prova/hata denemeleri listelenmez). Kaynak entegrasyonun deposu (`submissions`); cari adı WOLVOX cari listesinden, kesen kullanıcı ve kesim zamanı web denetim kaydından (`web_audit`, sonuç Created/Completed/EInvoicePending).
- **Tarih aralığı** fatura tarihine göre (geriye tarihli fatura kendi tarihinde); hazır aralıklar Bugün / Bu hafta / Bu ay / Geçen ay / Son 30 gün (varsayılan). En fazla 366 gün, 2000 kayıt. Toplam KDV dahil TL; WOLVOX'ta silinenler toplama girmez.
- **WOLVOX'taki güncel hal** salt okunur eklenir (`FATURA.BLKODU`, `FATURA_NO`, `EFATURA_DURUM`): fatura WOLVOX'ta yoksa "WOLVOX'ta silinmiş"; EDM'ye yüklenmeden kesilip WOLVOX'tan gönderilmişse numara WOLVOX'taki EDM numarası ve "WOLVOX'tan gönderildi" (`EFATURA_DURUM` 2), henüz gönderilmemişse "WOLVOX'tan gönderilecek" (1). WOLVOX'a ulaşılamazsa liste depo bilgisiyle gelir, uyarı gösterilir.
- Satırda PDF önizleme penceresini açar. EDM'deki anahtar: entegrasyonun yüklediği ETTN; yoksa (EDM'ye taslak gönder kapalıyken kesilip **WOLVOX'tan gönderilmiş** fatura, `EFATURA_DURUM` 2) WOLVOX'taki `EFATURA_GUID`, o da yoksa GİB numarası (`EFATURA_FATURANO` / `FATURA_NO`) (`WebInvoiceService.PdfKey`). WOLVOX'tan henüz gönderilmemiş faturada PDF yok. Telefonda satırlar kart düzenine geçer.
- **Son kesilenler** (yan panel): aynı kaynaktan son 5 fatura (numara, cari, durum, kesim zamanı · tutar, PDF) + "Tüm faturalar" bağlantısı.
- Uçlar: `GET /invoices?from=yyyy-MM-dd&to=yyyy-MM-dd` (web `/web/api`, geçit `/gateway/v1`, PHP `api.php?r=/invoices`), `GET /invoices/recent` (son 5).

**Mesajla doldur:** serbest metin ("ABC Yapı'ya 3 adet A4 kağıt, adedi 150 TL KDV dahil, tarih dün") yapay zekâya gider. Dönen alanlar (cari adı/VKN, ürünler, adet, fiyat, KDV dahil/hariç, KDV oranı, tarih, not, peşin) WOLVOX'ta **yerelde** aranır ve adımlar doldurulur. Tek aday ya da kod/VKN/barkod/birebir ad eşleşmesi seçili gelir. Diğer durumlarda kullanıcı seçer. Fatura **her zaman kullanıcı onayıyla** kesilir (kullanıcı kararı; `AUTO_INVOICE=false` ile uyumlu).

## Arama ve "Bunu mu demek istediniz?"

- **Kesin arama:** Türkçe harf duyarsız; aranan her kelime adda geçmeli (sıra serbest, kelime parçası olur); kod/VKN/TCKN/barkod birebir.
- **Kesin sonuç yoksa benzerlik önerisi** (`TurkishSearch.SimilarityScore`): kelime başına içerme/önek 1, ortak kök ≥ %80 → 0,85 (Türkçe ek: KAĞIDI ↔ KAĞIT), yoksa 1 − Levenshtein/uzunluk; ortalama ≥ 0,6 ve en az bir güçlü kelime. Şirket ekleri (LTD, Limited, ŞTİ, Şirketi, A.Ş., Tic., San., İnş., ve …) aranan kelimelerde zorunlu değil. En fazla 5 öneri, "Tam eşleşme yok — bunu mu demek istediniz?" şeridiyle; **öneriler asla otomatik seçilmez** (mesajla doldurmada da). Yalnızca rakamdan oluşan aramada öneri yapılmaz.
- **Ölçüm** (WEB, 7015 cari, rastgele 300; `search-eval` CLI, ad yazdırmaz): ad aynen ilk 5'te %100 (ilk sırada %97,3; kalan aynı adlı kartlar), ilk iki kelime %99,7, bir harf hatası %99,7 (ilk sırada %90,7), fazladan kelime %97,0, şirket eki açık yazılmış %100.
- API (PHP) isimle eşleştirmez (VKN → TCKN → kod); bu yalnızca web arayüzü.

## Dolar

- **Fiyat para birimi** (2. adım, ₺ TL / $ Dolar): dolar fiyat → KDV hariç $ (3 hane) × kur → TL birim fiyat (4 hane). WOLVOX'un türettiği döviz fiyatı (TL / kur, 3 hane) girilen $'a geri döner (184,388 $ × 48,878 = 9012,5167 ₺ → 184,388 $). Dolar fiyat en fazla 3 ondalık.
- **Belge para birimi** (3. adım, yalnızca $ takipli caride): TL belge (dolar karşılığı WOLVOX'ta izlenir) ya da USD belge (e-belge tutarları $). Varsayılan cari kartı (`EFATURA_HESAP`).
- **Kur:** dolar kullanılan faturada zorunlu ve düzenlenebilir. Varsayılan WOLVOX'un son `DOVIZ_HAREKET` satış kuru, **kayıt tarihiyle** gösterilir (bir günden eskiyse uyarı; tablo bazen eski kurla güncelleniyor). Girilen kur WOLVOX'a alış = satış olarak yazılır (dolar takipli caride). Dolar takipli olmayan caride $ fiyat yalnızca TL'ye çevrilir.
- Önizleme: USD belgede $ tutarlar (ara toplam, KDV, genel toplam) + TL karşılığı; satırlarda $ ve ₺ fiyat. TL belgede TL toplamlar + dolar karşılığı.
- Mesajla doldurma "dolar", "$", "USD" ifadelerinden fiyat para birimini çıkarır.

## Kurallar

- **KDV dahil fiyat** KDV hariçe 4 haneyle çevrilir (`InvoiceValidator`: unit_price ≤ 4 ondalık; kullanıcı kararı). Örnek: 1100 → 916,6667. Kuruş farkı oluşursa 4. adımda uyarı çıkar. WOLVOX'ta birim fiyat KDV hariç görünür.
- **Kamu kurumu carisi:** harcama birimi = carinin VKN'si (KAMU faturası, 4. adımda gösterilir).
- **Tutar güvencesi:** "Faturayı kes" önizlemede gösterilen genel toplamı gönderir. Ana veri arada değişmişse `TOTAL_MISMATCH` döner, fatura yazılmaz.
- **Çift fatura yok:** her sihirbaz `client_id` üretir (`external_id = WEB-<client_id>`). Yazılmış kayıt ikinci kez yazılmaz. Yazılmamış kayıt (ör. DRY_RUN) revizyonla güncellenir.
- Cari/stok listesi 5 dk önbelleklenir (salt okunur; `SILINDI=0`, `AKTIF=1`).

## Güvenlik (internete açık)

| Katman | Uygulama |
|---|---|
| Port ayrımı | `/api/*` yalnızca `API_URLS` (localhost), arayüz yalnızca `WEB_URLS` portunda. Ayrım yerel porta göre yapılır, Host başlığına göre değil |
| HTTPS | Dışarıya düz HTTP ile açılırsa servis başlamaz. `WEB_CERT_PATH` (.pfx) ya da ters vekil/tünel arkasında `http://localhost:…` + `WEB_BEHIND_PROXY=true` (yalnızca localhost'tan `X-Forwarded-*`) |
| Giriş | PBKDF2-SHA256 (600.000), en az 12 karakter. **İki adımlı doğrulama** (TOTP, Authenticator; `WEB_REQUIRE_2FA=true` varsayılan, aynı kod iki kez kullanılamaz). 5 hatalı denemede 15 dk kilit. IP başına 5 dk'da 10 deneme. Hata nedeni dışarıya söylenmez |
| Oturum | `__Host-wolvox` çerezi (HttpOnly, Secure, SameSite=Strict). İşlemsiz 30 dk, mutlak 12 saat. Her istekte kullanıcı aktif mi ve güvenlik damgası değişti mi kontrol edilir (şifre/2FA değişimi ve pasifleştirme açık oturumları düşürür). Anahtarlar `data/keys` (DPAPI) |
| İstek | CSRF (`X-CSRF-TOKEN`). Deneme sınırları: kullanıcı başına dakikada 300 istek, yapay zekâya 20. CSP (`script-src 'self'`, satır içi betik yok), `X-Frame-Options DENY`, HSTS, `no-store` |
| Kayıt | `data/web.db` → `web_audit`: giriş (sonuç kodu), yapay zekâ (yalnızca mesaj uzunluğu), fatura (kullanıcı, external_id, WOLVOX/EDM no). Mesaj içeriği loglanmaz |

Öneri: arayüzü doğrudan port açmak yerine ters vekil ya da tünel (ör. Cloudflare Tunnel, IIS/nginx + Let's Encrypt) arkasında yayınlayın. WOLVOX sunucusunda yalnızca localhost portu dinlensin.

## Yapay zekâ

OpenAI uyumlu Chat Completions (`AI_BASE_URL/chat/completions`), JSON şeması (strict). Sağlayıcı şemayı desteklemezse `json_object` ve istemdeki şema ile tekrar denenir. `<think>` blokları ve ``` çitleri temizlenir.

- `.env`: `AI_API_KEY`, `AI_MODEL`, `AI_BASE_URL` (varsayılan OpenAI), `AI_TIMEOUT_SECONDS` (varsayılan 90), `AI_NO_THINK` (varsayılan true).
- **Süre (qwen3.8-27b ölçümü, 2026-10-02):** düz istek 2 sn; tam kural metniyle düşünme açıkken 4191 token / ~80 sn, `/no_think` ile 909 token / ~19 sn, sonuç aynı. Bu yüzden istemin sonuna `/no_think` eklenir (`AI_NO_THINK=false` ile kapatılır; OpenAI modellerinde etkisiz). Sağlayıcının yüküne göre 20–60 sn sürebilir.
- Gönderilen yalnızca kullanıcının mesajı ve bugünün tarihi; WOLVOX verisi gönderilmez. Mesajdaki talimatlar uygulanmaz.
- **Sağlayıcı:** Experiential Labs (`https://api.experientiallabs.ai/v1`), çok modelli bir aracı; listede `gpt-5.6-luna` (kullanıcının baştan istediği ChatGPT-5.6-luna), `qwen3.8-27b` ve diğerleri var. `.env`'deki `qwen3.8-27b` yapıştırılan örnek koddan geldi. Fatura mesajları (cari adı, ürün, fiyat) bu sağlayıcıya gider.
- **Süre (2026-10-03, aynı istek):** qwen3.8-27b parametresiz ~52 sn (yanıtın yanında ~10.000 karakter "düşünme"; `/no_think` kapatmıyor, `enable_thinking` 400), `reasoning_effort: low` ile 5–18 sn; **gpt-5.6-luna `low` ile ~2 sn**, sonuç kusursuz. `AI_REASONING_EFFORT` (varsayılan low) gönderilir; model tanımazsa parametresiz tekrar. Uygulama günlüğü her çağrıda süre ve token sayısını yazar (içerik yazılmaz).

## Kurulum

### SSL sertifikası (Let's Encrypt, ör. encryptssl.com)

Let's Encrypt sertifikası **alan adına** verilir (IP'ye değil) ve **90 gün** geçerlidir.

1. **Alan adı:** ör. `fatura.prodos.com.tr`. DNS'te **A kaydı** → servisin çalıştığı makinenin sabit dış IP'si.
2. **Doğrulama:** **DNS doğrulaması** seçin (alan adına `_acme-challenge…` TXT kaydı). HTTP doğrulaması 80 portunda `/.well-known/acme-challenge/` dosyası sunmayı gerektirir; servis bunu sunmaz.
3. **Dosyalar:** `certificate.crt` (sertifika), `private.key` (özel anahtar), `ca_bundle.crt` (ara sertifikalar) → sunucuda `config/certs/` klasörü (git dışı). Özel anahtar yalnızca bu sunucuda durur; e-posta/sohbetle paylaşılmaz. Site CSR yükleme seçeneği sunuyorsa anahtarı kendi makinenizde üretmek daha güvenlidir.
4. **`.env`:**

   ```
   WEB_ENABLED=true
   WEB_URLS=https://0.0.0.0:443
   WEB_CERT_PATH=config/certs/certificate.crt
   WEB_CERT_KEY_PATH=config/certs/private.key
   WEB_CERT_CHAIN_PATH=config/certs/ca_bundle.crt
   ```

   `.pfx` de olur: `WEB_CERT_PATH=config/certs/web.pfx` + `WEB_CERT_PASSWORD`. Sertifika dosyası `fullchain` ise `WEB_CERT_CHAIN_PATH` gerekmez.
5. **Ağ:** modem/güvenlik duvarında yalnızca **443** bu makineye yönlendirilir. `5080` (entegrasyon API'si) ve **`3050` (Firebird)** asla dışarı açılmaz. Not: Firebird 3050 bugün public IP'den erişilebiliyor (`docs/production-readiness.md` §port kapatma); arayüzü internete açmadan önce kapatılmalı.
6. **Yenileme (her ≤ 90 gün):** yeni dosyalar aynı adlarla `config/certs/` altına konur, servis yeniden başlatılır. Bitişe 21 gün kala servis günlüğünde uyarı ve arayüzde kırmızı "SSL sertifikası N gün sonra doluyor" etiketi çıkar. Süresi dolmuş sertifikayla servis başlamaz.

Doğrulama: servis günlüğünde "Web sertifikası <alan adı>, bitiş …" satırı; tarayıcıda `https://fatura.prodos.com.tr` kilit simgesi.

### Diğer `.env` ayarları

```
AI_API_KEY=...
AI_BASE_URL=https://api.experientiallabs.ai/v1
AI_MODEL=qwen3.8-27b
WOLVOX_CASH_NAME=PRODOS
```

Kullanıcılar (şifre ekrandan gizli sorulur; 2FA anahtarı yalnızca bir kez gösterilir):

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- web-user add muhasebe --name "Muhasebe"
```

Diğer: `web-user list | password <ad> | disable <ad> | enable <ad> | unlock <ad> | reset-2fa <ad> | audit [--limit 20] [--action login|invoice|ai_parse]`. `audit` başarısız girişlerin nedenini gösterir (`BAD_PASSWORD`, `BAD_CODE`, `NO_TOTP`, `LOCKED`, `INACTIVE`, `NO_USER`). Kullanıcı adını `<ad>` gibi köşeli parantezle yazmayın (PowerShell `<` işaretini komut sanır).

**Yerel geliştirme:** `WEB_URLS=http://localhost:8090` (vekil yok). Çerezler `__Host-`/Secure olmadan kurulur, çünkü CSRF sistemi HTTP'de Secure çereze izin vermiyor. Dışarıya açılınca HTTPS ya da vekil arkasında Secure çerez zorunludur.

## Yerel deneme (2026-10-02, WEB test DB, DRY_RUN)

- Giriş (şifre + 2FA): tamam. Servis yeniden başlayınca oturum korunuyor (`data/keys`).
- **Mesajdan doldurma:** "TEST_CARI'ye 2 adet TEST-STOK, adedi 120 TL KDV dahil, tarih dün, peşin ödendi" → TEST_CARI / ST06042 seçili, 2 adet, KDV hariç 100 TL, 01.10.2026, peşin → doğrudan 4. adım. Toplam 240,00 TL (birebir).
- **Elle 4 adım:** "test cari" araması TEST_CARI'yi buldu; fiyat "1.250,50" → 3 × 1.250,50 + %20 = 4.501,80 TL; "Faturayı kes" → DRY_RUN, kayıt `APPROVAL_REQUIRED` (deneme kaydı API `cancel` ile iptal edildi).
- Port ayrımı: web portundan `/api/*` ve API portundan arayüz → 404. Girişsiz `/web/api/*` → 401. CSP, X-Frame-Options, nosniff başlıkları var; `Server` başlığı yok.
- İlk cari/stok araması WOLVOX'tan listeyi yüklediği için birkaç saniye sürer; sonrası önbellekten gelir.
- Kapalı (peşin) fatura için `.env`'de `WOLVOX_CASH_NAME` gerekli. Yoksa 4. adımda "Plan kurulamadı" hatası çıkar, tutarlar yine gösterilir. Kasa: **PRODOS** (WOLVOX'taki tek KASA kartı, BLKODU 1; WEB 2025+ 1498 kasa hareketinin hepsi). Prova planında `CARIHR` tahsilatı ve `KASAHR` `KASA_ADI = PRODOS` ile kuruluyor.

## Görünüm

Aydınlık (gündüz) kurumsal tema; koyu tema yok (`color-scheme: light`). Dış yazı tipi/kütüphane yok (CSP). Masaüstünde iki sütun: solda "Mesajla doldur" + 4 adım (adım çubuğunda seçilen cari, kalem sayısı, tarih); sağda yapışkan **Fatura özeti** (cari, belge türü, tarih, ödeme, kalem, toplam: 4. adımdan önce tahmini, sonra WOLVOX hesabı) ve **Son kesilenler** (durum rozetleri). Ürünler başlıklı tablo; 4. adım fatura kâğıdı görünümünde önizleme. Giriş sayfası: solda marka paneli, sağda form. 1080 px altında tek sütun, 820 px altında satırlar alt alta, 680 px altında sade üst çubuk.

Statik dosyalar `Cache-Control: no-cache` ile sunulur: güncellemeden sonra tarayıcı eski CSS/JS'i kullanmaz (ETag ile doğrular, değişmediyse 304).

## Kod

- `src/Wolvox.Invoice.Api/Web/`: `WebSetup` (DI, ara katmanlar, uçlar), `WebOptions`, `WebInvoiceService` (+ `WebInvoiceMapper`), `AiInvoiceParser`.
- `src/Wolvox.Invoice.Api/wwwroot/`: `index.html`, `login.html`, `js/app.js`, `js/login.js`, `css/app.css`.
  - Bu dosyalar PHP sürümüyle ortaktır; yollar görelidir.
  - Sunucu adresleri `<meta name="kf-api|kf-login|kf-home">` etiketlerinden okunur: .NET'te `web/api`, PHP'de `api.php?r=`.
  - Arayüz değişince PHP paketi yeniden üretilir: `scripts\php\package.ps1`.
- `Web/GatewayOptions.cs`, `Web/GatewaySetup.cs`: PHP geçidi (`/gateway/v1`). Ayrıntı: [../php/kolay-fatura/README.md](../php/kolay-fatura/README.md).
- `src/Wolvox.Invoice.Core/Auth/`: `PasswordHasher`, `Totp`, `WebUserStore`. `Core/Text/TurkishSearch`. `Adapters.Wolvox/WolvoxDirectory`.
- `InvoiceApiService.PreviewAsync`: önizleme (geçici depo, yazım yok).
- Uçlar (`/web/api`): `GET csrf`, `POST login`, `POST logout`, `GET me`, `GET customers?q=`, `GET stocks?q=`, `POST parse`, `POST preview`, `POST invoices`, `GET invoices/recent` (son 5), `GET invoices?from=&to=` (Faturalar sayfası), `GET invoices/{id}/pdf`.
- Testler: `tests/Wolvox.Invoice.Tests/WebTests.cs` (TOTP RFC 6238 vektörleri, kilit/damga, Türkçe arama, KDV dahil çevirme, yapay zekâ yanıtı, güvensiz ayar reddi).
