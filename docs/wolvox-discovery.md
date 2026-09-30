# WOLVOX Discovery Raporu

- Tarih: 2026-09-29
- Mod: DISCOVERY (salt okunur)
- Kapsam: Yerel istemci makine (DESKTOP-20BEJKG) ve uzak WOLVOX DB'sinin sistem tabloları (metadata) incelendi.
- **Uzak DB'ye yalnızca READ ONLY transaction ile, sadece sistem tablolarından SELECT yapıldı (2026-09-29). Hiçbir yazma işlemi yapılmadı.** Ayrıntılar: [wolvox-schema.md](wolvox-schema.md)

## Özet Tablo

| Başlık | Bulgu | Kaynak / Güven |
|---|---|---|
| WOLVOX Version | AKINSOFT Wolvox ERP **s9.03.05** – Muhasebe Otomasyonu | `ERP/TEMP/EFatura_Request.xml` → `APPLICATION_NAME` (Mayıs 2025 tarihli; o tarihten bu yana güncellenmiş olabilir) |
| Database Type | Firebird | Yerel Firebird istemci/sunucu kurulumu, WOLVOX 9 mimarisi |
| Database Version | Uzak sunucu: **Firebird 2.5.6**, ODS 11.2, dialect 3, WIN1254. 421 tablo, FK yok | `MON$DATABASE`, `RDB$GET_CONTEXT` |
| Database Host | **176.240.28.12**, Firebird portu **3050** (istemci ayarındaki 3055 başka bir AKINSOFT servisi) | WERP9 process bağlantıları, başarılı isql bağlantısı |
| Company | **PRODOS BİLİŞİM** (şirket BLKODU = 13) | `SettingSR` → `VARSAYILAN_SIRKET_*` |
| Period | **2022** (kullanıcı onayladı), DB `Database_FB\001\2022\WOLVOX.FDB` | Kullanıcı, `ServerInfo.txt` |
| Integration API | Resmi, belgelenmiş bir fatura yazma API'si **tespit edilmedi**. `ERP/AsRestIntf.dll` bulundu; amacı ve dış kullanıma açık olup olmadığı **bilinmiyor** | Dosya sistemi |
| Web Integration | **DB'de kurulu:** `FATURA`, `CARI`, `STOK`, `STOKHR` vb. tablolarda `WEBENTTRG_*` trigger'ları ve `WEBENT_LOG_TABLE` var. Hangi yönde çalıştığı (WOLVOX→web ve/veya web→WOLVOX sipariş/fatura) **doğrulanmadı**; lisansta `WOO` kodu var | Şema keşfi |
| Invoice Module | Fatura modülü kullanımda (`TF_FaturalarF`, `TK_FaturaF`, `TF_EFaturaF` form ayarları mevcut) | `ERP/Settings/Ini/uzak/FormSetting/` |
| E-Invoice Provider | e-Fatura aktif. UBL-TR 2.1, `CustomizationID=TR1.2`, `ProfileID=TEMELFATURA`. SOAP servisi (`GetInvoiceRequest`, `REQUEST_HEADER/SESSION_ID/CLIENT_TXN_ID`, `CHANNEL_NAME=AKINSOFT`). Özel entegratör: **EDM** (kullanıcı teyidi, 2026-10-01). Resmi GİB numarası ve seri/tarih sırası EDM portalında yönetiliyor | `ERP/TEMP/EFatura_*.xml`, `EStateUbl.xml`, `EFatura_Giden/*.xml` |
| Customer Structure | `CARI`: PK `BLKODU`, UNIQUE `CARIKODU`; `VERGI_NO`, `TC_KIMLIK_NO` (indeks yok), e-Fatura alanları. ID `CARI_GEN`, cari kodu `SAYAC_CR_1_GEN` (diff ile doğrulandı) | Şema keşfi |
| Stock Structure | `STOK`: PK `BLKODU`, UNIQUE `STOKKODU`, `BARKODU` indeksli, `KDV_ORANI`, `BIRIMI`; ID `STOK_GEN` | Şema keşfi |
| Recommended Integration Method | Aşağıya bakın | — |
| Production Risk | **YÜKSEK.** Aşağıya bakın | — |
| Missing Information | Aşağıya bakın | — |

## Bağlantı Parametreleri (istemci `ServerInfo.txt`)

