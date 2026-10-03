# CLAUDE.md

AKINSOFT WOLVOX 9 ERP'ye güvenli ve izlenebilir fatura entegrasyonu + EDM üzerinden e-belge (PRODOS BİLİŞİM). Kullanıcıyla **Türkçe** konuşulur.

WOLVOX ile ilgili görevlerde `.claude/skills/wolvox-invoice-automation/SKILL.md` de geçerlidir. Bu dosyadaki güncel kararlar SKILL.md'deki genel önerilerin önüne geçer.

## Şu anki durum (2026-10-02)

| Aşama | Durum |
|---|---|
| Keşif, şema, manuel fatura diff analizi | Tamam |
| Çekirdek (doğrulama, eşleştirme, decimal hesap, idempotency) | Tamam |
| Yazma planı + referans fatura karşılaştırması | Tamam (16028: 282/282; e-belge 16041: 228/228; iade 16046: 151/151) |
| Fatura tarihi (geriye tarihli, 7 gün) | Tamam; WEB'de yazıldı (16039) ve WOLVOX'tan EDM'ye gönderildi |
| e-belge yazımı (`WOLVOX_EBELGE=true`) | Tamam: kutu işaretli, sayaç cariye göre 23/43, WOLVOX e-belge yuvarlaması |
| UBL üretimi | Tamam: WOLVOX'un EDM'ye gönderdiği XML'le birebir (yalnızca bilinçli farklar; 11 referans) |
| KAMU faturası | Tamam (UBL + API kontrolü): 7 KAMU referansı (PBE…401–424) yalnızca `CARI_BAKIYE` farkı. IBAN git dışı `config/edm-kamu.local.json` (`edm-extract-config … --kamu`). EDM'ye KAMU taslağı **yüklenmedi** (gerçek kurum carisi gerekir) |
| Barkodlu stok | Tamam: `FATURAHR.BARKODU` = `STOK.BARKODU` (16016/16015 farksız) |
| EDM web servisi | **Taslak** akışı WEB'de uçtan uca çalışıyor: API onay → WOLVOX yazımı → UBL → `LoadInvoice` → numara WOLVOX'a geri yazım |
| Alıştan iade | Tamam (yazım + UBL): referans 16046 (compare-golden 150/150), API `type: PURCHASE_RETURN` + `return_of`; WOLVOX iade UBL'iyle (PBE…588) eşleşiyor. API uçtan uca: API-EDM-0002 → WEB 16047 → EDM taslak **PBS2026000000130** (IADE + İadeye Konu Olan Faturalar), geri yazıldı |
| İnternet satışı | Tamam (taslak): kullanıcı EDM'de **PDE** serisini tanımladı; API-EDM-0001 `e-invoice/retry` ile **PDE2026000000001** aldı, WOLVOX'a geri yazıldı (COMPLETED) |
| HTTP API v1 + Windows servisi paketi | Tamam; servis **henüz hiçbir makinede kurulmadı** |
| **Web arayüzü (4 adımda kolay fatura)** | Tamam, **yerelde denendi** (`docs/web-ui.md`; WEB test DB, DRY_RUN): giriş + 2FA, aydınlık kurumsal tasarım, mesajdan doldurma (Experiential Labs; `reasoning_effort: low` ile qwen ~9 sn, **gpt-5.6-luna ~2 sn** — `.env` modeli kullanıcı onayıyla değişecek), elle 4 adım, **dolar fiyat ve USD belge** (önizleme denendi), prova kesme, port ayrımı, güvenlik başlıkları. `.env`'de `AI_*` + `WEB_ENABLED=true`, `WEB_URLS=http://localhost:8090` (yalnızca yerel). Kullanıcılar: `emrullahyz` (aktif); `claude-test` (pasif, deneme). **İnternete açma** (sertifika/vekil/tünel) bekliyor. Kapalı fatura kasası `.env` `WOLVOX_CASH_NAME=PRODOS` (WOLVOX'taki tek KASA kartı; `scripts/discovery/kasa-names.sql`) |
| **Gerçek gönderim (GİB)** | **Model (kullanıcı kararı 2026-10-02):** entegrasyon numaralı taslak yükler + numarayı WOLVOX'a yazar → kullanıcı **EDM portalından "Gönder"**. `SendInvoice` kodda yok ve şimdilik gerekmiyor (EDM sorusu engel değil). Taslak silinirse WOLVOX'ta numaralı fatura kalır |
| **Production'a yazma** | **KAPALI.** Engeller: `docs/production-readiness.md` §0 |

