# Geliştirme Kılavuzu

## Ortam

- Windows, .NET 8 SDK (`C:\Program Files\dotnet`; PATH'te değilse `$env:PATH="C:\Program Files\dotnet;$env:PATH"`).
- Firebird 2.5 istemcisi (`isql.exe`, keşif/diff betikleri için): `C:\Program Files (x86)\Firebird\Firebird_2_5\bin`.
- `.env`: `.env.example`'dan kopyalanır. **Git dışıdır**; gerçek değerler asla commit'lenmez, dokümana yazılmaz.
- WOLVOX Firebird portu **3050**. İstemci ayar dosyasındaki `PORT=3055` başka bir AKINSOFT servisi.

## Derleme ve test

```bash
dotnet build WolvoxInvoice.sln
```

```bash
dotnet test WolvoxInvoice.sln
```

`dotnet test` CLI ve API projelerini **derlemez** (test projesinin bağımlılığı değiller). CLI'yi `--no-build` ile çalıştırmadan önce çözümü derleyin.

## CLI (`src/Wolvox.Invoice.Cli`)

`--target test` (varsayılan) → `.env` `WOLVOX_TEST_*` (WEB test şirketi); `--target prod` → `WOLVOX_*`.

| Komut | Ne yapar | Yazar mı? |
|---|---|---|
| `check-connection` | Bağlantı, sürüm, Türkçe karakter, READ ONLY doğrulaması | Hayır |
| `process <json>` | Doğrula/eşleştir/hesapla; external_id'yi **kalıcı depoda** rezerve eder | WOLVOX'a hayır |
| `plan <json> --counter <id> [--at] [--user] [--cash]` | DRY_RUN yazma planı | Hayır |
| `compare-golden <json> --golden <BLKODU>` | Planı WOLVOX'un kestiği faturayla kolon kolon karşılaştırır → `docs/diff/plan-vs-golden-<id>.md` | Hayır |
| `golden-request <BLKODU>` | WOLVOX faturasından eşdeğer istek → `docs/diff/golden-<id>.json` (alıştan iadede `PURCHASE_RETURN` + `return_of`) | Hayır |
| `show-invoice <BLKODU>` | Faturanın bağlı tüm tablolarındaki dolu alanlar | Hayır |
| `null-profile <yazılan> <referans>` | NULL ↔ 0/'' farkları | Hayır |
| `capture-defaults <BLKODU...>` | `config/wolvox-default-zeros.json` üretir | Hayır |
| `write-test <json> --confirm <external_id>` | WEB test DB'sine **tek** fatura yazar, geri okur (`WOLVOX_EBELGE=true` ise e-belge) | **Evet** (izinler + onay) |
| `ubl-build <BLKODU> [--compare <ref.xml>]` | WOLVOX faturasından UBL üretir → `docs/diff/edm/built-<id>.xml`; referansla alan alan fark | Hayır |
| `edm-config-check` | `.env` EDM kullanıcı/şifresi ↔ WOLVOX `EFATURA_AYAR`: yalnızca AYNI/FARKLI | Hayır |
| `edm-list [--from] [--to] [--limit]` | EDM giden fatura başlıkları (no, profil, tarih, tutar, durum) | Hayır (EDM okuma) |
| `edm-get <no1,no2> \| --uuid <uuid> [--pdf]` | EDM'den XML/PDF okur → `docs/diff/edm/` | Hayır (EDM okuma) |
| `edm-extract-config <ref.xml> [--supplier] [--kamu]` | Referans UBL'den XSLT şablonu (ve firma bilgisi; KAMU referansından firma IBAN'ı → `config/edm-kamu.local.json`) → git dışı `config/` | Yerel dosya |
| `web-user list \| add \| password \| disable \| enable \| unlock \| reset-2fa \| audit` | Web arayüzü kullanıcıları (`docs/web-ui.md`); şifre ekrandan gizli | Yerel (`data/web.db`) |
| `scripts\php\package.ps1 [-Dev]` | Kolay Fatura PHP paketi (`publish\kolay-fatura-php.zip`); `-Dev`: şablon/CSS/JS'yi `php/kolay-fatura` altına kopyalar. PHP testleri: `php php/kolay-fatura/tests/run.php`, kullanıcılar: `php bin/kf-user.php …` | Hayır |
| `search-eval [--n 200]` | Web cari aramasının gerçek veride ölçümü (adı bozup arar; yalnızca oranlar) | Hayır |
| `edm-load-draft <BLKODU> --confirm <BLKODU> [--generate-id] [--write-back] [--request <json>]` | WEB faturasını EDM'ye **taslak** yükler; `--write-back` EDM numarasını WOLVOX'a yazar | **Evet** (`EDM_SEND_ENABLED` + yazma izinleri) |

