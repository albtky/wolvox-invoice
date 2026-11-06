# EDM doğrudan gönderim (tasarım + keşif)

**Durum (2026-10-01):** Keşif. Hiçbir fatura EDM'ye entegrasyon tarafından gönderilmedi. Kullanıcı kararı: **anında gönderim gerekli** → WOLVOX'un Kontrol Panel kuyruğu (en az 30 dk aralık) yetmiyor; entegrasyon EDM web servisini doğrudan kullanacak.

## Neden

- WOLVOX ERP'de gönderim yalnızca arayüzden tetikleniyor: fatura kaydında "e-Arşiv gönderimi yapılsın mı?" sorusu (`EFATURA_AYAR.OTMGONDER_EARSIV/EFATURA=1`) veya **e-Fatura Gönderimi** ekranı (Seçilenleri Gönder / Gönderim Kuyruğuna Ekle).
- Kuyruğu **WOLVOX Kontrol Panel** işler; en kısa aralık 30 dk ([AKINSOFT bilgi bankası 2687](https://bilgibankasi.akinsoft.net/tr/home/makale/2687-otomatik-e-fatura-gonderimi-nasil-yapilir)). Kuyruk şirket DB'sinde değil (kuyruğa ekleme DB'de iz bırakmadı: `docs/diff/wolvox-invoice-db-diff-11-queue.md`).
- WEB'de `OTO_EFATURA_GONDERIMI=1` olup 2024–2025'ten beri gönderilmemiş 42 gerçek fatura var → sizde otomatik kuyruk işlenmiyor.

## Mevcut WOLVOX ↔ EDM bağlantısı (WEB, değerler okunmadı)

`EFATURA_AYAR`: `WS_USER`/`WS_PWD` dolu (web servis kullanıcısı), `PORTAL_USER` dolu, `ENTEGRATOR=2` (EDM), `TASLAK_DURUMU=1` (WEB taslak gönderir), `FATURA_NO_GUNCELLE=1`.

Gönderilmiş faturalarda (`scripts/discovery/ebelge-gib-status.sql`): çoğunluk `EFATURA_GIB_DURUM=25`, `EFATURA_ACIKLAMA='PROCESSING'` (production gerçek gönderim); taslaklar `-100`, `'SUCCEED'`.

Gönderimde WOLVOX'un değiştirdiği alanlar (16039, `docs/wolvox-invoice-write-model.md` §13): `FATURA.FATURA_NO`=`EFATURA_FATURANO`=GİB no, `FATURA_NO_ERP`=eski no, `EFATURA_DURUM` 2, `EBELGE` 1, `ENTEGRATOR` 2, `EFATURA_GUID`, `EFATURA_GOND_TARIHI`, `EFATURA_ACIKLAMA`, `EFATURA_GIB_DURUM`; `CARIHR/STOKHR.EVRAK_NO`. Yeni satır yok.

## EDM web servisi

- WCF, SOAP 1.1/1.2, document style. Test: `https://test.edmbilisim.com.tr/EFaturaEDM21ea/EFaturaEDM.svc` (WSDL herkese açık: `docs/edm/EFaturaEDM-test.wsdl`, 55 işlem). Test kullanıcısı: `isgelistirme@edmbilisim.com.tr`.
- **Gerçek adres (AKINSOFT müşterileri): `https://akinsoftws.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc`** — `werp.exe`/`WolvoxEnt.dll` içinde gömülü; aynı 55 işlem. Genel `portal2.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc` adresinde bu kullanıcı "Kullanıcı Bulunamadı!" verir.
- Kimlik: `EDM_API_USER` = WOLVOX `EFATURA_AYAR.WS_USER` (aynı). WOLVOX `WS_PWD`'yi düz metin tutmuyor (uzunluk farklı, girişte reddedildi) → şifre `.env`'den. `REQUEST_HEADER.REASON` EDM'de **zorunlu** ("REASON verilmeli").
- İstemci: `src/Wolvox.Invoice.Edm` (`dotnet-svcutil` 8.0.0 ile WSDL'den, `System.ServiceModel.Http/Primitives` 8.1.2). `EdmReadClient` yalnızca Login/GetInvoice/Logout. CLI: `edm-get <GİB no> [--pdf]` (içerik `docs/diff/edm/`, git dışı), `edm-config-check` (.env ↔ WOLVOX yalnızca AYNI/FARKLI).
- **İlk okuma (2026-10-01):** `PBA2026000000009` bulundu: UUID = WOLVOX `EFATURA_GUID`, `EARSIVFATURA`, Satış, 120 TRY, durum `CANCELLED - SUCCEED` (portalda silinen taslak).

### Referans UBL (WOLVOX'un ürettiği, 16039)

`UBLVersionID 2.1`, `CustomizationID TR1.2`, `ProfileID EARSIVFATURA`, `ID` = GİB no, `UUID`, `IssueDate` = fatura günü, `IssueTime` = `FATURA.TARIHI` saati, `InvoiceTypeCode SATIS`. `Note`'lar `EFATURA_AYAR` ayarlarından: `ACIKLAMA_2`, `DVZ_KUR:$=S_…` (**45,2714** — `FATURA_KUR`'daki 48,878 değil; kaynağı doğrulanmadı), vade, `ACIKLAMA`, `E_MAIL`, `YAZI_ILE`, `CARI_BAKIYE`. `AdditionalDocumentReference`: `SendingType=KAGIT`, `EkPrm`=ERP no (008700), **XSLT şablonu** (433 KB, gömülü). Satır: `InvoicedQuantity`, `LineExtensionAmount`, KDV `TaxTypeCode 0015`, `Item.Name`/`SellersItemIdentification`, `PriceAmount`.
- Oturum: `Login` → `SESSION_ID`; diğer tüm çağrılarda `REQUEST_HEADER` (`SESSION_ID`, `CLIENT_TXN_ID` GUID, `ACTION_DATE`, `APPLICATION_NAME`, `CHANNEL_NAME` zorunlu).
- İlgili işlemler (soapAction = `<İşlem>Request`): `Login`, `Logout`, `GetInvoice` (arama: `ID`, `UUID`, `DIRECTION`, `HEADER_ONLY`, `INVOICE_CONTENT_TYPE` zorunlu), `GetInvoiceStatus` (`STATUS`, `GIB_STATUS_CODE`, `EARCHIVE_REPORT_STATUS`…), `LoadInvoice` (taslak; `GENERATEINVOICEIDONLOAD` → **numarayı EDM verebilir**), `SendInvoice`, `ArchiveInvoice`, `CancelInvoice`, `GetInvoiceSerial` (`INVOICESERIALCODE`, `INVOICESENDTYPE`, `YEAR`), `CheckUser` (GİB mükellef sorgusu).
- Profil (`GibInvoiceProfileType`): `TemelFatura`, `TicariFatura`, `Kamu`, `OzelEarsivFatura`, … ; tür (`GibInvoiceType`): `Satis`, `Iade`, `Tevkifat`, `Istisna`, …

## Plan

1. **Keşif (yalnızca okuma):** `.env` EDM bilgileriyle `Login` → 16039'un (`PBA2026000000009`) `GetInvoice` ile XML'i (+ `GetInvoiceStatus`) → **referans UBL**. `Logout`. Hiçbir gönderim yok (`EDM_SEND_ENABLED=false`).
2. **UBL üretici:** WOLVOX faturası → UBL-TR XML; referans UBL ile alan alan karşılaştırma (DB'deki `compare-golden` yöntemi).
3. **Numaralandırma ve seri:** EDM mi verir (`GENERATEINVOICEIDONLOAD`, `GetInvoiceSerial`), seri seçimi ve tarih sırası (PBS/PBA, PBE/PBB/PRO/PRE).
4. **Gönderim + geri yazım:** gönder → dönen no/UUID/durum WOLVOX'a (yukarıdaki alanlar). Bu, entegrasyonun WOLVOX'ta **UPDATE** yapması demek; kullanıcı onayı ve ayrı güvenlik katmanı gerekir.
5. **Güvenlik:** `EDM_SEND_ENABLED=false` varsayılan; `EDM_DRAFT_ONLY=true` iken yalnızca taslak; UUID gönderimden önce SQLite'a yazılır (çift gönderim yok); EDM başarılı + WOLVOX geri yazım başarısız → uzlaştırma (`GetInvoiceStatus`).
6. **Test sırası:** EDM test ortamı → WEB (taslak) → production.

### UBL üretici (2026-10-01)

`src/Wolvox.Invoice.Edm/Ubl/` (model, `UblWriter`, `UblComparer`, `TurkishAmountInWords`, `UnitCodes`, `EdmLocalConfig`) + `Adapters.Wolvox/EInvoice/UblFromWolvox` (WOLVOX kaydı → model). CLI: `ubl-build <BLKODU> [--compare <ref.xml>]`, `edm-list`, `edm-get <no1,no2>`, `edm-extract-config <ref.xml> [--supplier] [--kamu]`. `ubl-build` taslak yüklemeyle aynı yolu (`EInvoiceService.BuildAsync`) kullanır.

Referanslarla karşılaştırma (yalnızca bilinçli farklar kaldı):

| WOLVOX kaydı ↔ EDM | Sonuç |
|---|---|
| 16005 ↔ PBS2026000000123 (production e-Arşiv, VKN alıcı, 4 satırlık not) | yalnızca `CARI_BAKIYE` (kullanıcı kararıyla yok) |
| 16039 ↔ PBA2026000000009, 16031 ↔ PBE2026000000429 (WEB'den gönderilen) | + `DVZ_KUR` (karar: fatura anındaki kur) + satıcı adresi (WEB firma kartı production'dan farklı) |
| KAMU: 15949/15950/15951/15964/15998/16006/16017 ↔ PBE2026000000401/402/403/405/419/421/424 | yalnızca `CARI_BAKIYE` (+16017'de `DVZ_KUR`) |
| 13358 ↔ PBE2025000000588 (iade, 2025) | yalnızca notlar |

Kurallar: TCKN alıcı → `Person(FirstName = unvan, FamilyName = ".")`, VKN → `PartyName`; alıcı adresinde boş `cbc:ID`; fatura notu satır satır ayrı `Note`; satır notu `[FATURAHR.BARKODU|](Memo)|||`; tutar `0.############` (nokta); YAZI_ILE grup bazlı büyük harf (`İkibinDörtyüzkırksekiz . ₺`, kuruş `… . Kr`); iskonto satırda `AllowanceCharge` (oranlıysa `MultiplierFactorNumeric`), toplamda `AllowanceTotalAmount`. Satıcı bilgisi **production'dan gönderilmiş** referanstan (`config/edm-supplier.local.json`, git dışı); XSLT `config/edm-xslt/` (git dışı).

**Açık / bilinçli farklar:**
- `DVZ_KUR`: WOLVOX döviz kartındaki eski kuru yazıyor (production'da da 45,2714); kullanıcı kararı: fatura anındaki `DOVIZ_HAREKET` kuru.
- `CARI_BAKIYE`: eklenmiyor (kullanıcı kararı).
- **Alıcı (AccountingCustomerParty) = gönderim anındaki cari kartı**, faturadaki kopya değil (2026-10-02): 15998 → PBE…419'da kart fatura kaydından sonra değiştirilmiş (13:17 → 13:18, gönderim 13:19), UBL'de ad/vergi dairesi/ilçe/adres kartın son hali; 15964 → 405'te vergi dairesi kartta "ALEMDAR", faturada "alemdar". Kimlik (VKN/TCKN) faturadan; kartla uyuşmazsa durur. Adresteki satır sonu tek boşluk (16017 → 424). Ülke kartın `ULKESI_1` değeri ("TÜRKİYE"). `scripts/discovery/ubl-customer-source.sql`.
- **Sayı biçimi:** satır KDV'si double farkı, 15 anlamlı hane, 13 ondalığa kadar (`35000 − 29166.6666666667 → 5833.33333333333`, `200 − 166.666… → 33.3333333333333`).

### KAMU faturası (2026-10-02)

Veri (WEB 2025+, `scripts/discovery/kamu-invoice.sql`, `kamu-buyer.sql`): 342 KAMU faturasının **hepsinde** `CARI.KAMU_KURUMU=1` + `EFATURA_HBIRIMI_VERGINO` dolu + e-Fatura temel senaryo; kamu kurumu carisinde harcama birimsiz fatura yok. 341'inde harcama birimi = faturanın carisinin VKN'si; farklı olan tek fatura (14963) gönderilmemiş.

UBL (8 referans, PBE2026000000401–427; XSLT `efatura.xslt` ile aynı):
- `ProfileID KAMU` (e-Fatura + temel senaryo + harcama birimi; TICARI'de harcama birimi yok sayılır → TICARIFATURA).
- `BuyerCustomerParty` (AccountingCustomerParty'den hemen sonra): `PartyIdentification` (VKN) + `PartyName` + `PostalAddress { BuildingName boş, CitySubdivisionName = CARI.ILCESI_1, CityName = CARI.ILI_1, Country "Türkiye" }`; vergi dairesi/iletişim yok. Kaynak harcama birimi VKN'sinin **cari kartı** (419: faturada "İzmit", kartta ve UBL'de "İZMİT"); aynı VKN'de birden çok kart varsa faturanın carisi.
- `PaymentMeans { PaymentMeansCode 30, PayeeFinancialAccount { ID = IBAN, CurrencyCode TRY } }` (BuyerCustomerParty'den sonra, TaxTotal'dan önce). IBAN 8 faturada aynı (firmanın Garanti TL hesabı). **WOLVOX'ta kaynağı bulunamadı**: `BANKA_HESAP.IBAN_NO` 5 kartta boş, `EFATURA_OPSALAN`/`EFATURA_AYAR`'da yok; yalnızca bir kamu carisinin banka alanına elle girilmiş. Bu yüzden firma bilgisi gibi gönderilmiş referanstan çıkarılır: `edm-extract-config docs\diff\edm\PBE2026000000401.xml --kamu` → git dışı `config/edm-kamu.local.json` (TR IBAN mod-97 kontrolü). Dosya yoksa KAMU faturası açık hatayla durur.
- Desteklenmeyen (açık hata): harcama birimi ≠ faturanın carisi, harcama birimi TCKN.

API (`EInvoiceTypeCheck.CheckPublicInstitution`, plan kurulurken; fatura WOLVOX'a yazılmadan durur, `DOCUMENT_TYPE_MISMATCH`): kamu kurumu carisinde `invoice.spending_unit_tax_number` zorunlu ve carinin VKN'si olmalı; cari e-Fatura + temel senaryo olmalı; kamu kurumu olmayan cariye harcama birimi verilemez.

### Satır barkodu (2026-10-02)

`FATURAHR.BARKODU` = `STOK.BARKODU` (WEB 2025+ 3780 satır; ek barkodla seçilen 212 satırda WOLVOX o barkodu yazar, ör. 15949 "555"; 348 satırda ikisi de boş). API stok koduyla çalışır → ana barkod yazılır (16016/16015 `compare-golden` farksız). UBL satır notu `barkod|(Memo)|||` bu alandan. `scripts/discovery/line-barcode.sql`.

### Dolar (USD) belge (2026-10-03)

`FATURA.EFATURA_HESAP`: 1 = TL belge, 2 = USD belge. WEB 2025+: e-Fatura 1195 TL / 329 USD, e-Arşiv 398 TL / 8 USD (`scripts/discovery/ebelge-currency-flag.sql`). USD belge yalnızca dolar ($) takipli faturada (`DOVIZ_KULLAN=1`, `DOVIZ_BIRIMI='$'`). WOLVOX'ta tutarlar yine TL (KPB) + $ karşılığı (DVZ); e-belge $ tutarlarla.

UBL (5 e-Fatura: PBE2026000000396/398/399/404/423 ↔ 15924/15941/15942/15960/16016; 2 e-Arşiv: PBS2026000000106/062 ↔ 15815/15312 — yalnızca bilinçli farklar):
- `DocumentCurrencyCode USD`, tüm tutarlar `currencyID="USD"`.
- `PricingExchangeRate { SourceCurrencyCode USD, TargetCurrencyCode TRY, CalculationRate = FATURA_KUR $ satış }`: AccountingCustomerParty'den (ve varsa PaymentMeans'ten) sonra, TaxTotal'dan önce.
- Satır: `LineExtension` = R2(`DVZ_TOPLAM_TUTAR`), KDV = `DVZ_KDVLI_TUTAR − DVZ_TOPLAM_TUTAR` (double, ham), `PriceAmount` = `DVZ_KDV_HARICFY` (3 hane; TL 9012.5 / 48.878 → 184.388).
- Başlık `TaxSubtotal`: matrah = R2(`KDV_MATRAHI` / kur), KDV = `KDV_TUTARI` / kur (double, 15 hane: 28840 / 48.878 → 590.040509022464); `TaxTotal` = R2(Σ).
- `LegalMonetaryTotal` = R2(`TOPLAM_ALT/ARA/GENEL_DVZ`).
- `YAZI_ILE`: `ÜçbinBeşyüzkırk . USD Yirmidört . $` (tam kısım "USD", kuruş "$").
- Doğrulanmadı, açık hata: USD + iskonto, USD + KAMU, USD + internet satışı, USD iade.

**Kur:** USD belgelerin 313/337'sinde alış = satış ve çoğunlukla o anki `DOVIZ_HAREKET` kuru değil (15942: 49,7585 ↔ tablo 48,3195) → kullanıcı kuru elle giriyor. API `invoice.exchange_rate` verilirse alış = satış = kur (16016 `compare-golden`: `DOVIZ_ALIS`/`EFATURA_HESAP` eşleşti); verilmezse `DOVIZ_HAREKET`. **`DOVIZ_HAREKET` bazen eski kurla güncelleniyor** (2 Eylül'de 48,19 kaydından sonra 45,19/45,27 kaydı; WOLVOX TL faturalarda da bunu kullanmış, PBS2026000000123: 45,27) → web arayüzü kuru tarihiyle gösterir, düzeltilebilir. `scripts/discovery/usd-invoices.sql`, `usd-earsiv.sql`.

### YAZI_ILE kuruşu ve diğer UBL düzeltmeleri (2026-10-03)

- **Kuruş/sent kesilir, yuvarlanmaz** (TL'de de): 965125,3056 → "… . ₺ Otuz . Kr" (PBB2026000000022; ödenecek 965125.31), 70000,0999 → "Dokuz" (PBE2026000000383), 1409,898 → "Seksendokuz" (PBE2026000000339). Eski kod yuvarlıyordu (hata; üçüncü ondalığı ≥ 5 olan faturalarda yanlış not). `scripts/discovery/amount-words-fraction.sql`.
- Birimi boş satır → `unitCode C62` (PBB2026000000022 14 satır, PBE2026000000339).
- `ACIKLAMA` notu: baştaki boşluk korunur, sondaki silinir ("ACIKLAMA: MSI MB …"; "EPSON 103 " → "EPSON 103"). Satır notundaki barkod kırpılmaz ("SSDDİSK |(Memo)|||").
- Tutar bazlı fatura (cari) iskontosu (`ISK_TUTAR_CARI`, oransız; 15873 → PBE2026000000383) satırlara dağıtılınca WOLVOX iskontoyu yuvarlamadan yazıyor → doğrulanmadı, açık hata (API yalnızca yüzde iskonto üretir).

### Taslak yükleme + WOLVOX'a geri yazım (2026-10-01, uçtan uca çalıştı)

CLI: `edm-load-draft <BLKODU> --confirm <BLKODU> [--generate-id] [--write-back]` (yalnızca `--target test`; `EDM_SEND_ENABLED=true` + `EDM_DRAFT_ONLY=true` gerekir; çift yüklemeye karşı `docs/diff/edm/draft-<id>.json` işareti yüklemeden ÖNCE yazılır).

1. **16042** (ENT-TEST-0007, `WOLVOX_EBELGE=true` ile yazıldı: sayaç 43, `PBA000002638`, kutu işaretli, yuvarlama) → UBL → `LoadInvoice`, `GENERATEINVOICEIDONLOAD=false`: `RETURN_CODE=0`, `LOAD - SUCCEED`, **numara verilmedi** (UUID 228A204A…). EDM'deki XML yüklenenle birebir aynı; EDM PDF'i firma şablonuyla doğru.
2. Aynı fatura `--generate-id --write-back`: EDM **PBS2026000000128** verdi (ana e-Arşiv serisi, sıradaki no) → `EBelgeStatusWriter`: FATURA (`FATURA_NO`/`EFATURA_FATURANO`=PBS…128, `FATURA_NO_ERP`=PBA000002638, `EFATURA_DURUM` 2, `EBELGE` 1, `ENTEGRATOR` 2, GUID, gönderim tarihi, `SUCCEED`, `-100`), CARIHR ve STOKHR `EVRAK_NO`. Önce/sonra farkı WOLVOX'un 16039 gönderimiyle aynı.

Taslak durum değerleri (`SUCCEED`, `-100`) WOLVOX'un WEB taslak gönderiminden; gerçek gönderimde geçmiş veride `PROCESSING`, `25`.

**Temizlik (kullanıcı):** EDM portalında iki test taslağı: numarasız UUID 228A204A… ve PBS2026000000128 (sayaç düzeltmesi gerekir).

### API akışı (2026-10-01)

`approve`: doğrulama → WOLVOX'a yazım (`WOLVOX_EBELGE=true`: kutu işaretli, sayaç 23/43, yuvarlama) → **EDM adımı** (`EDM_SEND_ENABLED=true` ise): UUID depoya ayrılır (`TryReserveEdmUuid`) → `EInvoiceService.LoadDraftAsync` (UBL + `LoadInvoice`, `GENERATEINVOICEIDONLOAD=true`) → numara gelirse `EBelgeStatusWriter` ile WOLVOX'a geri yazım. Durum: `COMPLETED` (taslak + geri yazım), `E_INVOICE_PENDING` (+`EDM_ERROR`). EDM hatası faturayı geri almaz; otomatik tekrar yok. `POST /api/v1/invoices/{id}/e-invoice/retry`: aynı UUID, önce EDM'de bu UUID aranır (varsa yeniden yüklenmez). `GET /invoices/{id}` → `e_invoice {uuid, invoice_no}`. Depo: `submissions.edm_uuid`, `edm_invoice_no`. Test betiği: `scripts/api/e2e-edm-draft.ps1`.

**API-EDM-0001 (16044, internet satışı):** WOLVOX'a yazım temiz (280/280); EDM numaralı yüklemeyi **reddetti**: "iletilen belge tarihine uygun belge no üretilemedi, EDM portalde Tanımlar → Fatura Seri No menüsünden **İnternet Satış faturası için yeni seri** tanımlamalısınız". EDM'de kayıt oluşmadı (UUID 1756E0EF… bulunamadı). Kullanıcı EDM'de internet satışı serisi **PDE**'yi tanımladı (2026-10-02) → `POST /api/v1/invoices/API-EDM-0001/e-invoice/retry`: EDM'de UUID yok → aynı UUID ile yüklendi → **PDE2026000000001**, WOLVOX 16044'e geri yazıldı (`FATURA_NO`/`EFATURA_FATURANO` PDE…001, `FATURA_NO_ERP` PBA000002640, CARIHR/STOKHR `EVRAK_NO`), durum `COMPLETED`. EDM PDF'inde Belge No, Web Sitesi, "Elektronik Olarak iletilmiştir" ve İade Detayları doğru. Yeniden deneme yolu artık `WriteGuard`'ı EDM'ye gitmeden önce doğruluyor (`WRITE_NOT_ALLOWED` 409).

### Geriye tarihli fatura + yan seri (2026-11-06, 007)

**Sorun (007, 31.10.2026 tarihli, 6 gün geriye fatura):** EDM numarayı tarih sırasıyla verir; ana e-Arşiv serisinde (007: `YZA`) daha ileri tarihli fatura varken geriye tarihli faturaya numara üretemez: `FaultException: UUID= ID= faturası yüklenemedi (üretilen fatura numarası daha önce kullanılmış, EDM portalde Tanımlar da Fatura Seri No menüsünden e-Arşiv fatura için yeni seri tanımlamalısınız.)`. Fatura WOLVOX'ta yazılı kalır, durum `E_INVOICE_PENDING` (+ "e-belge EDM adımı başarısız … UUID … ile EDM'de kontrol edilmeli"). Kullanıcı EDM'de 007 için e-Arşiv **yan serisi `YZC`**'yi tanımladı ("YZ ROBOTİK SİSTEMLER - EMRULLAH YOLASIĞMAZ / 2026 / E-Arşiv / YZC").

**Çözüm:** LoadInvoice başlığındaki `INVOICEHEADER.INVOICESERIAL_REQUESTED` alanı (WSDL, `docs/edm/EFaturaEDM-test.wsdl`; üretilen istemcide `Order=22`) ile istenen seri bildirilir. `.env`: `EDM_EARSIV_BACKDATE_SERIES` / `EDM_EFATURA_BACKDATE_SERIES` (3 harf / rakam; **şirket başına**, `COMPANY_007_EDM_EARSIV_BACKDATE_SERIES=YZC`; 001'inki 007'ye MİRAS GEÇMEZ — `CompanyCatalog.NotInherited`). Kural (`EdmOptions.RequestedSeries`): numarayı EDM üretiyorsa (`GENERATEINVOICEIDONLOAD=true`) **ve** fatura tarihi bugünden eskiyse **ve** o belge türü (e-Arşiv / e-Fatura) için seri tanımlıysa istenir; bugünkü faturada ya da seri tanımsızsa alan hiç gönderilmez (eski davranış: EDM ana seriyi seçer). Her iki yol da (onay ve `e-invoice/retry` + "EDM'ye taslak gönder") `EInvoiceService.LoadDraftAsync` üzerinden aynı kuralı kullanır. Sonuç uyarıları: "EDM yan seri: fatura dd.MM.yyyy tarihli (geriye tarihli); EDM'den YZC serisi istendi." ve EDM istenen seriyi kullanmadıysa (verilen numara seri ile başlamıyorsa) "EDM istenen … serisini kullanmadı". Önizleme uyarısına da "Bu şirkette EDM'ye yüklenirken yan seri kendiliğinden istenir (e-Arşiv: YZC)." eklenir.

**Doğrulama durumu (dürüst not):** alanın varlığı ve XML'e yazılışı birim testiyle kanıtlıdır (`EdmSeriesTests`); **EDM'nin alanı bu biçimde (seri kodu `YZC`) kabul edip numarayı `YZC2026…` olarak verdiği canlıda henüz görülmedi** (bulut oturumundan EDM'ye bağlanılamaz). İlk geriye tarihli 007 faturasında sonuç birlikte izlenir; EDM seriyi yine reddederse hata metni olduğu gibi gösterilir (çift belge oluşmaz: yeniden denemede önce UUID EDM'de aranır). Yan seride de tarih sırası kuralı geçerlidir: YZC'de daha ileri tarihli fatura varsa aynı hata döner (yeni yan seri tanımlanır). 001 için de gerekirse `EDM_EARSIV_BACKDATE_SERIES=PBA` (e-Arşiv yan serisi) aynı biçimde verilir; kullanıcı istemedikçe eklenmez.

**Tanı (2026-11-06, ikinci tur):** ilk paketten sonra "EDM'ye yeniden dene" aynı EDM retini verdi (aynı metin, aynı `Session ID`). Buradan EDM'ye bağlanılamadığı için nedeni ayırt edilemedi: sunucu eski sürümde mi kaldı (güncelleme geri alınmış olabilir), `YZC` EDM'nin seri listesinde görünüyor mu, ya da EDM `INVOICESERIAL_REQUESTED` alanını yok mu sayıyor. Bu yüzden ret iletisi kendi kendini açıklar hale getirildi:
- EDM yüklemeyi reddedince (`FaultException`, numarayı EDM üretiyorsa) aynı oturumda **`GetInvoiceSerial`** (salt okunur; kod, yıl, `LASTINVOICEDATEUSED`, `LASTSERIALUSED`, tür, kaynak sistem) okunur ve uyarılara eklenir (`EdmSeriesAdvisor`): "EDM'den YZC serisi istendi" ya da "yan seri İSTENMEDİ (… tanımlı değil)", "EDM serileri: YZA (son fatura 05.11.2026, son sıra 87) · YZC (kullanım kaydı yok) …" ve öneri (istenen seri listede yok / içinde daha ileri tarihli fatura var / tarih bakımından uygun seriler). Seri listesi çağrısı en çok 15 sn bekler, her hatayı yutar; asıl ret iletisini değiştirmez. Seri TÜRÜ (e-Arşiv / e-Fatura) yanıttan güvenle çıkarılamadığı için öneri yalnızca kod + yıl + son tarihe dayanır.
- Her EDM ret iletisinin sonunda **"Sunucu sürümü: yyyyMMdd-HHmm"** (paketle gelen `VERSION.txt`; ayrıca açılışta günlükte `Sürüm …`): güncelleme gerçekten uygulandı mı tek bakışta görülür.
- "EDM'ye yeniden dene" yanıtında ret gerekçesi artık **hata** olarak döner (`WebInvoiceService.PromoteEdmFailure`); arayüz hata listesi boşken "EDM'ye ulaşılamıyor olabilir" yazıyordu, oysa EDM'ye ulaşılmıştı.
- `update-service.ps1`: sağlık denetimi `API_URLS` içindeki `0.0.0.0` / `+` / `*` / `[::]` dinleme adresini `localhost`'a çevirir (eskiden uygulama çalışsa da "yanıt vermedi" diyip eski sürüme dönerdi) ve başarıda "Kurulu surum: …" yazar.

### Gerçek gönderim (GİB'e iletme)

**Kullanıcı kararı (2026-10-02):** entegrasyon numaralı **taslak** yükler (`LoadInvoice`, `GENERATEINVOICEIDONLOAD=true`) ve numarayı WOLVOX'a geri yazar; GİB'e gönderimi kullanıcı **EDM portalından "Gönder"** ile yapar. `SendInvoice` şimdilik gerekmiyor; EDM teknik desteği sorusu engel değil (otomatik gönderim istenirse yeniden açılır).

Dikkat:
- Numara taslak yüklenirken WOLVOX'a yazılır (`EFATURA_DURUM=2`). Portalda taslak **gönderilmeden silinirse** WOLVOX'ta numaralı ama GİB'e gitmemiş fatura kalır → elle düzeltilir. Gönderilmemiş taslakları izlemek için salt okunur bir durum sorgusu önerildi.
- WEB'den yüklenen **test taslakları portaldan gönderilmez, silinir** (TEST_CARI'ye gerçek e-Arşiv olur).
- Taslaklar bekletilmeden gönderilmeli (EDM seri/tarih sırası).

Eski not: SendInvoice kodda yok. Geçmiş veride WOLVOX production gönderimleri `PROCESSING`/`25`; WEB (`TASLAK_DURUMU=1`) gönderimleri taslak (`SUCCEED`/`-100`, numaralı). WSDL'de `SendInvoice` (SENDER/RECEIVER/INVOICE[]), `ArchiveInvoice` (ARCHIVE), `SetArchiveInvoice` var; e-Arşiv'in hangi işlemle ve yüklenmiş taslağın UUID ile gönderilip gönderilemeyeceği dokümanda yok → **EDM teknik desteğine sorulacak**. Gerçek gönderim testi gerçek resmi belge üretir; kullanıcı kararı olmadan yapılmaz.

### İade faturası UBL (2026-10-02)

EDM'deki 29 giden iade faturasının hepsi WOLVOX'tan, e-Fatura TEMELFATURA. Kural (PBE2025000000605/588, PBE2026000000279): `InvoiceTypeCode IADE` + `BillingReference/InvoiceDocumentReference { ID, IssueDate, DocumentTypeCode IADE, DocumentType "İade Edilen Fatura" }` (LineCountNumeric'ten sonra, AdditionalDocumentReference'tan önce); kaynak `FATURA_TEVKIFAT_IADE`. "İADE FATURASIDIR / FATURA NO / TARİHİ" notları kullanıcının fatura notu (otomatik değil). `ubl-build 13358` ↔ PBE…588: yalnızca not farkları (2025'te `DVZ_KUR` yoktu, `CARI_BAKIYE` bilinçli yok).

**API uçtan uca iade:** API-EDM-0002 (`PURCHASE_RETURN`, return_of PDE2026000000001 / 2026-10-01) → WEB 16047 (`PBA000002642`, 7 satır, geri okuma 284 temiz, `FATURA_TEVKIFAT_IADE` yazıldı) → EDM `LoadInvoice` → **PBS2026000000130** (EDM türü "Returned", EARSIVFATURA; iade e-Arşiv için ayrı seri gerekmedi) → WOLVOX'a geri yazım, `COMPLETED`. EDM PDF: "Fatura Tipi: IADE" ve "İadeye Konu Olan Faturalar" tablosu.

### Tutar yuvarlaması (2026 WOLVOX; PBB2026000000024, PBS…126, PBE…430, PBE…279)

Fiyat = KDV hariç birim fiyat, `STOK_FIYAT_HASSASIYETI` (3) hane (KDV dahil 1100 → 916.667); satır `LineExtensionAmount`, satır/başlık `TaxableAmount`, `LegalMonetaryTotal` ve başlık `TaxTotal/TaxAmount` **2 hane**; başlık `TaxSubtotal/TaxAmount` veritabanındaki 4 hane (183.3333); satır `TaxAmount` ham (183.333333333333). 2025 faturalarında fiyat 2 haneydi (13441: 580.74 ↔ bizim 580.742 — sürüm farkı). Fatura notu satırlarının sonundaki boşluk WOLVOX'ta siliniyor.

**KAMU kuralı:** harcama birimi VKN'si **TICARI** senaryoda yok sayılıyor (16031 → PBE2026000000429 TICARIFATURA, kamu bölümü yok); **TEMEL** senaryoda KAMU profili (15949). Ayrıntı: "KAMU faturası" bölümü.

### İnternet satışı (kullanıcı kararı 2026-10-01: web satışları internet satışı)

**EDM taslak testi (16043, numarasız):** kabul (`LOAD - SUCCEED`); PDF'te satıcı "Web Sitesi", "E-Arşiv İzni Kapsamında Elektronik Olarak iletilmiştir" ve şablonun internet satışı "İade Detayları" bölümü çıktı. Numaralı yükleme için EDM'de internet satışı serisi gerekiyor (yukarı bakın). **İade bölümü (EDM ekliyor):** internet satışı işaretli belgeye EDM sunucu tarafında 9 not ekliyor ("İade Detayları", iade edenin adı soyadı/adres/imza, malın cinsi, miktar, birim, fiyat, tutar; bizim 6 notumuz → EDM'de 15). Normal e-Arşiv'de yok. VUK 433/509: internet satışı e-Arşiv faturasında iade bölümü zorunlu (tüketicinin iade formu); e-Fatura alıcıda gerekmez. **Kullanıcı kararı (2026-10-02): kalsın.** Mevzuattaki **"Bu satış internet üzerinden yapılmıştır."** ifadesi WOLVOX şablonunda yok → internet satışında UBL'ye son not olarak eklenir (kullanıcı onayı 2026-10-02; `UblFromWolvox.InternetSaleStatement`).

API: `invoice.internet_sale { web_address, payment_method, payment_intermediary, payment_note, payment_date, shipment_date, carrier { tax_number | tc_number, name } }` (WOLVOX'a yazılmaz; yalnızca e-belge).


WOLVOX geçmişinde internet satışı alanları (`FATURA.EFATURA_ODEME_TURU/_DIGER`, `KARGO_FIRMASI/NO/TARIHI`) dolu **hiç fatura yok** (`scripts/discovery/internet-sales.sql`) → WOLVOX referansı yok; ilk taslak denemesinde EDM doğrulaması esas alınacak.

- EDM SOAP başlığı: `INVOICEHEADER.INTERNETSALES=true` + `INTERNETSALESDETAILS`: `webAdresi`, `odemeSekli`, `odemeAracisiAdi`, `odemeTarihi`, `gonderiBilgileri{ gonderimTarihi, gonderiTasiyan{ tuzelKisi{vkn, unvan} | gercekKisi{tckn, adiSoyadi} } }`.
- UBL (GİB e-Arşiv kılavuzu, entegratör özetleri): `AccountingSupplierParty/Party/WebsiteURI`, `PaymentMeans/PaymentMeansCode` (1 ödeme aracısı, 10 kapıda ödeme, 30 EFT/havale, 48 kredi/banka kartı, 97 diğer + `InstructionNote`), `PaymentMeans/PaymentDueDate`, `Delivery/CarrierParty` (VKN/TCKN + ad), `Delivery/Despatch/ActualDespatchDate`; gönderim tipi `ELEKTRONIK`.
- Kaynak sistemden (PHP API) gelmesi gerekenler: web adresi, ödeme şekli (+ aracı adı / diğer açıklaması), ödeme tarihi, gönderim tarihi, taşıyıcı (VKN+unvan veya TCKN+ad soyad), alıcı e-postası (elektronik teslim).

**Açık:** internet satışı e-Arşiv ek bilgileri (web adresi, ödeme şekli/tarihi, taşıyıcı) kaynak sistemden gelecek; e-Arşiv müşteriye e-posta/PDF; iptal ve iade.
