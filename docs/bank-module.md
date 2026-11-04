# Banka modülü (Faz 1, 2026-11-04)

Kolay Fatura → "Banka": bankadan indirilen **hesap hareketleri Excel'ini** (Garanti BBVA `.xls`) içeri alır, her hareketin karşı tarafını **cariye eşler** (gelen faturadaki "Alışa işle" mantığı: öneri + kullanıcı seçimi + hatırlanan eşleme). 001 ve 007'de aynı (şirket seçicisine göre, kayıtlar şirket başına `submissions.db`).

**Faz 1 WOLVOX'a HİÇBİR ŞEY YAZMAZ.** Yalnızca eşlenen cari WOLVOX'ta salt okunur doğrulanır. WOLVOX'a işleme (cari hareketi + banka hesabı hareketi) Faz 2'dir ve §4'teki doğrulama yapılmadan kodlanmaz (CLAUDE.md: "doğrulanmamış tablo/kolon uydurma").

## 1. Akış

1. **Ekstre yükle:** `.xls` tarayıcıda okunur (`js/lib/xls.js` BIFF8 okuyucu + `js/lib/bankstatement.js` Garanti düzeni); sunucuya yalnızca hareket satırları gider (dosya gitmez). Özet: hesap, dönem, hareket sayısı, giriş/çıkış toplamı; **bakiye zinciri denetimi** (her satırın bakiyesi = sonraki satırın bakiyesi + bu satırın tutarı; tutmazsa uyarı); TL dışı hesap reddedilir.
2. **İçeri aktar:** `POST /bank/import`; yinelenenler atlanır (aynı ekstreyi ya da çakışan dönemi yeniden yüklemek kopya üretmez), hatırlanan karşı taraflar otomatik cariye eşlenir.
3. **Hareketler:** Eşlenmemiş / Eşlenen / Atlanan / Tümü. **Cariye eşle** → cari araması (karşı taraf adıyla açılır, "Bunu mu demek istediniz?" önerileri; asla otomatik seçilmez) → "Bu karşı tarafı hatırla" açıksa aynı karşı tarafın bekleyen diğer hareketleri de eşlenir. **Cari değil** (masraf, kart ödemesi, hesaplar arası): atlanır. **Eşlenmemişleri temizle** (kullanıcı isteği 2026-11-05): eşlenmemiş (NEW) hareketlerin dökümünü siler (sayfa içi onay; `POST /bank/clear`); eşlenen, atlanan, işlenen hareketlere ve hatırlanan eşlemelere dokunmaz; aynı Excel yeniden yüklenirse silinenler yeniden gelir, eşlenmiş olanlar yinelenen sayılır. **Geri al** ikisini de geri alır (hatırlanan eşleme silinmez).

## 2. Garanti ekstre düzeni (gerçek 1 aylık dosyayla doğrulandı: 41 hareket, bakiye zinciri hatasız)

Üst bilgi: `Ad Soyad`, `Hesap` (`212 - 6295238 TL`), `IBAN`, `Şube`, `Başlangıç`, `Bitiş`; tablo başlığı `Tarih | Açıklama | Etiket | Tutar | Bakiye | Dekont No`, tarih `gg/aa/yyyy`, tutar işaretli (+ giriş, − çıkış), en yeni önce. Sütunlar başlık adıyla eşlenir (sıra değişse çalışır). **Dekont No tekil değildir** (ana işlem + "KESİNTİ VE EKLERİ" masrafı aynı dekontu paylaşır) → kimlik = IBAN + tarih + dekont + tutar + açıklama (+ dosyada birebir aynı satır varsa sırası).

**Karşı taraf** = açıklamada ilk `-` öncesi (`AD/ÜNVAN-AÇIKLAMA-FAST-CEP ŞUBE-ref`). `K.Kartı Ödeme …`, `KESİNTİ VE EKLERİ …` ve etiketi "Kart Ödemesi" olanlarda karşı taraf yoktur (cari değil önerisi). Eşleme anahtarı büyük harf (tr) + tek boşluk.