| Alan | Değer |
|---|---|
| Sunucu | `176.240.28.12` port `3055` |
| ERP DB dosyası (sunucu yolu) | `C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB` (şirket `001`, dönem `2022`) |
| Restaurant DB (ayrı) | `C:\AKINSOFT\Wolvox9\Database_FB\007\2023\WOLVOX.FDB` |
| Charset / Collation | `WIN1254` / `PXW_TURK_CI_AI`, `DBISUNICODE=0`, `DATABASETYPE=0` (Firebird) |
| İstemcinin DB kullanıcısı | `SYSDBA` (WOLVOX uygulama kullanıcısı: `uzak`) |
| Lisanslı modüller | `LISANSLIMODULLER` içinde `FAT` (fatura), `EFT`/`EFG`/`EAG`, `IRS`, `EIG`, `SIP` ve `WOO` kodları var. Kodların anlamı AKINSOFT tarafından belgelenmedi. `WOO` bir WooCommerce/web entegrasyonu olabilir ama **doğrulanmadı** |

Not: DB yolu yılı `2022` gösteriyor. Aktif dönemin 2022 olup olmadığı veya yeni dönem DB'lerinin (`001\2025`, `001\2026`) bulunup bulunmadığı sunucuda doğrulanmalı.

## Read-only Şema Keşfi Araçları (hazır, henüz çalıştırılmadı)

- `scripts/discovery/schema-discovery.sql`: `READ ONLY` transaction içinde yalnızca sistem tablolarından SELECT yapar ve `ROLLBACK` ile biter. Veri tablolarına dokunmaz; `GEN_ID` çağırmaz.
- `scripts/discovery/run-schema-discovery.ps1`: bağlantı bilgisini `.env` dosyasından okur. Şifreyi yalnızca isql process ortamına verir, loglamaz. SQL'de yazma, DDL veya generator ifadesi görürse çalışmayı reddeder. Çıktıyı `docs/schema/wolvox-schema-raw.txt` dosyasına yazar.
- Test: boş kimlik bilgisiyle çalıştırma reddedildi. Regex koruması `UPDATE`/`GEN_ID` ifadelerini yakalıyor, `RDB$UPDATE_RULE` için yanlış alarm vermiyor.

### İlk çalıştırma denemesi (2026-09-29)

- Sonuç: `SQLSTATE = 08004 – connection rejected by remote interface`. Bağlantı kurulmadı; hiçbir sorgu çalışmadı.
- Firebird 2.5 istemcisinde bu hata, TCP bağlantısı kurulduğu ama protokol el sıkışmasının reddedildiği anlamına gelir. Olası nedenler:
  1. Sunucu Firebird 3/4/5 ve `WireCrypt=Required` veya yalnızca `Srp` kimlik doğrulaması açık. 2.5 istemcisi bu ayarları desteklemez.
  2. 3055 portu, beklenen Firebird örneğinden başka bir servise yönlendiriliyor.
- Bu makinede WOLVOX'un kullandığı istemci de 2.5.6 (`SysWOW64\GDS32.DLL`). WOLVOX istemcisinin buradaki son kullanım izi **Mayıs 2025**; şu an çalışmıyor. İstemci ayarları eskimiş olabilir (sunucu taşınmış ya da Firebird yükseltilmiş olabilir).
- Bu makineden aynı IP'nin 8006 portuna yoğun trafik var (bu port genellikle Proxmox VE arayüzüdür). Yerel IP 192.168.10.98 olduğundan, 176.240.28.12 büyük ihtimalle ofisin NAT arkasındaki public IP'si ve WOLVOX sunucusu bir VM olabilir. **Doğrulanmadı.**

## Ortam Detayları

