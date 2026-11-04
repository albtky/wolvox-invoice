# Banka modülü (Faz 1, 2026-11-04)

Kolay Fatura → "Banka": bankadan indirilen **hesap hareketleri Excel'ini** (Garanti BBVA `.xls`) içeri alır, her hareketin karşı tarafını **cariye eşler** (gelen faturadaki "Alışa işle" mantığı: öneri + kullanıcı seçimi + hatırlanan eşleme). 001 ve 007'de aynı (şirket seçicisine göre, kayıtlar şirket başına `submissions.db`).

**Faz 1 WOLVOX'a HİÇBİR ŞEY YAZMAZ.** Yalnızca eşlenen cari WOLVOX'ta salt okunur doğrulanır. WOLVOX'a işleme (cari hareketi + banka hesabı hareketi) Faz 2'dir ve §4'teki doğrulama yapılmadan kodlanmaz (CLAUDE.md: "doğrulanmamış tablo/kolon uydurma").

## 1. Akış

1. **Ekstre yükle:** `.xls` tarayıcıda okunur (`js/lib/xls.js` BIFF8 okuyucu + `js/lib/bankstatement.js` Garanti düzeni); sunucuya yalnızca hareket satırları gider (dosya gitmez). Özet: hesap, dönem, hareket sayısı, giriş/çıkış toplamı; **bakiye zinciri denetimi** (her satırın bakiyesi = sonraki satırın bakiyesi + bu satırın tutarı; tutmazsa uyarı); TL dışı hesap reddedilir.
2. **İçeri aktar:** `POST /bank/import`; yinelenenler atlanır (aynı ekstreyi ya da çakışan dönemi yeniden yüklemek kopya üretmez), hatırlanan karşı taraflar otomatik cariye eşlenir.
3. **Hareketler:** Eşlenmemiş / Eşlenen / Atlanan / Tümü. **Cariye eşle** → cari araması (karşı taraf adıyla açılır, "Bunu mu demek istediniz?" önerileri; asla otomatik seçilmez) → "Bu karşı tarafı hatırla" açıksa aynı karşı tarafın bekleyen diğer hareketleri de eşlenir. **Cari değil** (masraf, kart ödemesi, hesaplar arası): atlanır. **Geri al** ikisini de geri alır (hatırlanan eşleme silinmez).

## 2. Garanti ekstre düzeni (gerçek 1 aylık dosyayla doğrulandı: 41 hareket, bakiye zinciri hatasız)

Üst bilgi: `Ad Soyad`, `Hesap` (`212 - 6295238 TL`), `IBAN`, `Şube`, `Başlangıç`, `Bitiş`; tablo başlığı `Tarih | Açıklama | Etiket | Tutar | Bakiye | Dekont No`, tarih `gg/aa/yyyy`, tutar işaretli (+ giriş, − çıkış), en yeni önce. Sütunlar başlık adıyla eşlenir (sıra değişse çalışır). **Dekont No tekil değildir** (ana işlem + "KESİNTİ VE EKLERİ" masrafı aynı dekontu paylaşır) → kimlik = IBAN + tarih + dekont + tutar + açıklama (+ dosyada birebir aynı satır varsa sırası).

**Karşı taraf** = açıklamada ilk `-` öncesi (`AD/ÜNVAN-AÇIKLAMA-FAST-CEP ŞUBE-ref`). `K.Kartı Ödeme …`, `KESİNTİ VE EKLERİ …` ve etiketi "Kart Ödemesi" olanlarda karşı taraf yoktur (cari değil önerisi). Eşleme anahtarı büyük harf (tr) + tek boşluk.

Yalnızca `.xls` (Excel 97-2003) desteklenir; `.xlsx`/CSV ve başka bankalar için ek ayrıştırıcı gerekir (ekstre örneği ile).

## 3. Kod

- Tarayıcı: `wwwroot/js/lib/xls.js`, `bankstatement.js`; `app.js` "Banka hareketleri" bölümü; `#banka` sayfası (`index.html` `bank-view`, üst çubukta "Banka"). .NET ve PHP arayüzü ortak.
- Sunucu: `Core/Idempotency/SubmissionStore.Bank.cs` (`bank_rows`, `bank_party_map`), `Api/Web/BankService.cs`; uçlar `GET /bank`, `POST /bank/import`, `POST /bank/{id}/assign|skip|reset` (web + PHP geçidi + `php/kolay-fatura/public/api.php`). `BankService` hem `WebSetup` hem `CompanyRuntime`'a kayıtlı.
- Testler: `tests/js/bank-statement.test.js` (`node …`; gerçek dosya yolu verilirse `.xls` okuyucu da denenir), `tests/Wolvox.Invoice.Tests/BankStoreTests.cs`.

## 4. Faz 2 (kullanıcı kararı 2026-11-04): işleme biçimi anahtarı (Banka / Cari)