Yalnızca `.xls` (Excel 97-2003) desteklenir; `.xlsx`/CSV ve başka bankalar için ek ayrıştırıcı gerekir (ekstre örneği ile).

## 3. Kod

- Tarayıcı: `wwwroot/js/lib/xls.js`, `bankstatement.js`; `app.js` "Banka hareketleri" bölümü; `#banka` sayfası (`index.html` `bank-view`, üst çubukta "Banka"). .NET ve PHP arayüzü ortak.
- Sunucu: `Core/Idempotency/SubmissionStore.Bank.cs` (`bank_rows`, `bank_party_map`), `Api/Web/BankService.cs`; uçlar `GET /bank`, `POST /bank/import`, `POST /bank/{id}/assign|skip|reset` (web + PHP geçidi + `php/kolay-fatura/public/api.php`). `BankService` hem `WebSetup` hem `CompanyRuntime`'a kayıtlı.
- Testler: `tests/js/bank-statement.test.js` (`node …`; gerçek dosya yolu verilirse `.xls` okuyucu da denenir), `tests/Wolvox.Invoice.Tests/BankStoreTests.cs`.

## 4. Faz 2 (kullanıcı kararı 2026-11-04): işleme biçimi anahtarı (Banka / Cari)

Banka sayfasının üstünde **işleme biçimi** anahtarı (seçim tarayıcıda hatırlanır). Eşlenmiş her hareketin yanında "WOLVOX'a işle (Banka|Cari)" + sayfa içi onay (`POST /bank/{id}/post`, `mode: bank|cari`). **Yazım bağlı** (2026-11-04): `WOLVOX_ALLOW_BANK_WRITE=true` (varsayılan false; çok şirkette `COMPANY_<kod>_` önekiyle) + `WriteGuard` + `config\wolvox-bank-zeros.json` (`bank-capture-defaults` üretir, git dışı) ister; hareket başına bir kez (ASSIGNED → POSTING → POSTED, WOLVOX hatasında ASSIGNED'a döner); DRY_RUN'da yalnızca plan özeti; işlenen hareket arayüzden geri alınamaz/değiştirilemez. Banka biçimi için ekstre IBAN'ı bir WOLVOX banka hesabına eşlenmelidir (sayfanın üstünde "Banka hesabı" bölümü; `GET /bank/accounts`, `POST /bank/accounts/map`). **Gerçek yazım henüz hiç denenmedi.**

### WOLVOX kayıt modeli (007 gerçek kayıtlarından, salt okunur; 2026-11-04)

**Banka** (`ISLEM_TURU 4`; TL): 007 CARIHR 52133 (CH08419, tahsilat 4300) / 52134 (CH08420, tediye 4100) + BANKAHR 16 / 17 (+ 18: "İşlem Ücreti", yalnız `BANKA_ISLEM_UCRETI` girilince).
- `CARIHR`: `ISLEM_TURU=4`, `EVRAK_NO` = **kasa tahsilatıyla aynı `CH` sayacı**, `BANKA_ADI` = `<BANKA_ADI.BANKA_ADI> - <BANKA_HESAP.TANIMI> - TL` (007: "GARANTİ BANKASI YZ - TL HESABI - TL"), `BLBNHSKODU` = `BANKA_HESAP.BLKODU`, tahsilat `KPB_ATUT` / tediye `KPB_BTUT`, KASAHR yok.
- `BANKAHR`: `EVRAK_NO` aynı, `ISLEM_TURU=4`, **`BAG_NO = 'CH' + CARIHR.BLKODU`** (bağ budur; `BLCHKODU` kolonu yok), `ISLEM_TUTARI`, tahsilat **`TUTAR_BORC`** / tediye **`TUTAR_ALACAK`**, `BLHSKODU` = banka hesabı, `BLCRKODU` = cari, `TARIHI`/`KAYIT_TARIHI` saniyeli. Generator `BANKAHR_GEN`; `BANKAHR` üzerinde tetikleyici yok (`CARIHRK_ONINSERT` CARIHR'de).
- Dövizli (USD) cariye TL hareket, tahsilattaki gibi `DOVIZ_BIRIMI` (cari birimi) yazılır.

**Yalnız cari** (`ISLEM_TURU 2`): 007 CARIHR 52091 / 51756 (alacak, CH08400 / CH08360, açıklama serbest metin), 24038 (borç, 2019): kasa/banka yok, `KPB_ATUT`/`KPB_BTUT`. `ISLEM_TURU 1` + `KP_DEVIR` devir kaydıdır, kullanılmaz.

Açık noktalar: ekstredeki hesap (IBAN …6295238) iki şirkette de `BANKA_HESAP`'ta kayıtlı değil (007'de Garanti …6683335 ve IBAN'sız "TL HESABI" BLKODU 4 var; 001'de hiçbirinin IBAN'ı yok) → **IBAN ↔ `BANKA_HESAP` eşlemesini kullanıcı seçecek**; BANKAHR'ın 007'de yalnız 3 satırı var (tek TL referans çifti), 001'de 7 dövizli banka kaydı; hesap etiketindeki "TL" sonekinin kaynağı doğrulanacak.

### Referans karşılaştırması (`bank-plan`, 007, salt okunur, 2026-11-04)

| Referans | Biçim | Sonuç |
|---|---|---|
| CARIHR 52133 (CH08419) | banka tahsilat | CARIHR 21/22 + BANKAHR 17/17 eşleşti; yalnızca `MUH_DURUM` (bilinçli: yeni kayıtta 0) |
| CARIHR 52134 (CH08420) | banka tediye | CARIHR + BANKAHR 1. satır eşleşti; fark yalnızca ayrı "İşlem Ücreti" BANKAHR satırı + `BANKA_ISLEM_UCRETI` (ekstrede masraf ayrı satır; planlanmaz) |
| CARIHR 52091 (CH08400) | yalnız cari alacak | yalnızca `MUH_DURUM` |
| CARIHR 24038 (CH05334) | yalnız cari borç | **birebir** |
| hesap etiketi | | `BANKA_ADI - TANIMI - TL` WOLVOX ile AYNI |

### Kod

- `Adapters.Wolvox/Bank/`: `BankPlanBuilder` (saf plan, iki biçim), `BankGoldenReader` (CARIHR + BANKAHR[BAG_NO]), `BankWriteService` (`PlanAsync` salt okunur, `WriteAsync` tek transaction + geri okuma; yalnız TL; en fazla 400 gün geriye, ileri tarih yok).
- `Api/Web/BankService.cs` `PostAsync`; `Core/Idempotency/SubmissionStore.Bank.cs` (`bank_rows` işleme alanları, `bank_account_map`). Cari biçiminde açıklama `BANKA <gg.aa.yyyy> - <ekstre açıklaması>` (≤100).
- CLI (salt okunur): `bank-accounts`, `cari-hr-show`, `row-dump`, `bank-capture-defaults <CARIHR…>`, `bank-plan <CARIHR.BLKODU>`.
- Sırada: ilk gerçek yazım WEB test DB'de, kullanıcı yedek + açık onayıyla (bayrak yalnızca komut süresince); sonra `bank-plan <yeni CARIHR>` ile geri okuma karşılaştırması. Açık: ekstre hesabının (IBAN …6295238) hangi WOLVOX hesabına bağlanacağı; 001'in banka kaydı yok (dövizli 7 eski kayıt) — 001 için TL referans yok, plan 007 referanslarına dayanır.

## 5. Doğrulama durumu

- Node testi + gerçek ekstre + Playwright ile arayüz (sahte API: yükleme, özet, içeri alma, liste, cari arama) geçti.
- **.NET kodu (depo, servis, uçlar, test) bu ortamda DERLENMEDİ** (bulut oturumunda .NET SDK yok): yerelde `dotnet build` + `dotnet test` çalıştırılmalı; sonra yalıtılmış örnekle gerçek bir `POST /bank/import` + `assign` denenmeli ("yeni servisi hem WebSetup hem CompanyRuntime'a kaydet" tuzağı).