- Kurulum yolu: `C:\AKINSOFT\Wolvox9\` (`ERP`, `Restaurant`, `KontrolPanel`, `Utils`, `Setup`)
- İstemci exe: `ERP\WERP9.exe`, `ERP\Wolvox9Ent.dll`
- Kurulum tipi: `INSTALLTYPE=2` (istemci), Kontrol Paneli: `176.240.28.12:3056`
- Yerel Firebird 2.5 servisi çalışıyor (3050), ancak yalnızca örnek DB'ler var. WOLVOX verisi **uzak sunucuda**.
- WOLVOX kullanıcıları (istemci ayarı): `uzak`, `SYSDBA`
- `isql.exe` yerel olarak mevcut, yani read-only şema keşfi için ek kurulum gerekmiyor.
- Bu makinede ilgisiz başka FDB dosyaları var (OctoPlus6, kurs vb.). Kapsam dışı.

## Recommended Integration Method

**Güncelleme (şema keşfi sonrası):** DB'de WOLVOX Web Entegrasyon altyapısı (`WEBENTTRG_*` trigger'ları, `WEBENT_LOG_TABLE`) kurulu. Bu yüzden 1. öncelik, AKINSOFT bayisinden bu modülün **web → WOLVOX yönünde sipariş/fatura aktarımını** destekleyip desteklemediğini öğrenmek. Destekliyorsa entegrasyon bu resmi kanal üzerinden yapılmalı; örneğin sipariş aktarılır, WOLVOX'ta faturaya dönüştürülür. Doğrudan DB yazımı son seçenek. O yola gidilirse bile Web Entegrasyon trigger'larının da tetikleneceği ve şemada FK/UNIQUE fatura no koruması olmadığı hesaba katılmalı.

Skill öncelik sırasına göre:

1. **AKINSOFT resmi API / Web Service / Web Entegrasyon**: Kurulumda bulunamadı. Bu yol **AKINSOFT bayisine sorulmalı**; eldeki lisansta bir fatura aktarım API'si veya Web Entegrasyon modülü varsa tercih edilecek yöntem budur.
2. Resmi yol yoksa **kontrollü DB entegrasyonu**, şu aşamalarla yapılmalı:
   1. Read-only şema keşfi: tables, views, procedures, triggers, generators, FK'lar, index'ler.
   2. **Test şirketi/dönemi** (veya production backup'ının restore edilmiş kopyası) üzerinde manuel test faturası kesilmeli, öncesi ve sonrası için snapshot alınıp DB diff çıkarılmalı. Sonuç `docs/wolvox-invoice-db-diff.md` dosyasına yazılır.
   3. Yazma işlemi WOLVOX'un kendi generator'ları ve trigger'ları üzerinden, tek transaction içinde yapılmalı. Faturalar e-Fatura gönderimi için WOLVOX arayüzünde "bekleyen" durumda bırakılmalı; ilk aşamada e-Fatura gönderimini WOLVOX yapar.
3. Her iki durumda da uygulama katmanı aynı kalır: `Source Adapter → Normalized Model → Validation → Cari/Stok eşleştirme → Onay → Wolvox Adapter`. `AUTO_INVOICE=false` ve onay adımı zorunlu olur.

## Production Risk

- **YÜKSEK**: Veritabanı sunucusu public IP üzerinde (`176.240.28.12:3055`) ve internetten erişilebilir durumda.
- **YÜKSEK**: İstemci ayar dosyasında **SYSDBA** kullanıcı adı ve şifresi (`USERPWD`) saklanıyor. Entegrasyon için SYSDBA kullanılmamalı; yalnızca SELECT yetkili, ayrı bir Firebird kullanıcısı açılmalı. Şifre değişikliği ve erişimin IP ile kısıtlanması değerlendirilmeli.
- Uzak sunucudaki Firebird sürümü bilinmiyor. İstemci kütüphanesi (2.5) uyumluluğu doğrulanmalı.
- Doğrudan DB yazımı, WOLVOX'un iş kurallarını (fiş numaralama, cari/stok bakiye güncellemeleri, e-Fatura durum alanları) atlayabilir. Diff analizi yapılmadan yazma yapılmamalı.
- Backup ve rollback prosedürü henüz tanımlı değil.

## Missing Information

1. Uzak sunucunun Firebird sürümü ve güncel dönem DB dosyası. Yol biliniyor: `...\Database_FB\001\2022\WOLVOX.FDB`
2. Aktif çalışma dönemi (ayardaki 2022 güncel olmayabilir)
3. AKINSOFT lisansında Web Entegrasyon / API / fatura aktarım modülü olup olmadığı
4. e-Fatura özel entegratörünün adı ve e-Arşiv kullanımı
5. Test amaçlı kullanılabilecek bir şirket/dönem ya da restore edilebilir bir backup
6. Read-only DB kullanıcısı (SYSDBA dışında)
7. Kaynak sistem: faturalar nereden gelecek (Prodos web, sipariş sistemi vb.) ve `external_id` formatı
8. Mevcut backup politikası (sıklık, yer, restore testi)

## Sonraki Adım (onay bekliyor)

- Kullanıcı onayıyla, uzak sunucuya **yalnızca SELECT** sorgularıyla (`isql` + read-only transaction, tercihen SYSDBA dışı bir kullanıcıyla) bağlanıp şu bilgileri çekmek: sistem tabloları (`RDB$RELATIONS`, `RDB$RELATION_FIELDS`, `RDB$TRIGGERS`, `RDB$GENERATORS`, `RDB$PROCEDURES`, `RDB$INDICES`, `RDB$REF_CONSTRAINTS`) ve `MON$DATABASE` (sürüm/ODS). Sonuç `docs/wolvox-schema.md` dosyasına yazılır.
- Paralelde AKINSOFT bayisinden resmi entegrasyon seçenekleri sorulmalı.