**Sıradaki işler:**
1. (Önerildi, onay bekliyor) Taslak takibi: entegrasyonun yüklediği taslakların EDM durumunu (taslak / gönderildi / silindi) salt okunur listeleyen CLI + API.
2. Production engelleri (gerçek kullanımın asıl kapısı) (yazma kilidi, kısıtlı Firebird kullanıcısı, yedek provası). Sunucu kurulumunda git dışı `config/` dosyaları (firma, XSLT, KAMU IBAN) ayrıca kopyalanır.
3. Satıştan iade: kullanıcı "şimdilik önemli değil" dedi.

**PHP bağlantı modeli (push/pull): kullanıcı "daha sonra bakacağım" dedi; kendisi açmadan tekrar sorma.**

## Değişmez güvenlik kuralları

- **Production DB'ye (şirket 001) yazma yok.** Kod da engelliyor (`WriteGuard`); bu kilit ancak kullanıcının açık kararı ve ayrı bir geliştirme/inceleme ile kaldırılır.
- WEB test DB'sine her yazım: **kullanıcı yedek alır + açık onay verir** → önce DRY_RUN prova → `.env` bayrakları **yalnızca komut süresince** açılır (`ALLOW_DIRECT_DB_WRITE=true`, `DRY_RUN=false`, gerekirse `WOLVOX_EBELGE=true`, `EDM_SEND_ENABLED=true`) → orijinal `.env` baytları `finally` ile geri yüklenir.
- Tüm WOLVOX okumaları READ ONLY transaction ile yapılır. DB'ye yazan yalnızca iki yol var, ikisi de `WriteGuard` arkasında:
  - `InvoiceWriteService` → `WolvoxPlanExecutor`: yeni fatura INSERT.
  - `EBelgeStatusWriter`: EDM sonucunu **gönderilmemiş** (`EFATURA_DURUM=1`, `EFATURA_KULLAN=1`, GİB no boş, beklenen `FATURA_NO`) faturaya UPDATE. Alanlar WOLVOX'un kendi gönderimiyle aynı (16039 diff'i).
  - Başka INSERT/UPDATE/DELETE kodu yazma.
- **EDM:** entegrasyon e-belgeyi EDM web servisine kendisi yükler (kullanıcı kararı: **anında gönderim**; WOLVOX/Kontrol Panel kuyruğu en az 30 dk ve sizde işlenmiyor). Şu an **yalnızca taslak** (`LoadInvoice`); `SendInvoice`/`ArchiveInvoice` kodda yok; GİB'e gönderimi kullanıcı EDM portalından yapar. **Test taslakları portaldan gönderilmez, silinir.** `.env`: `EDM_SEND_ENABLED=false` (yalnızca komut süresince açılır), `EDM_DRAFT_ONLY=true`. UUID yüklemeden **önce** depoya ayrılır; yeniden denemede önce EDM'de UUID aranır (çift belge yok).
- Gönderilmiş/resmi faturaya dokunulmaz. WOLVOX'a yazılmış faturada API revizyonu reddedilir. Entegrasyonun yazdığı faturayı **WOLVOX'tan ayrıca gönderme** (aynı fatura iki kez EDM'ye gider).
- Doğrulanmamış tablo/kolon/generator/trigger adı uydurma. Yeni bir WOLVOX davranışı ancak **referans fatura + `compare-golden`**, UBL davranışı ancak **EDM'den okunan referans XML + `ubl-build --compare`** ile doğrulandıktan sonra koda girer. Doğrulanamayan durum **açık hatayla durur** (harcama birimi ≠ cari olan KAMU, internet satışı + e-Fatura, döviz belge).
- Aynı `external_id` ikinci faturayı oluşturmaz (SQLite deposu esas kaynak; WOLVOX'ta fatura kalıcı silinebilir).
- Para hesabı yalnızca `decimal`. `AUTO_INVOICE=false`.
- **Gizli bilgiler:** şifre, token, API anahtarı ve `.env` içeriği hiçbir dosyaya, commit'e, dokümana ya da sohbete yazılmaz; komut çıktılarında maskelenir. `.env`'deki değerler gerektiğinde yazdırılmadan okunur (`edm-config-check` yalnızca AYNI/FARKLI söyler). **`.env.example` git'e girer**: kullanıcı bir kez EDM şifresini oraya yazdı → her commit öncesi `.env.example`'da dolu kimlik bilgisi kontrol edilir.
- Gerçek müşteri verisi (EDM'den okunan referans XML/PDF, snapshot'lar) yalnızca git dışı `docs/diff/` altında; firma bilgisi `config/edm-supplier.local.json`, şablonlar `config/edm-xslt/` (git dışı).

## Test faturası güvenliği (WEB şirketi)

WEB şirketi production'ın kopyası; **gerçek EDM hesabına bağlı** (`EFATURA_AYAR.TASLAK_DURUMU=1`: WOLVOX'tan gönderilenler taslak düşer). Test faturaları: TEST_CARI (`PBE1624`, TCKN 11111111111, e-Arşiv) / TEST-STOK (`ST06042`, barkodsuz).

- **Kullanıcı fatura kesmekten yoruldu:** yeni referans için önce EDM'den okunan gerçek faturaları (`edm-list`, `edm-get`) ve kendi WEB test yazımlarını kullan; kullanıcıdan fatura kesmesini yalnızca başka yolu yoksa iste. İstersen her seferinde TEST_CARI / "kaydet ve dokunma" / e-belge gönderme hatırlatması yap.
- Gerçek cari ya da istenmeyen gönderim görürsen yanıtın **başında** uyar ve portaldaki taslağı sildir.
- WOLVOX'un "e-Fatura Gönderimi" ekranında **"Listelenmiş Kayıtları Gönderim Kuyruğuna Ekle"** listedeki **tüm** kayıtları ekler (WEB'de 80+ gerçek bekleyen fatura var) → yalnızca filtrelenmiş liste.

