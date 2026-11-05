# Teklif / Sipariş çıktısı: Yazdır + PDF İndir (2026-11-05)

Kolay Fatura → **Teklifler** ve **Siparişler**: belge detayında ve liste satırında **Yazdır** (yazıcı simgesi) ile **PDF İndir** düğmeleri. İkisi de sunucuda **tek ortak şablondan** üretilen **aynı PDF'i** kullanır; çıktı e-fatura düzenine benzeyen A4 dikey bir belgedir. Her iki şirkette (001 / 007) çalışır ve **her zaman kaydın ait olduğu şirketin** bilgilerini (logo, ünvan, adres, vergi, IBAN, koşullar) kullanır. **WOLVOX'a hiçbir şey yazılmaz.**

## Kullanıcı akışı
- **Detay sayfası:** "Yazdır" → PDF gizli bir çerçevede açılıp tarayıcının yazdırma penceresi / önizlemesi çağrılır (yazıcıya gönderin ya da "PDF olarak kaydet"). Tarayıcı çerçeveden yazdırmayı desteklemezse (bazı telefon tarayıcıları) aynı PDF **önizleme penceresinde** açılır (Yazdır / İndir düğmeleri). "PDF İndir" dosyayı doğrudan indirir.
- **Liste satırı:** her satırda "Aç"ın yanında yazıcı ve indirme simgeleri (aynı işlev).
- **Dosya adı:** `Teklif_<TeklifNo>_<MüşteriAdı>.pdf` / `Siparis_<SiparişNo>_<MüşteriAdı>.pdf` (Türkçe karakter ASCII'ye çevrilir, boşluk `_`; örn. `Teklif_TKL-2026-0001_ACME_LTD_STI.pdf`).
- Kaydedilmemiş değişiklik varsa çıktıdan önce **kaydedilir** ("Faturaya aktar" / "Siparişe çevir" ile aynı kural; PDF kayıtlı belgeden üretilir). Yeni (henüz kaydedilmemiş) belgede düğmeler görünmez.
- Hatalar Türkçe ve anlaşılırdır: "Teklif / sipariş bulunamadı (silinmiş olabilir). Listeyi yenileyip tekrar deneyin." · "PDF oluşturulamadı. Lütfen tekrar deneyin; sorun sürerse yöneticinize bildirin." · modül pasifse "Bu modül şu anda aktif değil: …" (423).

## Şablon (`DocumentPrintTemplate`)
Tek bileşen; teklif / sipariş farkı yalnızca `DocumentPrintKind` ile başlık ve birkaç alan etiketidir.
- **Üst:** sol üstte **logo** (en çok 55×20 mm), altında firma bloğu (ünvan, adres, telefon · e-posta · web, vergi dairesi · VKN · MERSİS, "Banka Bilgileri": banka + IBAN). Sağ üstte **TEKLİF / SİPARİŞ** başlığı, belge no, düzenleme tarihi, **geçerlilik tarihi (teklif) / teslim tarihi (sipariş)**, para birimi.
- **SAYIN** kutusu: müşteri ünvanı, adres, vergi dairesi, VKN / TCKN, telefon, e-posta (WOLVOX cari kartından, salt okunur; okunamazsa yalnızca ünvan yazılır).
- **Kalemler:** Sıra · Ürün / Hizmet Kodu · Açıklama · Miktar · Birim · Birim Fiyat (KDV hariç) · İskonto (% / tutar) · KDV Oranı · KDV Tutarı · Satır Toplamı. Çok sayfada **tablo başlığı her sayfada tekrarlanır**, **satırlar sayfa sonunda bölünmez**, ikinci sayfadan itibaren üstte belge no + müşteri, altta her sayfada **"Sayfa x/y"**.
- **Toplamlar:** Ara Toplam (KDV hariç) · Toplam İskonto · KDV Matrahı Toplamı · **oran bazında** "%X KDV Matrahı" ve "%X KDV" · Toplam KDV · **GENEL TOPLAM** (₺ / $). Solda **yazıyla tutar**: "Yalnız Dört Yüz Otuz Dört Türk Lirasıdır." (`TurkishAmountInWords.Sentence`; USD: "Amerikan Doları … Sent").
- **Alt:** Notlar (belge notu), Ödeme Koşulları, Teslimat Koşulları, Teklif Geçerlilik Şartları (yalnızca teklifte: "Bu teklif gg.aa.yyyy tarihine kadar geçerlidir." + şirketin geçerlilik şartı), imza / kaşe kutuları (teklif: "Teklifi Hazırlayan" · "Müşteri Onayı"; sipariş: "Siparişi Alan" · "Siparişi Veren").
- **Boş alan gizlenir:** doldurulmamış firma / müşteri alanı, koşul ya da banka bilgisi çıktıda **hiç görünmez** (boş satır bırakılmaz).
- Sayı biçimi `1.234,56`, tarih `gg.aa.yyyy`, para `₺` / `$`; kültür verisine (ICU / NLS) bağlı değildir (her sunucuda aynı çıktı). Yazı tipi **Noto Sans** (Regular + Bold) PDF'e **gömülüdür**: ı ş ğ ü ö ç İ ve ₺ her yerde doğru görünür.

## Şirket bilgileri (Ayarlar → Şirket bilgileri; şirket başına, yalnızca yönetici)
Alanlar: ünvan (zorunlu) · adres (≤ 4 satır) · telefon · e-posta · web sitesi · vergi dairesi · vergi no (10 / 11 hane) · MERSİS (16 hane) · banka / IBAN (≤ 6 satır; **IBAN kontrol hanesi doğrulanır**) · ödeme koşulları · teslimat koşulları · teklif geçerlilik şartları · **logo** (PNG / JPEG, ≤ 512 KB, 16–4000 px; yüklemede gerçekten çizilebildiği denenir).
- **Şirket başına ayrı kayıt:** üstteki şirket seçici hangi şirketteyse o şirketin bilgileri görülür / değişir (`company_profile` tablosu şirketin kendi `submissions*.db` dosyasında; günlük yedeğe zaten dahil). Hiç sabit şirket bilgisi yoktur.
- **Kayıt yokken öneri:** ekran şirket adından ve (varsa) EDM satıcı bilgisinden (`config/edm-supplier.local.json`: ünvan, adres, telefon, e-posta, web, vergi dairesi, VKN) önerir; çıktı da kaydedene kadar aynı öneriyi kullanır. **Kaydedildikten sonra kayıtlı değerler esastır** (boş bırakılan alan çıktıda görünmez, öneriye dönmez).
- **Yetki:** PHP sitesinde yönetici + **şifrenin yeniden girilmesi** (Mali müşavir ile aynı kural); yanlış şifre kilit sayacına işler; işlem kaydına (`company_profile_save`, `company_logo_set`, `company_logo_delete`; değer yazılmaz) düşer. Logo seçilince önizlenir, "Kaydet" ile yüklenir (bilgiler + logo tek şifreyle).
- Koşullar belgedeki nottan ayrıdır: **şirket varsayılanıdır**, her teklif / siparişte altta yer alır.

## Kod haritası
| Parça | Dosya |
|---|---|
| Ortak şablon + model + biçimler + yazı tipi | `src/Wolvox.Invoice.Api/Print/` (`DocumentPrintTemplate`, `DocumentPrintModel`, `PrintFormat`, `PdfFonts`, `Fonts/NotoSans-*.ttf` + `NotoSans-OFL.txt`) |
| Belge → çıktı modeli → PDF (+ şirket sınırı, işlem kaydı) | `Web/DocumentPdfService.cs` (`BuildModelAsync`, `BuildAsync`) |
| Şirket profili + logo | `Web/CompanyProfileService.cs`, `Core/Idempotency/SubmissionStore.CompanyProfile.cs` |
| Cari iletişim (salt okunur) | `Web/CustomerContactReader.cs` (`ICustomerContactReader`: üretimde WOLVOX, testte sahte) |
| Toplam hesabı (tek kural) | `DocumentTotals.Line / Compute / Detail` (`DocumentService.cs`): düzenleyici (JS), liste, PDF ve faturaya aktarım aynı sonucu verir |
| Uçlar | `GET /documents/{id}/pdf` (web + geçit + PHP `api.php`; ikili içerik), `GET /documents/price?type=&code=` (satır fiyatı), `GET/POST /settings/company-profile[/logo[/delete]]` (geçit + PHP `Admin.php`) |
| Arayüz | `index.html` (`#de-print`, `#de-pdf`, `#pdf-dialog`, Ayarlar → `#st-pane-company`), `app.js` ("yazdır / PDF" bölümü, `loadCompany/saveCompany`) |

Servisler hem `WebSetup.cs` hem `CompanyRuntime.cs`'e kayıtlıdır (yalnızca birine eklenirse tüm geçit yollarının eşleştiricisi 500 verir; `tests/real-stack` bunu yakalar).

## PDF yöntemi: neden PDFsharp-MigraDoc (sunucuda) ve "Yazdır = PDF"?
| Seçenek | Değerlendirme |
|---|---|
| Tarayıcı `window.print()` + yazdırma CSS'i (eski `#dc-print`) | PDF üretemez ("PDF olarak kaydet"i kullanıcı seçer); çıktı tarayıcıya / yazıcıya göre değişir; logo, yazı tipi, çok sayfalı tablo başlığı, sayfa numarası denetimi zayıf. **"Yazdır ile PDF birebir aynı" şartını sağlayamaz.** |
| Başsız Chromium (Playwright / PuppeteerSharp) | Sunucuya yüzlerce MB tarayıcı bağımlılığı, Windows servisinde kırılgan süreç yönetimi, ek güvenlik yüzeyi. |
| iText 7 | AGPL (ticari kullanımda lisans bedeli). |
| QuestPDF | Gelire bağlı lisans katmanları; koşul değişikliği riski. |
| **PDFsharp-MigraDoc 6.2.4** | **MIT**, saf yönetilen (.NET 8, Windows'ta ek bileşen yok, SixLabors vb. bağımlılık yok), tablo başlığı tekrarı / satır bölünmemesi / "Sayfa x/y" / birleştirilmiş hücre / görsel gömme yerleşik. **Sürüm köşeli parantezle SABİTLENDİ (`[6.2.4]`): 6.3+ (6.5.0) AGPL-3.0'dır — yükseltmeyin.** |

- **Yazı tipi:** Noto Sans (SIL OFL 1.1) gömülür; Liberation Sans'ta ₺ yoktur. OFL metni yayın çıktısında `licenses\NotoSans-OFL.txt` olarak dağıtılır. Yazı tipi çözücüsü her aileyi Noto Sans'a eşler (MigraDoc'un "Courier New" hata yazı tipi de çözülebilsin diye).
- **Yazdır = PDF:** "Yazdır" PDF'i sunucudan alır, gizli çerçevede (`blob:`; CSP `frame-src blob:` zaten tanımlı) açıp `contentWindow.print()` çağırır — yazdırılan şey indirilenle **aynı** dosyadır. Tarayıcı bunu başaramazsa önizleme penceresine düşer.
- Çıktı üretimi tek kilit altındadır (`DocumentPrintTemplate.Render`): MigraDoc'un yazı tipi çözücüsü süreç geneli olduğundan eşzamanlı üretim sıraya girer (belge başına onlarca ms).

## Belge tarafındaki değişiklikler (bu iş kapsamında)
- **Satır iskontosu (%)** (`DocumentLine.DiscountRate`, isteğe bağlı, varsayılan 0; eski kayıtlar 0 okunur): KDV hariç fiyatta matraha, KDV dahil fiyatta KDV dahil tutara uygulanır; iskonto 0 iken eski hesapla **birebir aynıdır**. Düzenleyicide "İskonto %" alanı ve iskontolu toplam satırları.
- **Siparişte teslim tarihi:** sipariş de `valid_until` alanını "Teslim tarihi" olarak kullanır (isteğe bağlı; teklifte "Geçerlilik tarihi", varsayılan +30 gün). Veri modeli değişmedi; liste "teslim …" / "geçerlilik …" yazar.
- **Faturaya aktar:** fatura sihirbazında satır iskontosu yoktur → belgedeki iskonto **birim fiyata yansıtılır** (4 hane) ve bandda "Belgedeki iskontolar birim fiyata yansıtıldı." yazar; kullanıcı 4. adımda toplamı kontrol eder.
- **Satır fiyatı ucu:** belge düzenleyicisi fiyatı `GET /documents/price` ile alır (eskiden `/prices/lookup`). Böylece **Fiyat Gör modülü pasifken de** teklif / sipariş fiyatı otomatik gelir; uç belge türüne bağlıdır (modül koruması bunu `type` ile anlar).

## Varsayımlar (kullanıcıya açık)
1. PDF motoru PDFsharp-MigraDoc 6.2.4'tür (MIT) ve sürümü sabittir; başka motor istenirse yalnızca `DocumentPrintTemplate` değişir.
2. "Yazdır" ayrı bir HTML şablonu değil, **aynı PDF'in** yazdırılmasıdır (tam görünüm eşliği için).
3. Şirket bilgileri / logo / koşullar için ayrı bir "Şirketler" tablosu yoktu: şirket başına SQLite'a `company_profile` eklendi ve Ayarlar'a **"Şirket bilgileri"** sekmesi konuldu (PHP sitesi; .NET web arayüzünde Ayarlar yönetimi zaten yok).
4. Koşul metinleri (ödeme / teslimat / geçerlilik şartı) belge başına değil **şirket başına** varsayılandır; belgeye özel metin "Not" alanına yazılır.
5. Müşteri adresi / vergi dairesi / telefon / e-posta WOLVOX cari kartından çıktı anında okunur (belgeye kopyalanmaz); WOLVOX okunamazsa çıktı yine üretilir (yalnızca ünvan).
6. Yazıyla tutar kuruşu **yuvarlar** (belge toplamı gibi); WOLVOX'un `YAZI_ILE` notundan (kesen, boşluksuz) farklı bir cümledir (`TurkishAmountInWords.Sentence`).
7. Sipariş çıktısında "teslim / vade tarihi" **tek alandır** ("Teslim Tarihi"): belgede ayrı bir vade alanı yoktur; vade bilgisi "Ödeme Koşulları"na yazılır.
8. PDF'i oturum açmış her kullanıcı alabilir (belgeleri görme yetkisiyle aynı); şirket sınırı `X-Company` ile seçilen şirketin deposudur — başka şirketin belge kimliği 404 döner.

## E-posta ile gönderme için hazır yapı (henüz yok)
`DocumentPdfService.BuildAsync` bayt dizisi + güvenli dosya adı döner (`WebInvoiceService.PdfResult`). İleride "E-posta ile gönder" yalnızca bu servisi çağırıp `Content`'i ek olarak postalar (SMTP altyapısı PHP `Mailer` / ayarlardaki posta sunucusunda var); şablon ve veri toplama değişmez.

## Test
- `tests/Wolvox.Invoice.Tests/DocumentPrintTests.cs` (PdfPig ile metin denetimi): içerik, tek / çok sayfa (tablo başlığı tekrarı, "Sayfa x/y", satır bölünmesi), uzun açıklama / uzun sözcük, farklı KDV oranları, iskontolu / iskontosuz, sipariş / teklif farkı, boş alan gizleme, iki şirket, logo, gömülü yazı tipi, USD, sayı / tarih biçimi, dosya adı, yazıyla tutar.
- `DocumentProfileTests.cs`: profil doğrulama (IBAN, VKN, e-posta…), logo kuralları, EDM satıcı önerisi, iskonto toplamları, `SaveAsync` iskonto doğrulaması, PDF servisi (404 / geçersiz kimlik / şirket sınırı / WOLVOX yokken yumuşak düşme).
- `tests/ui-harness/documents-modules-smoke.js` (gerçek arayüz + gerçek servisler) ve `tests/real-stack` (gerçek PHP + gerçek geçit + iki şirket): Yazdır / PDF İndir, iskonto, çok sayfalı çıktı, Şirket bilgileri + logo, boş alan gizleme, şirket sınırı.
- Görsel inceleme: `KF_PDF_OUT=<klasör> dotnet test --filter Gorsel_inceleme` örnek PDF'leri yazar (poppler `pdftoppm` ile PNG'ye çevirip bakılabilir).