Banka sayfasının üstünde **işleme biçimi** anahtarı (seçim tarayıcıda hatırlanır). Eşlenmiş her hareketin yanında "WOLVOX'a işle (Banka|Cari)" + sayfa içi onay (`POST /bank/{id}/post`, `mode: bank|cari`). **Sunucu uç şimdilik `BANK_MODEL_UNVERIFIED` ile durur, yazmaz**; plan + referans karşılaştırması bitince açılacak (aşağıda).

### WOLVOX kayıt modeli (007 gerçek kayıtlarından, salt okunur; 2026-11-04)

**Banka** (`ISLEM_TURU 4`; TL): 007 CARIHR 52133 (CH08419, tahsilat 4300) / 52134 (CH08420, tediye 4100) + BANKAHR 16 / 17 (+ 18: "İşlem Ücreti", yalnız `BANKA_ISLEM_UCRETI` girilince).
- `CARIHR`: `ISLEM_TURU=4`, `EVRAK_NO` = **kasa tahsilatıyla aynı `CH` sayacı**, `BANKA_ADI` = `<BANKA_ADI.BANKA_ADI> - <BANKA_HESAP.TANIMI> - TL` (007: "GARANTİ BANKASI YZ - TL HESABI - TL"), `BLBNHSKODU` = `BANKA_HESAP.BLKODU`, tahsilat `KPB_ATUT` / tediye `KPB_BTUT`, KASAHR yok.
- `BANKAHR`: `EVRAK_NO` aynı, `ISLEM_TURU=4`, **`BAG_NO = 'CH' + CARIHR.BLKODU`** (bağ budur; `BLCHKODU` kolonu yok), `ISLEM_TUTARI`, tahsilat **`TUTAR_BORC`** / tediye **`TUTAR_ALACAK`**, `BLHSKODU` = banka hesabı, `BLCRKODU` = cari, `TARIHI`/`KAYIT_TARIHI` saniyeli. Generator `BANKAHR_GEN`; `BANKAHR` üzerinde tetikleyici yok (`CARIHRK_ONINSERT` CARIHR'de).
- Dövizli (USD) cariye TL hareket, tahsilattaki gibi `DOVIZ_BIRIMI` (cari birimi) yazılır.

**Yalnız cari** (`ISLEM_TURU 2`): 007 CARIHR 52091 / 51756 (alacak, CH08400 / CH08360, açıklama serbest metin), 24038 (borç, 2019): kasa/banka yok, `KPB_ATUT`/`KPB_BTUT`. `ISLEM_TURU 1` + `KP_DEVIR` devir kaydıdır, kullanılmaz.

Açık noktalar: ekstredeki hesap (IBAN …6295238) iki şirkette de `BANKA_HESAP`'ta kayıtlı değil (007'de Garanti …6683335 ve IBAN'sız "TL HESABI" BLKODU 4 var; 001'de hiçbirinin IBAN'ı yok) → **IBAN ↔ `BANKA_HESAP` eşlemesini kullanıcı seçecek**; BANKAHR'ın 007'de yalnız 3 satırı var (tek TL referans çifti), 001'de 7 dövizli banka kaydı; hesap etiketindeki "TL" sonekinin kaynağı doğrulanacak.

### Kod ve doğrulama (yerelde çalıştırılır)

- `Adapters.Wolvox/Bank/`: `BankPlanBuilder` (saf plan, iki biçim), `BankGoldenReader` (CARIHR + BANKAHR[BAG_NO]), `BankWriteService` (`PlanAsync` salt okunur, `WriteAsync` tek transaction + geri okuma doğrulaması; yalnız TL).
- CLI (salt okunur): `bank-accounts`, `cari-hr-show` (BANKAHR artık BAG_NO ile), `row-dump`, **`bank-capture-defaults <CARIHR…>`** (`config\wolvox-bank-zeros.json`), **`bank-plan <CARIHR.BLKODU> [--profile-from a,b]`** (planı referanstan kurar, alan alan karşılaştırır). Hedef: 007 52133/52134 (banka), 52091/51756/24038 (yalnız cari) için fark yok ya da yalnız bilinçli farklar.
- Sonra: `WOLVOX_ALLOW_BANK_WRITE` + `WriteGuard` + hareket başına bir kez yazım (`bank_rows.id`; POSTING → POSTED) + IBAN ↔ hesap eşleme ekranı; ilk gerçek yazım WEB test DB'de, kullanıcı yedek + açık onayıyla.

## 5. Doğrulama durumu

- Node testi + gerçek ekstre + Playwright ile arayüz (sahte API: yükleme, özet, içeri alma, liste, cari arama) geçti.
- **.NET kodu (depo, servis, uçlar, test) bu ortamda DERLENMEDİ** (bulut oturumunda .NET SDK yok): yerelde `dotnet build` + `dotnet test` çalıştırılmalı; sonra yalıtılmış örnekle gerçek bir `POST /bank/import` + `assign` denenmeli ("yeni servisi hem WebSetup hem CompanyRuntime'a kaydet" tuzağı).