## API'yi yerelde çalıştırma

```bash
dotnet run --project src/Wolvox.Invoice.Api
```

`.env` → `API_KEY` (≥ 24 karakter), `API_URLS` (varsayılan `http://localhost:5080`). Duman testi (yazma yok):

```bash
powershell -ExecutionPolicy Bypass -File scripts\api\smoke-test.ps1 -Root .
```

Betik API'nin çalışıyor olmasını bekler. Aynı external_id'leri tekrar kullanmamak için saat damgalı id üretir.

## Yeni bir WOLVOX davranışını doğrulama (referans fatura yöntemi)

Yeni bir alan, iskonto türü, belge türü vb. desteklenecekse:

1. Kullanıcı **WEB test şirketinde** o özelliği içeren bir fatura keser: **kaydeder ve dokunmaz** (düzenleme ve e-belge gönderimi yok).
2. `show-invoice <BLKODU>` ve `golden-request <BLKODU>` → istek dosyası.
3. `compare-golden` → plan ile WOLVOX arasındaki farklar.
4. Farklara göre `InvoicePlanBuilder` / model güncellenir; referans değerlerle birim testi eklenir.
5. Fatura tablolarının dışında yazım varsa (ör. kapalı fatura → `KASAHR`): önce ve sonra snapshot alınıp diff çıkarılır:
   ```bash
   powershell -ExecutionPolicy Bypass -File scripts\diff\compare-wolvox-db.ps1 -Mode snapshot -Label once -ValueRowLimit 50000
   ```
   ```bash
   powershell -ExecutionPolicy Bypass -File scripts\diff\compare-wolvox-db.ps1 -Mode compare -From once -To sonra
   ```
   Snapshot'lar gerçek veri içerir ve `docs/diff/` (git dışı) altına yazılır. İş bitince silinir.
6. `docs/wolvox-invoice-write-model.md` güncellenir.

`compare-golden` raporunda `Lifecycle` kategorisi (`SILINDI`, `IPTAL`, `DEGISTIREN`, `DEGISTIRME_TARIHI`), referans faturanın sonradan düzenlendiğini ya da silindiğini gösterir; kod hatası değildir.

## Test faturası kuralları (WEB test şirketi)

- WEB şirketi production'ın kopyasıdır. **e-Fatura otomatik gönderimi açık ve gerçek entegratör hesabı tanımlı.** Gerçek bir cariye kesilen test faturası entegratöre taslak olarak düşebilir; bu iki kez yaşandı.
- Test faturaları: **TEST_CARI** (`PBE1624`) / **TEST-STOK** (`ST06042`) ya da açıkça sahte test kartları. e-Belge **gönderilmez**.
- Referans faturalar: 16028 (en temiz, düzenlenmemiş) · 16029–16032. Hepsi "sil" ile işaretli, DB'de duruyor; kalıcı silinmemeli.
- Entegrasyonun yazdığı test faturaları: 16033–16038 (`ENT-TEST-0001..0005`, `API-E2E-0001`).

## WEB'e test yazımı prosedürü

1. Kullanıcı WEB yedeği alır ve **açık onay** verir.
2. Önce DRY_RUN / plan ile prova.
3. `.env`: `ALLOW_DIRECT_DB_WRITE=true`, `DRY_RUN=false` (`WOLVOX_WRITE_ALLOWED_DB` = WEB yolu).
4. `write-test ... --confirm <id>` veya API `approve`. Birden çok faturada ilk hata/farkta durulur.
5. **Hemen ardından** bayraklar geri kapatılır. Betiklerde `finally` bloğuyla.
6. Geri okuma sonucu + `null-profile` ile WOLVOX referansına karşı kontrol; kullanıcı WOLVOX ekranında kontrol eder.

## Commit / push