**Referans faturalar (WEB):** 16028 (e-belgesiz en temiz; silinmemeli), 16029–16032, 16039 (geriye tarihli; WOLVOX'tan PBA2026000000009 olarak gönderildi), 16040–16041 (WOLVOX'un e-Arşiv işaretli kaydı; 16041 çok satırlı e-belge referansı), 16046 (WOLVOX alıştan iade, e-Arşiv, gönderilmedi). **Test yazımları:** 16033–16038, 16042 (EDM numaralı taslak PBS2026000000128, geri yazıldı), 16043 (internet satışı, numarasız taslak), 16044 (API-EDM-0001; önce EDM_ERROR, retry ile PDE2026000000001, COMPLETED), 16047 (API-EDM-0002 alıştan iade → PBS2026000000130, COMPLETED).
**EDM'de temizlenecek test taslakları:** 228A204A… (numarasız), PBS2026000000128 (PBS sayacı düzeltilecek), 4DE2CD58… (internet satışı, numarasız), PDE2026000000001 (internet satışı; PDE sayacı düzeltilecek), PBS2026000000130 (alıştan iade).

## Alınmış kararlar

- **Entegrasyon yöntemi:** kontrollü doğrudan DB yazımı (resmi fatura API'si yok) + EDM web servisi ile e-belge.
- **Teknoloji:** .NET 8 (C#), FirebirdClient 10.x (Firebird 2.5.6), SQLite depo, ASP.NET Core minimal API, Windows servisi, WCF istemcisi (`dotnet-svcutil` 8.0.0 yerel araç, `System.ServiceModel.Http/Primitives` 8.1.2). Varsayılan paket runtime gömülü.
- **Mimari:** kaynak sistem ⇄ HTTP/JSON ⇄ .NET servisi ⇄ Firebird (WOLVOX) + HTTPS/SOAP ⇄ EDM. PHP'de .NET gerekmez.
- **Tutar:** satırda yuvarlama yok; KDV oran bazında ve genel toplam 4 hane (`AYAR.PARA_HASSASIYETI`); kaynakla karşılaştırma kuruş düzeyinde. **e-belge faturada** (16041) iskonto tutarı da 4 haneye yuvarlanır ve döviz birim fiyatı `AYAR.STOK_FIYAT_HASSASIYETI` (3) haneye yuvarlanıp diğer döviz tutarları ondan türetilir (`EFATURA_AYAR.FATURA_HAREKET_FIYAT_YUVARLA=1`).
- **Döviz:** varsayılan cari kartına göre ($) (`WOLVOX_CURRENCY_TRACKING=cari`); fatura bazında `currency_tracking:false` ile dövizsiz. **USD belge desteklenir** (kullanıcı kararı 2026-10-03, "ikisi de"): `invoice.document_currency` TRY/USD (boşsa cari kartı `EFATURA_HESAP`), yalnızca $ takipli caride; `invoice.exchange_rate` verilirse alış = satış = kur (WOLVOX'ta elle girilen kur gibi). Web arayüzünde ayrıca dolar fiyat girişi (KDV hariç $ 3 hane × kur → TL 4 hane). `DOVIZ_HAREKET` bazen eski kurla güncelleniyor → arayüz kuru tarihiyle gösterir.
- **Kapalı fatura:** `closed:true` → kasa tahsilatı (`WOLVOX_CASH_NAME`). Banka/POS canlıya geçişte.
- **İskonto:** satır = hareket iskontosu 1; fatura yüzde iskontosu = cari iskontosu; ikisi birlikte reddedilir. KDV sonrası iskonto yok. Cari kartındaki iskonto uygulanmaz, fatura onaya düşer.
- **Düzenleme:** yalnızca WOLVOX'a yazılmamış kayıtta (API `PUT`). Resmi faturada düzenleme yok.
- **Cari eşleştirme:** VKN → TCKN → kod; isimle eşleştirme yok. Stok yalnızca `stock_code`.
- **API:** `/api/v1`, `X-Api-Key`, yalnızca localhost; tanınmayan JSON alanı → 400; aynı istek → `replayed`, farklı içerik → 409.
- **Sayaç / belge türü (güncel):**
  - e-belge modu (`WOLVOX_EBELGE=true`, EDM akışı): sayaç cariye göre — e-Arşiv carisi **43** (`WOLVOX_EASF`), e-Fatura carisi **23** (`WOLVOX_ESF`). WOLVOX da kutu işaretlenince 43'e geçiyor (16040/16041).
  - e-belgesiz mod: `WOLVOX_COUNTER_ID` (22, A seri). A seri yalnızca WOLVOX_SF faturalarının ilk numarası; gönderimde EDM numarası `FATURA_NO`'ya, eski no `FATURA_NO_ERP`'ye.
  - e-Fatura/e-Arşiv ayrımı `EFATURA_TURU` = `CARI.EFATURA_KULLAN` (1/2). Onayda `EInvoiceTypeCheck`: kart e-Arşiv + VKN GİB listesinde (`EFATURA_FIRMA`) → `DOCUMENT_TYPE_MISMATCH`; kart e-Fatura + listede yok → yalnızca uyarı (liste eksik).
  - Ekrandaki e-Arşiv/e-Fatura kutusu = `FATURA.EFATURA_KULLAN`. `OTO_EFATURA_GONDERIMI` yazılmaz.
- **e-Belge entegratörü: EDM.** Resmi numara `<seri><yıl><9 hane>`; seriler yıl bazlı (e-Arşiv PBS ana / PBA yan, e-Fatura PBE ana / PBB / PRO / PRE), tarih sırası kuralı EDM'de. EDM taslağa numara verirken seriyi kendisi seçer (16042 → PBS, sıradaki). **İnternet satışı ayrı seri ister** (EDM'de tanımlı: **PDE**; numarayı EDM bu seriden verir). Numara boşluğunu kullanıcı EDM sayacından düzeltir.
- **EDM bağlantısı:** gerçek adres `https://akinsoftws.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc` (AKINSOFT'a özel; `werp.exe` içinde; genel `portal2` adresi bu kullanıcıyı tanımıyor). Kullanıcı = WOLVOX `EFATURA_AYAR.WS_USER`; şifre `.env`'de (WOLVOX'taki `WS_PWD` şifreli). `REQUEST_HEADER.REASON` zorunlu.
- **UBL (WOLVOX'la aynı, bilinçli farklar hariç):** notlar `[fatura notu satır satır]`, `DVZ_KUR`, `Fatura Vadesi`, `ACIKLAMA`, `E_MAIL`, `YAZI_ILE` (grup bazlı büyük harf, `… . ₺ … . Kr`); TCKN alıcı → `Person(unvan, ".")`, VKN → `PartyName`; satır notu `[barkod|](Memo)|||`; `EkPrm` = WOLVOX iç numarası; WOLVOX'un XSLT şablonu gömülür. **Bilinçli farklar (kullanıcı kararı):** `DVZ_KUR` fatura anındaki `DOVIZ_HAREKET` kurundan (WOLVOX döviz kartındaki eski 45,2714'ü yazıyor); `CARI_BAKIYE` notu yok. Firma bilgisi **production'dan gönderilmiş** referanstan (WEB firma kartı farklı). **Alıcı (AccountingCustomerParty) gönderim anındaki cari kartından** (15998/PBE…419: kart fatura sonrası değişmiş, UBL'de kartın hali); kimlik faturadan, kartla uyuşmazsa durur; adres satır sonu → tek boşluk.
- **İnternet satışı:** web satışları internet satışı (kullanıcı). API `invoice.internet_sale` (web adresi, ödeme şekli/aracı/açıklama, ödeme tarihi, kargo tarihi, taşıyıcı VKN/TCKN + ad). WOLVOX'a yazılmaz; UBL'de `WebsiteURI`, `Delivery/CarrierParty`, `PaymentMeans`, gönderim tipi `ELEKTRONIK`; EDM başlığında `INTERNETSALES` + `INTERNETSALESDETAILS`. Yalnızca e-Arşiv; alıcı e-postası zorunlu. EDM internet satışı belgesine "İade Detayları" notlarını kendisi ekliyor (VUK 433/509 zorunlu iade bölümü; tüketicinin iade formu) → **kalsın** (kullanıcı kararı 2026-10-02). İnternet satışında "Bu satış internet üzerinden yapılmıştır." notu eklenir.
- **Web arayüzü (kullanıcı kararları 2026-10-02):** internetten erişim; çok kullanıcı (`data/web.db`, CLI `web-user`); yapay zekâ yalnızca doldurur, fatura kullanıcı onayıyla kesilir; KDV dahil fiyat KDV hariçe (4 hane) çevrilir. Arayüzde ad ile arama aday üretir, faturaya kullanıcının seçtiği kod gider (API'deki "isimle eşleştirme yok" kuralı korunur). Kesin sonuç yoksa "Bunu mu demek istediniz?" benzerlik önerileri (yazım hatası, fazladan kelime, şirket eki; 7015 caride bir harf hatası %99,7 ilk 5'te) — öneri asla otomatik seçilmez. Yapay zekâ sağlayıcısı kullanıcının `.env`'deki bilgisi: Experiential Labs / `qwen3.8-27b` (ChatGPT değil; mesajlar oraya gider).
- **Fatura tarihi:** `invoice_date` boş/bugün → onay anı; geçmiş gün → o gün + onay saati; en fazla 7 gün geriye (onay günü esas); kur fatura anına göre; `KAYIT_TARIHI` = onay anı, `VADESI` = kayıt günü; geriye tarihlide EDM seri uyarısı.
- **Alıştan iade** (16046): `FATURA_DURUMU` 6, `EFATURA_TIPI` IADE, `STOKHR.IADE` 1, `CARIHR.FATURA_DURUMU` 6, `FATURA_TEVKIFAT_IADE` (iadeye konu fatura no + tarih; WOLVOX "e-Fatura Detaylar → Fatura Bilgileri"). UBL: `InvoiceTypeCode IADE` + `BillingReference`.
- **UBL tutarları:** fiyat KDV hariç 3 hane; satır tutarı, matrah ve toplamlar 2 hane; başlık KDV alt toplamı 4 hane; satır KDV ham (double farkı, 15 anlamlı hane).
- **KAMU:** e-Fatura + temel senaryo + `EFATURA_HBIRIMI_VERGINO` → `ProfileID KAMU` + `BuyerCustomerParty` (harcama birimi VKN'sinin cari kartı: ad, `ILCESI_1`, `ILI_1`, "Türkiye") + `PaymentMeans` 30 / IBAN (WOLVOX'ta kaynağı yok → git dışı `config/edm-kamu.local.json`). TICARI'de harcama birimi yok sayılır. API: kamu kurumu carisinde (`CARI.KAMU_KURUMU`) `spending_unit_tax_number` zorunlu ve = carinin VKN'si; kamu olmayan cariye verilemez (`DOCUMENT_TYPE_MISMATCH`).
- **Satır barkodu:** `FATURAHR.BARKODU` = `STOK.BARKODU` (ek barkodla seçimde WOLVOX o barkodu yazar; API stok koduyla → ana barkod). **`EFATURA_HESAP`** her zaman 1 (TL belge).
- **USD belge UBL** (7 referans, e-Fatura + e-Arşiv): `DocumentCurrencyCode USD`, `PricingExchangeRate` (FATURA_KUR satış), tutarlar *_DVZ'den, başlık KDV alt toplamı TL / kur; `YAZI_ILE` "… . USD … . $".
- **YAZI_ILE kuruşu kesilir** (TL ve USD; 965125,3056 → "Otuz . Kr"). Boş birim → C62. `ACIKLAMA` notu yalnızca sondan kırpılır; satır barkodu kırpılmaz.
- **Desteklenmeyen (açık hata):** harcama birimi faturanın carisinden farklı / TCKN olan KAMU (gönderilmiş örnek yok), internet satışı + e-Fatura alıcı, USD + iskonto / KAMU / internet satışı / iade, tutar bazlı fatura iskontosu (UBL'de), satıştan iade.

## Çalışma alışkanlıkları

- Önemli görevlerin sonunda kısa rapor: **Yapılanlar · Tespitler · Test sonucu · Riskler · Sonraki adım**.
- İndirme ve kurulum (NuGet, SDK, araç), `.env` değişikliği, DB yazımı, EDM yüklemesi ve push öncesi: ne yapılacağını söyle, onay al. Kullanıcı "devam et / başlayabilirsin" dediğinde önerilen adımları onay sayıp ilerle, ama gerçek GİB gönderimi ve production için ayrıca sor.
- **Commit:** kullanıcı "en sona bırak" dedi → tüm iş bitince tek seferde, gizli değer taramasıyla. Yalnızca ilgili dosyalar. `.env`, `data/`, `logs/`, `publish/`, `docs/diff/`, `config/*.local.json`, `config/edm-xslt/`, `.claude/settings.local.json` git dışı. Uzak depo `Prodos-Bilisim/wolvox-invoice` (private), dal `main`. Commit mesajını Write aracıyla dosyaya yaz (PowerShell `Out-File` BOM ekliyor). Commit sonu: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`
- `dotnet` PATH'te değil: `$env:PATH="C:\Program Files\dotnet;$env:PATH"`. `dotnet test` CLI/API'yi derlemez; önce `dotnet build`.
- PowerShell 5.1 ve Türkçe kültür tuzakları: `docs/development.md` → "Bilinen tuzaklar". **`.env` anahtarlarını regex'le işlerken `-cmatch` / `CultureInvariant` kullan** (`-match '^[A-Z_]+'` `I` harfini eşleştirmiyor; bu yüzden bir kez EDM kimlik bilgileri silindi). Dosya düzenlemede PowerShell dizi yardımcısı değil Edit aracı (tek çiftli `@(@(a,b))` düzleşir, düzenleme sessizce atlanır).
- Firebird `GROUP BY 1` + `EXISTS` alt sorgusu hata verir → türetilmiş tablo kullan.

## Doküman haritası

| Dosya | İçerik |
|---|---|
| `README.md` | Kullanıcı/geliştirici girişi |
| `docs/architecture.md` | Bileşenler, akış, durumlar, güvenlik katmanları |
| `docs/development.md` | Ortam, CLI, referans fatura yöntemi, test yazımı prosedürü, commit kuralları, tuzaklar |
| `docs/wolvox-invoice-write-model.md` | **WOLVOX fatura yazma modeli ve referans kanıtları** (§12 sayaç/geriye tarih, §13 e-Arşiv kutusu ve gönderim, e-belge yuvarlaması) |
| `docs/edm-integration.md` | **EDM tasarımı ve kanıtları**: bağlantı, referans UBL, UBL üretici, taslak + geri yazım, API akışı, internet satışı, açık konular |
| `docs/edm/EFaturaEDM-test.wsdl` | EDM servis tanımı (55 işlem) |
| `docs/wolvox-schema.md`, `docs/wolvox-discovery.md` | Şema özeti, keşif raporu |
| `docs/api.md` | API v1 uç noktaları, hata kodları, internet satışı alanları, PHP örneği |
| `docs/web-ui.md` | Web arayüzü: 4 adım, mesajdan doldurma, güvenlik katmanları, kurulum, kullanıcı komutları |
| `docs/deployment-windows-service.md` | Sunucu kurulum kılavuzu |
| `docs/production-readiness.md` | Production engelleri, kısıtlı Firebird kullanıcısı, yedek/geri dönüş, port kapatma |
| `scripts/discovery/*.sql` | Salt okunur analizler (sayaç kullanımı, geriye tarih, GİB listesi, e-belge bayrakları, yuvarlama ayarları…) |
| `docs/wolvox-*diff*.md`, `docs/schema/` | Ham diff ve şema çıktıları (tarihsel kanıt) |
