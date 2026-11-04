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

## 4. Faz 2 (yapılmadı): WOLVOX'a işleme

Gerekenler, sırayla: (1) WOLVOX'ta banka hareketi kayıt modelini **salt okunur** keşfet (muhtemelen `BANKAHR` + bağlı `CARIHR`, banka hesabı kartı `BANKA…`; kolonlar, evrak sayacı, kur/tutar alanları — **doğrulanmadı**); (2) 001 + 007'den gerçek referans kayıtlar yakala, `CollectionWriteService` gibi plan + `compare-golden`; (3) `WOLVOX_ALLOW_BANK_WRITE` bayrağı + `WriteGuard` + `config\wolvox-bank-zeros.json`; (4) hareket başına bir kez yazım (`bank_rows.id`), ilk deneme WEB test DB'de kullanıcı yedek + onayıyla. Karar bekleyen: banka hesabı ↔ WOLVOX banka kartı eşlemesi (IBAN ile), tahsilat/tediye yönü (giriş = cari alacak, çıkış = cari borç).

## 5. Doğrulama durumu

- Node testi + gerçek ekstre + Playwright ile arayüz (sahte API: yükleme, özet, içeri alma, liste, cari arama) geçti.
- **.NET kodu (depo, servis, uçlar, test) bu ortamda DERLENMEDİ** (bulut oturumunda .NET SDK yok): yerelde `dotnet build` + `dotnet test` çalıştırılmalı; sonra yalıtılmış örnekle gerçek bir `POST /bank/import` + `assign` denenmeli ("yeni servisi hem WebSetup hem CompanyRuntime'a kaydet" tuzağı).
