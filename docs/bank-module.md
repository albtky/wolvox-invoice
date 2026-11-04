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

## 4. Faz 2 (kullanıcı kararı 2026-11-04): işleme biçimi anahtarı — arayüz hazır, WOLVOX yazımı AÇIK DEĞİL

Banka sayfasının üstünde **işleme biçimi** anahtarı (Banka / Cari; seçim tarayıcıda hatırlanır). Eşlenmiş her hareketin yanında "WOLVOX'a işle (Banka|Cari)" + sayfa içi onay (`POST /bank/{id}/post`, `mode: bank|cari`):

- **Banka:** banka hesabı hareketi + cari hareketi (giriş = tahsilat: cari alacak, banka girişi; çıkış = tediye: cari borç, banka çıkışı).
- **Cari:** yalnızca cari hareketi, açıklamada banka + tarih (tahsilat/tediye gibi); banka hesabına dokunulmaz.

**Sunucu şimdilik `BANK_MODEL_UNVERIFIED` ile durur, hiçbir şey yazmaz.** Sebep: WOLVOX'taki kayıt biçimi referans hareketle doğrulanmadı (CLAUDE.md). Şemada bilinenler (`docs/schema/wolvox-schema-raw.txt`; davranış değil, yalnızca kolon adları): `BANKAHR` (BLKODU, EVRAK_NO, TARIHI, ISLEM_TURU, ACIKLAMA, TUTAR_BORC, TUTAR_ALACAK, BLHSKODU = banka hesabı, BLCRKODU, KPB_TUTARI, DOVIZ_ALIS/SATIS, …) ve `BANKA_HESAP` (BLKODU, BLBNKODU, HESAP_NO, TANIMI, IBAN_NO, …); `cari-hr-show` zaten `CARIHR.BLKODU` ← `BANKAHR.BLCHKODU` bağını okuyor, `CARIHR` üzerinde `BANKA_ADI` alanı var.

### Doğrulama adımları (kullanıcının bilgisayarında, SALT OKUNUR; production'a yazma yok)

CLI'yı kendi klasörüne derleyip (`dotnet build src\Wolvox.Invoice.Cli -c Release -o %TEMP%\cli-out`) her iki şirkette:

1. `bank-accounts --company 001 --target prod` (ve `--company 007`): banka hesapları + IBAN'lar + hesap başına BANKAHR kullanımı. Ekstredeki IBAN (TR87 0006 2000 2120 0006 2952 38) hangi `BANKA_HESAP` kaydına denk geliyor?
2. `cari-hr-scan --since 2026-01-01 --company 001 --target prod`: `arac=BANKA` satırlarından **tahsilat** (yön=A) ve **tediye** (yön=B) için birer örnek `CARIHR.BLKODU`; ayrıca `arac=-` (kasa/banka yok) bir **yalnız cari** örneği (Cari biçimi için; varsa açıklamasında banka/tarih geçen).
3. `cari-hr-show <BLKODU> --company 001 --target prod`: CARIHR + BANKAHR dolu alanları. Çıktıyı (gizli değer içermez) paylaşın.

Sonra (Claude, yerelde): `BankPlanBuilder`/`BankGoldenReader` (`Collection*` kalıbı) → `collection-plan` benzeri `bank-plan <BLKODU>` karşılaştırması (her iki biçim, TL; 001 + 007'den birer referans) → `WOLVOX_ALLOW_BANK_WRITE` bayrağı + `WriteGuard` + `config\wolvox-bank-zeros.json` → hareket başına bir kez yazım (`bank_rows.id`; POSTING → POSTED) → ilk gerçek deneme WEB test DB'de, kullanıcı yedek + açık onayıyla. Açık sorular: evrak numarası (CH sayacı mı, banka sayacı mı), banka hesabı ↔ IBAN eşlemesi, döviz hesabı (yalnız TL desteklenecek).

## 5. Doğrulama durumu

- Node testi + gerçek ekstre + Playwright ile arayüz (sahte API: yükleme, özet, içeri alma, liste, cari arama) geçti.
- **.NET kodu (depo, servis, uçlar, test) bu ortamda DERLENMEDİ** (bulut oturumunda .NET SDK yok): yerelde `dotnet build` + `dotnet test` çalıştırılmalı; sonra yalıtılmış örnekle gerçek bir `POST /bank/import` + `assign` denenmeli ("yeni servisi hem WebSetup hem CompanyRuntime'a kaydet" tuzağı).