- Uzak depo: `github.com/Prodos-Bilisim/wolvox-invoice` (private), dal `main`.
- Commit öncesi: `git diff --cached --name-only` kontrolü. `.env`, `data/` (web kullanıcıları, anahtarlar), `logs/`, `publish/`, `docs/diff/`, `config/*.local.json`, `config/edm-xslt/`, `config/certs/`, `*.pfx`/`*.pem`/`*.key`, `*API REQUEST*.txt`, `.claude/settings.local.json`, `.claude/launch.json` **asla** girmez. Ayrıca gizli değer taraması yapılır: `.env`'deki değerler ve bilinen hassas değerler `git grep --cached` ile değer yazdırılmadan aranır.
- Gerçek cari verisi içeren dosyalar (ör. gerçek cariye ait `golden-*.json`) `docs/diff/` altında tutulur.
- Commit mesajı sonu: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`

## Bilinen tuzaklar

- **Türkçe kültür (tr-TR):** PowerShell `-match` ve `[regex]` `IgnoreCase` ile `[A-Z]` aralığı `I` harfini eşleştirmiyor; küçük harfli `insert/commit` büyük harfli desenle yakalanmıyor. `-cmatch` ya da `IgnoreCase, CultureInvariant` kullanın.
- **Windows PowerShell 5.1:** BOM'suz UTF-8 `.ps1` dosyalarındaki Türkçe/özel karakterler (`→`, `—`) ayrıştırma hatası verir. Betikleri **BOM'lu UTF-8** kaydedin.
- **PS 5.1 + `$ErrorActionPreference='Stop'` + `2>&1`:** yerel komutların stderr satırları betiği keser. Toplu işlerde `Continue` kullanıp çıkış koduna bakın.
- **isql çıktısı:** metin alanındaki CR/LF ve ASCII 31 satırı böler. Diff betiği SQL tarafında kaçışlıyor; "eksik kolonlu satır" uyarısı çıkarsa snapshot'ı güncel betikle yeniden alın.
- **PowerShell dizi düzleşmesi:** tek çiftli `@(@(a, b))` tek boyutlu diziye düzleşir; bul/değiştir yardımcıları sessizce hiçbir şey yapmaz (bir kez doküman bölümleri bu yüzden kayboldu). Dosya düzenlemede Edit aracı ya da tek tek `.Replace(a, b)` kullanın; sonra değişikliği doğrulayın.
- **PowerShell `[ordered]@{15949='…'}`:** tamsayı anahtar `$h[$k]` ile **indeks** olarak yorumlanır → anahtarları dize yapın.
- **Sunucu bağlantısı ara sıra kopuyor** (`Unable to complete network request`): bir kez tekrar deneyin.
- **Firebird 2.5:** şifrenin ilk 8 karakteri anlamlı; generator yetkisi yok; kullanıcılar sunucu genelinde, GRANT'lar DB başına.
- **Yer tutucu `<ad>`:** dokümandaki `web-user add <ad>` aynen yazılırsa PowerShell `<` işaretini yönlendirme sanıp hata verir; gerçek kullanıcı adını yazın.
- **`… | Select-Object -First N`:** yerel bir komutun çıktısını keserken süreci de erken sonlandırır; komut işini bitirmeden ölür (ör. `web-user reset-2fa --secret-file` dosyayı yazmadan). Çıktıyı kesmeyin ya da dosyaya yönlendirin.
- **Çalışan sunucu `bin`'i kilitler:** `dotnet run --project src/Wolvox.Invoice.Api` açıkken aynı projeyi derlemek "dosya kullanımda" hatası verir. Ya sunucuyu durdurun ya da `dotnet build … -p:OutDir=<geçici klasör>` ile ayrı klasöre derleyin.
- **Yalıtılmış web denemesi:** açık sunucuya dokunmadan denemek için `.env`'in geçici kopyası (farklı `API_URLS`/`WEB_URLS`, ör. 5081/8091, geçici `WEB_USERS_DB`) ile ayrı örnek çalıştırılır; iş bitince kopya ve geçici veritabanı silinir.
- **Aynı localhost'ta iki sunucu:** çerezler port ayırmaz; iki örnek arasında geçişte yeniden giriş istenir (beklenen).
- **Tarayıcı önbelleği:** statik dosyalar `no-cache` ile sunulur; yine de eski sürüm görünürse sunucuyu yeniden başlatıp Ctrl+F5.
- **Web kullanıcısı şifresi borudan:** `web-user` yönlendirilmiş girdiyi UTF-8 okur ve BOM'u atar (PS 5.1 boruya BOM ekleyebiliyor). Giriş reddedilirse nedeni `web-user audit` gösterir.
