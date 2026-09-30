# CLAUDE.md

AKINSOFT WOLVOX 9 ERP'ye güvenli ve izlenebilir fatura entegrasyonu (PRODOS BİLİŞİM). Kullanıcıyla **Türkçe** konuşulur.

WOLVOX ile ilgili görevlerde `.claude/skills/wolvox-invoice-automation/SKILL.md` de geçerlidir. Bu dosyadaki güncel kararlar SKILL.md'deki genel önerilerin önüne geçer.

## Şu anki durum (2026-09-30)

| Aşama | Durum |
|---|---|
| Keşif, şema, manuel fatura diff analizi | Tamam |
| Çekirdek (doğrulama, eşleştirme, decimal hesap, idempotency) | Tamam |
| Yazma planı + referans fatura karşılaştırması | Tamam (16028: 279/279 kolon) |
| WEB test şirketine gerçek yazım (CLI + API) | Tamam (16033–16038, geri okuma temiz, kullanıcı WOLVOX'ta kontrol etti) |
| HTTP API v1 + Windows servisi paketi + kurulum kılavuzu | Tamam; servis **henüz hiçbir makinede kurulmadı** (kullanıcı sunucuda kendisi kuracak) |
| Production hazırlık dokümanı | Yazıldı: `docs/production-readiness.md` |
| **Production'a yazma** | **KAPALI.** Engeller: `docs/production-readiness.md` §0 |

**Sıradaki olası işler:** production engelleri (e-Fatura/e-Arşiv sayaç seçimi — taslak `Write/DocumentTypeResolver.cs`, bağlanmadı ve commit'lenmedi; production yazma kilidi; e-belge süreci), kısıtlı Firebird kullanıcısının WEB'de doğrulanması, e-belge durum takibi. **PHP bağlantı modeli (push/pull): kullanıcı "daha sonra bakacağım" dedi; kendisi açmadan tekrar sorma.**

## Değişmez güvenlik kuralları

- **Production DB'ye (şirket 001) yazma yok.** Kod da engelliyor (`WriteGuard`); bu kilit ancak kullanıcının açık kararı ve ayrı bir geliştirme/inceleme ile kaldırılır.
- WEB test DB'sine her yazım: **kullanıcı yedek alır + açık onay verir** → önce DRY_RUN prova → `.env`'de `ALLOW_DIRECT_DB_WRITE=true`, `DRY_RUN=false` → yazım → **bayraklar hemen geri kapatılır** (betiklerde `finally`).
- Tüm WOLVOX okumaları READ ONLY transaction ile yapılır. DB'ye yazan tek yol `InvoiceWriteService` → `WolvoxPlanExecutor`. Başka INSERT/UPDATE/DELETE kodu yazma.
- Doğrulanmamış tablo/kolon/generator/trigger adı uydurma. Yeni bir WOLVOX davranışı ancak **referans fatura + `compare-golden`** ile doğrulandıktan sonra koda girer (`docs/development.md`).
- Entegrasyon **e-belge göndermez**; faturayı `EFATURA_DURUM=1` bırakır. Gönderilmiş/resmi faturaya dokunulmaz. WOLVOX'a yazılmış faturada API revizyonu reddedilir.
- Aynı `external_id` ikinci faturayı oluşturmaz (SQLite deposu esas kaynak; WOLVOX'ta fatura kalıcı silinebilir).
- Para hesabı yalnızca `decimal`. `AUTO_INVOICE=false`.
- **Gizli bilgiler:** şifre, token, API anahtarı ve `.env` içeriği hiçbir dosyaya, commit'e, dokümana ya da sohbete yazılmaz; komut çıktılarında maskelenir. `.env`'deki değerler gerektiğinde değer yazdırılmadan okunur.

## Test faturası güvenliği (WEB şirketi)

WEB şirketi production'ın kopyası. **e-Fatura otomatik gönderimi açık ve gerçek entegratör hesabı tanımlı.** Kullanıcı iki kez gerçek e-Fatura mükellefi cariye (429) test faturası kesti ve entegratöre taslak düştü. Kullanıcı test faturası keseceğini söylediğinde **her seferinde** şunları hatırlat:
- TEST_CARI (`PBE1624`) / TEST-STOK (`ST06042`) ya da sahte test kartları kullanılsın,
- e-belge gönderilmesin,
- "kaydet ve dokunma".

Gerçek cari ya da gönderim görürsen yanıtın **başında** uyar ve portaldaki taslağı sildirmeyi iste.

Referans faturalar: 16028 (en temiz; kalıcı silinmemeli), 16029–16032. Hepsi "sil" ile işaretli ama DB'de duruyor.

## Alınmış kararlar

- **Entegrasyon yöntemi:** kontrollü doğrudan DB yazımı. Resmi fatura API'si yok; Web Entegrasyon modülü yalnızca WOLVOX → web yönünde çalışıyor.
- **Teknoloji:** .NET 8 (C#), FirebirdClient 10.x (Firebird 2.5.6 ile doğrulandı), SQLite depo, ASP.NET Core minimal API, Windows servisi. Varsayılan paket runtime gömülü.
- **Mimari:** kaynak sistem ⇄ HTTP/JSON ⇄ .NET servisi (WOLVOX sunucusunda / aynı ağda) ⇄ Firebird. PHP'de .NET gerekmez.
- **Tutar:** satırda yuvarlama yok; KDV oran bazında ve genel toplam 4 hane (`AYAR.PARA_HASSASIYETI`); kaynakla karşılaştırma kuruş düzeyinde.
- **Döviz:** varsayılan cari kartına göre ($) (`WOLVOX_CURRENCY_TRACKING=cari`); fatura bazında `currency_tracking:false` ile dövizsiz.
- **Kapalı fatura:** `closed:true` → kasa tahsilatı (`WOLVOX_CASH_NAME`). Banka/POS tahsilatı canlıya geçişte (banka tanımları gerekiyor).
- **İskonto:** satır = hareket iskontosu 1; fatura yüzde iskontosu = cari iskontosu alanları; ikisi birlikte reddedilir. KDV sonrası iskonto yok. Cari kartındaki iskonto uygulanmaz, fatura onaya düşer.
- **Düzenleme:** yalnızca taslakta (WOLVOX'a yazılmamış kayıt → API `PUT`). Resmi faturada düzenleme yok; gerekirse kapalı fatura yaklaşımı.
- **Cari eşleştirme:** VKN → TCKN → kod; isimle eşleştirme yok. Stok yalnızca `stock_code`.
- **API:** `/api/v1`, `X-Api-Key`, yalnızca localhost; tanınmayan JSON alanı → 400; aynı istek → `replayed`, farklı içerik → 409.
- **Kaydeden:** `ENTEGRASYON`. Test sayacı 22; production sayacı e-Fatura 23 / e-Arşiv 43 (otomatik seçim engeli açık).
- **e-Belge entegratörü: EDM.** WOLVOX sayacı yalnızca belge türünü ve iç (ERP) numarayı belirler. Resmi GİB numarası, seri ve tarih sırası kuralı (geriye tarihli fatura başka seriden) **EDM portalında** yönetilir; entegrasyon bunu yönetmez.
- **Fatura tarihi:** `invoice_date` şu an yazımda kullanılmıyor (onay anı yazılıyor). Öneri kullanıcı onayında: `invoice_date` → fatura tarihi, kur o tarihe göre, en fazla 7 gün geriye, geriye tarihlide EDM seri uyarısı.

## Çalışma alışkanlıkları

- Önemli görevlerin sonunda kısa rapor: **Yapılanlar · Tespitler · Test sonucu · Riskler · Sonraki adım**.
- İndirme ve kurulum (NuGet, SDK, runtime), `.env` değişikliği, DB yazımı ve push öncesi: ne yapılacağını söyle, onay al.
- Kullanıcı "başla" dediğinde **en son önerilen sırayı** izle; belirsizse sor. Sıra: 1) API E2E → 4) CLI temizliği → 2) Windows servisi → 3) production dokümanı (hepsi tamam).
- Commit: yalnızca ilgili dosyaları ekle, commit öncesi gizli değer taraması yap. `.env`, `data/`, `logs/`, `publish/`, `docs/diff/`, `.claude/settings.local.json` git dışı. Uzak depo `Prodos-Bilisim/wolvox-invoice` (private), dal `main`. Commit sonu: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`
- `dotnet` PATH'te değil: `$env:PATH="C:\Program Files\dotnet;$env:PATH"`. `dotnet test` CLI/API'yi derlemez; önce `dotnet build`.
- PowerShell 5.1 ve Türkçe kültür tuzakları (regex `I`, BOM'suz UTF-8, stderr + Stop): `docs/development.md` → "Bilinen tuzaklar".

## Doküman haritası

| Dosya | İçerik |
|---|---|
| `README.md` | Kullanıcı/geliştirici girişi |
| `docs/architecture.md` | Bileşenler, akış, durumlar, güvenlik katmanları |
| `docs/development.md` | Ortam, CLI, referans fatura yöntemi, test yazımı prosedürü, commit kuralları, tuzaklar |
| `docs/wolvox-invoice-write-model.md` | **WOLVOX fatura yazma modeli ve tüm referans kanıtları** (senaryolar, kurallar, yaşam döngüsü) |
| `docs/wolvox-schema.md`, `docs/wolvox-discovery.md` | Şema özeti, keşif raporu (bağlantı ayrıntıları dahil) |
| `docs/api.md` | API v1 uç noktaları, hata kodları, revizyon/alan ekleme süreci, PHP örneği |
| `docs/deployment-windows-service.md` | Sunucu kurulum kılavuzu |
| `docs/production-readiness.md` | Production engelleri, kısıtlı Firebird kullanıcısı, yedek/geri dönüş, port kapatma, ilk yazım kontrol listesi |
| `docs/wolvox-*diff*.md`, `docs/schema/` | Ham diff ve şema çıktıları (tarihsel kanıt) |
