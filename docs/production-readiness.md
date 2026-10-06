# Production Hazırlığı

Entegrasyonun production WOLVOX'a (şirket 001) **yazmaya** başlamadan önce tamamlanması gerekenler. Bu doküman hazırlandığında (2026-09-30) production'a yazma **kapalıydı**.

> **Güncel (2026-10-05):** kullanıcı kararıyla canlıya geçildi. Sunucudaki API servisi production'a yazıyor (E2 aşağıda). Açık kalan engeller: E4 kısıtlı Firebird kullanıcısı (şimdilik SYSDBA), E5 yedek provası, E7 Firebird portunun kapatılması.

Komutlardaki `<...>` alanları yer tutucudur. **Gerçek şifreler bu dosyaya, Git'e, e-postaya veya sohbete yazılmaz.**

---

## 0. Production engelleri (kod ve karar)

Bunlar tamamlanmadan production yazımı açılamaz:

| # | Engel | Durum | Açıklama |
|---|---|---|---|
| E1 | **Belge türü / sayaç seçimi** | Kararlaştırıldı + kodlandı; WEB'de gönderim testi bekliyor | **Karar (kullanıcı, 2026-10-01):** sayaç **WOLVOX_SF (22, A seri)** kalır. WOLVOX'un kendi akışıyla aynı: A seri ilk kayıt, gönderimde EDM resmi numarası (`FATURA_NO`), A numarası `FATURA_NO_ERP`'de. e-Fatura/e-Arşiv ayrımı `EFATURA_TURU` = `CARI.EFATURA_KULLAN` (1/2). Otomatik 23/43 seçimi gereksiz. `Write/EInvoiceTypeCheck.cs` onayda kontrol eder: kart e-Arşiv ama VKN GİB listesinde (`EFATURA_FIRMA`) → `DOCUMENT_TYPE_MISMATCH`; kart e-Fatura ama listede yok → uyarı (liste eksik: 434 fatura sorunsuz gönderilmiş); tür boş → durdurulur; 23/43 yapılandırılırsa cariyle uyumu. **Kalan:** entegrasyonun yazdığı bir faturanın WOLVOX'tan EDM'ye gönderilip resmi numara aldığı doğrulanmadı (WEB'den gönderim EDM portalına gerçek taslak düşürür; kullanıcı kararı). Resmi seri/tarih sırası EDM'de yönetilir. |
| E1b | **Fatura tarihi** | Kodlandı; WEB'de test yazımı bekliyor | **Karar (kullanıcı, 2026-10-01).** `invoice_date` boş/bugün → onay anı; geçmiş gün → o gün + onay saati. En fazla 7 gün geriye (onay günü esas; onayda yeniden doğrulanır), ileri tarih yok. Kur fatura anına göre. `KAYIT_TARIHI` = onay anı; `FATURA.VADESI` ve borç `CARIHR.VADESI` = kayıt günü; tahsilat vadesi fatura günü. Geriye tarihlide istek ve onay yanıtında EDM seri uyarısı. Kurallar production geçmişinden (`scripts/discovery/backdated-invoices.sql`, 60+ geriye tarihli fatura). DRY_RUN planı doğrulandı; gerçek yazım WEB'de henüz yapılmadı. |
| E2 | **Production yazma kilidi** | **Açıldı (kullanıcı kararı 2026-10-04/05)** | `WriteGuard`: production (DB yolu `WOLVOX_DATABASE` ile aynı) yalnızca `productionCapable` çağıranda (API servisi; CLI asla) ve `WOLVOX_ALLOW_PRODUCTION_WRITE=true` + `WOLVOX_WRITE_ALLOWED_DB` = prod yolu + `ALLOW_DIRECT_DB_WRITE=true` + `DRY_RUN=false` iken. Kapatmak: sunucu `.env`'inde `WOLVOX_ALLOW_PRODUCTION_WRITE=false` (ya da `DRY_RUN=true`) + servisi yeniden başlatmak. Testler: `WriteGuardTests`. |
| E3 | **e-Belge gönderim süreci** | Karar bekliyor | Entegrasyon e-belge göndermez; faturayı "gönderilecek" (`EFATURA_DURUM=1`) bırakır. WEB testlerinde bu faturalar kendiliğinden gönderilmedi. Production'da kimin, hangi WOLVOX ekranından, ne sıklıkla göndereceği belirlenmeli. İsteğe bağlı: e-belge durum takibi (GİB no'sunu API kaydına yansıtma) geliştirilmesi. |
| E4 | **Kısıtlı Firebird kullanıcısı** | Yapılacak | Bölüm 1. |
| E5 | **Yedek + geri dönüş provası** | Yapılacak | Bölüm 2. |
| E6 | **Kaynak sistem bağlantı modeli** | Karar bekliyor (kullanıcı sonra bakacak) | Push (HTTPS/VPN gerekir) veya pull (önerilen). `docs/api.md`. |
| E7 | **Firebird portunun internete kapatılması** | Planlandı | Bölüm 3. Zorunlu değil ama yüksek risk. |
| E8 | **Dönem değişimi** | Prosedür gerekli | Aktif dönem DB'si yol olarak `.env`'de (`...\001\<yıl>\WOLVOX.FDB`). WOLVOX'ta yeni döneme geçildiğinde `.env` güncellenmeli, varsayılan profil ve sayaçlar yeni DB'de kontrol edilmeli, servis yeniden başlatılmalı. |

**İki katmanlı numaralandırma (kullanıcı ekran görüntüleri, 2026-10-01):**

| Katman | Nerede | Ne | Entegrasyonun ilgisi |
|---|---|---|---|
| Yerel WOLVOX sayaçları | WOLVOX → Sayaç Tanımları | `WOLVOX_SF` (22, seri A, 6 hane), `WOLVOX_ESF` (23, `PBE2021` + 9 hane), `WOLVOX_EASF` (43, `PBA` + 9 hane). Önekler sabit (`PBE2021` yılı değişmiyor) → yalnızca iç ERP numarası. | Sayaç ID'si seçilir (belge türü), ERP no üretilir. |
| EDM portal serileri | EDM → Fatura Seri No | Yıl bazlı, yılbaşında sıfırlanan resmi seriler. e-Arşiv: `PBS` (ana), `PBA`; e-Fatura: `PBE` (ana), `PBB`, `PRO`, `PRE`. Her serinin kendi "son fatura tarihi" var. | Yok. Gönderimde resmi no (`<seri><yıl><9 hane>`) EDM'den gelir, `FATURA_NO`'ya yazılır; ERP no `FATURA_NO_ERP`'ye taşınır. |

**Gerçek sayaç kullanımı** (WEB kopyası, production geçmişi; `scripts/discovery/counter-usage.sql`, çıktı `docs/schema/counter-usage-web-raw.txt`; silinmiş/iptal hariç):

| Yıl | Sayaç 23 (e-Fatura) | Sayaç 43 (e-Arşiv) | Sayaç 22 (Satış) | 22'den GİB no alan |
|---|---|---|---|---|
| 2024 | 1354 | 323 | 251 | 133 |
| 2025 | 991 | 348 | 251 | 85 |
| 2026 (kopya tarihine kadar, testler dahil) | 394 | 139 | 159 | 68 |

Sonuç: sayaç 22 production'da **aktif kullanılıyor** ve bu faturaların bir kısmı sonradan e-Fatura/e-Arşiv olarak gönderiliyor; kalanı GİB no almamış. Sayaç–belge türü eşleşmesi katı değil (az sayıda 23 + e-Arşiv, 43 + e-Fatura). Kullanıcı teyidi: WOLVOX_SF ile açılan fatura A seri kaydedilir, resmileşince EDM numarası alır → entegrasyon için de 22 seçildi (E1).

**İlk (ERP) numara biçimi, 2025+ (`FATURA_NO_ERP`, gönderilmemişse `FATURA_NO`):** WOLVOX_SF (22) ile açılan faturaların tamamı A seri `008…` ile kaydediliyor; e-belge olarak gönderilince (`EFATURA_DURUM=2`, 153 fatura) numara EDM'nin resmi numarasıyla değişiyor, A numarası `FATURA_NO_ERP`'de kalıyor (kullanıcı teyidi, 2026-10-01). WOLVOX_ESF (23) ile gönderilenlerin 1316/1341'i `PBE2021…`, WOLVOX_EASF (43) ile gönderilenlerin 350/357'si `PBA…` ile başlıyor. Yani A seri her faturanın ilk kaydı değil, yalnızca WOLVOX_SF seçilen faturaların. e-Fatura/e-Arşiv ayrımını gönderimde sayaç değil `EFATURA_TURU` belirliyor (22'den her iki türde de gönderim var). 22'de gönderilmemiş 257 fatura (70 e-Fatura, 187 e-Arşiv türünde) var.

Geriye tarihli fatura, son fatura tarihi o tarihten ileri olmayan bir seriden gönderilmelidir (ör. ana seri 30/09'da kullanılmışsa 15/09 tarihli e-Arşiv `PBA` gibi yan seriden). Seri seçimi gönderim anında EDM/WOLVOX tarafında yapılır; E1b'deki uyarı bu yüzden gereklidir.

---

## 1. Kısıtlı Firebird kullanıcısı

**Amaç:** Servis SYSDBA ile değil, yalnızca gereken tablolarda yetkisi olan bir kullanıcıyla bağlansın.

**Önemli notlar**
- Firebird 2.5'te kullanıcılar sunucu genelidir (`security2.fdb`). Yetkiler (GRANT) ise **her veritabanında ayrı** verilir: production 001 DB'si ve WEB test DB'si ayrı ayrı.
- Firebird 2.5 klasik kimlik doğrulamada **şifrenin yalnızca ilk 8 karakteri** anlamlıdır. 8 karakterlik güçlü, rastgele bir şifre seçin.
- Firebird 2.5'te generator'lar (`GEN_ID`) için yetki yoktur; her kullanıcı kullanabilir.
- **SYSDBA şifresini değiştirmeden önce:** WOLVOX istemcileri de SYSDBA ile bağlanıyor. Değişiklik, tüm istemcilerde WOLVOX bağlantı ayarının güncellenmesini gerektirir; bu ayrı ve koordineli bir iştir.

**1.1 Kullanıcıyı oluşturma** (sunucuda, Firebird `bin` klasöründe; kullanıcı adı örnek):

```bash
gsec -user SYSDBA -password <SYSDBA_SIFRESI> -add WOLVOX_ENT -pw <8_KARAKTER_SIFRE>
```

**1.2 Yetkiler** (her iki DB'de ayrı ayrı; `isql` ile SYSDBA olarak bağlanıp çalıştırın):

```sql
-- Okuma: eşleştirme, plan bağlamı, doğrulama (geri okuma)
GRANT SELECT ON CARI            TO WOLVOX_ENT;
GRANT SELECT ON STOK            TO WOLVOX_ENT;
GRANT SELECT ON AYAR            TO WOLVOX_ENT;
GRANT SELECT ON FATURAFISSAYAC  TO WOLVOX_ENT;
GRANT SELECT ON DOVIZ_HAREKET   TO WOLVOX_ENT;
GRANT SELECT ON EFATURA_FIRMA   TO WOLVOX_ENT;
GRANT SELECT ON FATURA          TO WOLVOX_ENT;
GRANT SELECT ON FATURAHR        TO WOLVOX_ENT;
GRANT SELECT ON FATURA_KDV      TO WOLVOX_ENT;
GRANT SELECT ON FATURA_KUR      TO WOLVOX_ENT;
GRANT SELECT ON STOKHR          TO WOLVOX_ENT;
GRANT SELECT ON CARIHR          TO WOLVOX_ENT;
GRANT SELECT ON KASAHR          TO WOLVOX_ENT;

-- Yazma: yalnızca fatura yazma planının eklediği tablolar (UPDATE/DELETE YOK)
GRANT INSERT ON FATURA      TO WOLVOX_ENT;
GRANT INSERT ON FATURAHR    TO WOLVOX_ENT;
GRANT INSERT ON FATURA_KDV  TO WOLVOX_ENT;
GRANT INSERT ON FATURA_KUR  TO WOLVOX_ENT;
GRANT INSERT ON STOKHR      TO WOLVOX_ENT;
GRANT INSERT ON CARIHR      TO WOLVOX_ENT;
GRANT INSERT ON KASAHR      TO WOLVOX_ENT;   -- kapalı fatura

-- Trigger'ların dokunduğu nesneler (WEBENTTRG_*, STOKHR_ONINSERT, CARIHRK_ONINSERT)
GRANT SELECT, INSERT, UPDATE ON WEBENT_LOG_TABLE TO WOLVOX_ENT;
GRANT SELECT ON STOKHR_MALIYET TO WOLVOX_ENT;
GRANT EXECUTE ON PROCEDURE SP_GEN_ID TO WOLVOX_ENT;

COMMIT;
```

> **Doğrulanmadı:** Trigger'ların ve trigger içindeki `EXECUTE STATEMENT` çağrılarının Firebird 2.5'te hangi yetkilerle çalıştığı test edilmedi. Liste bu yüzden **önce WEB test DB'sinde** denenmelidir (1.3). Eksik yetki hatası görülürse (`no permission for ... access to ...`) ilgili GRANT eklenir ve bu doküman güncellenir.

**1.3 Doğrulama (WEB test DB'sinde)**
1. WEB DB'sine yukarıdaki GRANT'ları uygulayın.
2. `.env`'de `WOLVOX_TEST_USER` / `WOLVOX_TEST_PASSWORD` alanlarını yeni kullanıcıya çevirin.
3. Salt okunur kontroller: `check-connection`, `compare-golden 16028` (bkz. `docs/development.md`).
4. Yazma kontrolü: yedek alındıktan sonra, onayla, `write-test` ile bir normal ve bir kapalı fatura yazın. Geri okuma temiz çıkmalı.
5. Kısıtın çalıştığını doğrulayın: kullanıcının örneğin `DELETE FROM FATURA ...` yapamadığını `isql` ile gösterin (yetki hatası beklenir; test DB'sinde, WHERE ile hiçbir satırı hedeflemeyen bir ifadeyle).

---

## 2. Yedek ve geri dönüş

### 2.1 Yedek

- **Araç:** `gbak`. Firebird çalışırken `.FDB` dosyasını kopyalamak tutarsız yedek üretebilir.
  ```bash
  gbak -b -g -user SYSDBA -password <SYSDBA_SIFRESI> localhost:<DB_YOLU> <YEDEK_KLASORU>\WOLVOX_001_<tarih>.fbk
  ```
  `-g`: çöp toplamayı atlar (daha hızlı yedek).
- **Entegrasyon deposu:** `C:\WolvoxInvoiceApi\data\submissions.db`. Hangi `external_id`'nin hangi WOLVOX faturasına dönüştüğünü tutar (çift fatura koruması). WOLVOX yedeğiyle **aynı anda** yedeklenmeli.
- **Sıklık / saklama:** Production yazımı başladıktan sonra en az günlük; ilk hafta her toplu işlemden önce. Yedekler sunucu dışında da saklanmalı.

### 2.2 Geri yükleme provası (bir kez, production yazımından önce)

```bash
gbak -c -user SYSDBA -password <SYSDBA_SIFRESI> <YEDEK>.fbk localhost:C:\RestoreTest\WOLVOX_RESTORE.FDB
```

Geri yüklenen DB'ye `check-connection` ile bağlanıp kayıt sayılarını kontrol edin. Prova DB'si WOLVOX istemcilerine **tanıtılmamalı**; kopya DB'de gerçek e-Fatura ayarları var ve belge gönderebilir.

### 2.3 Geri dönüş seviyeleri

| Seviye | Durum | Yapılacak |
|---|---|---|
| 1 | Tek/az sayıda hatalı fatura, **e-belge gönderilmemiş** | Servisi durdurmaya gerek yok. WOLVOX'ta faturayı iptal/sil. Silme iki aşamalıdır: "sil" (`SILINDI=1`), sonra "veritabanından sil". API kaydı `CREATED` kalır; kaynak sisteme bildirilir. |
| 2 | e-Belge **gönderilmiş** | Resmi belgeye dokunulmaz. İade/düzeltme WOLVOX'taki olağan süreçle yapılır. |
| 3 | Toplu hata (yanlış eşleme, yanlış tutar kuralı vb.) | (a) `.env` → `ALLOW_DIRECT_DB_WRITE=false`, `DRY_RUN=true`, servisi yeniden başlat. (b) Etkilenen faturaları listele: `data\submissions.db` (`wolvox_invoice_id`) veya `SELECT BLKODU, FATURA_NO, TARIHI FROM FATURA WHERE KAYDEDEN = 'ENTEGRASYON' AND TARIHI >= '<tarih>'`. (c) Seviye 1/2'ye göre tek tek düzelt. (d) Kök nedeni referans karşılaştırmasıyla (`compare-golden`) bul, düzelt, test et. |
| 4 | Veritabanı bütünlüğü bozuldu | **Son çare:** gbak yedeğinden geri yükleme. Yedekten sonraki **tüm WOLVOX işlemleri** (entegrasyon dışı olanlar dahil) kaybolur; muhasebe ile koordineli yapılmalı. `submissions.db` de aynı ana ait yedekten geri alınmalı. |

Not: Generator'lar transaction dışıdır. Yazım hatası olup rollback yapılsa bile alınan fatura numarası boşta kalır; bu, numara sırasında atlama olarak görünür.

---

## 3. Firebird portunu internete kapatma planı

**Mevcut durum (keşif, 2026-09-29):**
- WOLVOX DB sunucusunun Firebird portu (`3050`) public IP üzerinden erişilebiliyor.
- İstemci ayar dosyasında kayıtlı SYSDBA bilgisi var.
- Aynı IP'de AKINSOFT servis portları (`3055`, `3056`) ve olası bir Proxmox arayüzü (`8006`) görüldü.
- Geliştirme makinesi ofis ağında olduğu halde DB'ye public IP üzerinden bağlanıyor (NAT).

**Adımlar**
1. **Envanter:** WOLVOX'a hangi istemcilerin, nereden bağlandığını çıkarın (ofis içi / uzaktan). Uzak kullanıcılar varsa internet üzerinden doğrudan Firebird'e bağlanıyor olabilirler.
2. **Alternatif erişim:** Uzak kullanıcılar için VPN (ör. site-to-site veya istemci VPN). Ofis içi istemciler sunucunun **yerel ağ IP'sini** kullanacak şekilde WOLVOX bağlantı ayarında güncellenir.
3. **Entegrasyon servisi:** WOLVOX sunucusunda ya da aynı ağda kurulur (`docs/deployment-windows-service.md`), `.env`'de host olarak yerel adres (`localhost` veya LAN IP).
4. **Kapatma:** Router/NAT'ta `3050` yönlendirmesi kaldırılır ya da yalnızca belirli kaynak IP'lere izin verilir. `3055/3056` (AKINSOFT) ve `8006` için de aynı değerlendirme yapılır (AKINSOFT lisans/güncelleme gereksinimleri bayiden teyit edilmeli).
5. **Doğrulama:** Dışarıdan `Test-NetConnection <public IP> -Port 3050` → başarısız; içeriden WOLVOX istemcileri ve entegrasyon `health` → çalışıyor.
6. Kapatmanın ardından SYSDBA şifre değişikliği planlanabilir (1. bölümdeki nota bakın).

---

## 4. Production'da ilk yazım kontrol listesi

**Hazırlık**
- [ ] Bölüm 0'daki engeller (E1–E5, E8) kapatıldı; E6/E7 için karar verildi
- [ ] Kısıtlı kullanıcı production DB'de oluşturuldu, GRANT'lar uygulandı, WEB'de doğrulandı (1.3)
- [ ] gbak yedeği alındı, geri yükleme provası yapıldı (2.1–2.2); `submissions.db` yedeği alındı
- [ ] Servis production sunucusunda kurulu, `health` → `ok` (`WOLVOX_API_TARGET=prod`)
- [ ] `config/wolvox-default-zeros.json` production şirketinin faturalarıyla karşılaştırıldı (`null-profile`); gerekirse production referanslarından yeniden üretildi
- [ ] Production'da WOLVOX'un kendi kestiği güncel bir faturayla `compare-golden` yapıldı (sayaç, kur, ayarlar production'a özgü)
- [ ] `.env`: `WOLVOX_COUNTER_*`, `WOLVOX_WRITE_USER=ENTEGRASYON`, `WOLVOX_CURRENCY_TRACKING=cari`, `WOLVOX_CASH_NAME` kontrol edildi; `AUTO_INVOICE=false`

**İlk yazım (kontrollü)**
- [ ] Yazma yalnızca bu iş için açıldı (`ALLOW_DIRECT_DB_WRITE=true`, `DRY_RUN=false`, `WOLVOX_WRITE_ALLOWED_DB` = production yolu, production kilidi E2)
- [ ] Önce onay endpoint'i DRY_RUN ile denendi, plan beklenen gibi
- [ ] **Tek fatura** yazıldı; API yanıtında `verification.clean = true`
- [ ] WOLVOX'ta kontrol: listede, açılıyor, cari ekstresi, stok hareketi, (kapalıysa) kasa
- [ ] e-Belge, belirlenen süreçle gönderildi ve GİB tarafında doğru türde oluştu (e-Fatura/e-Arşiv)
- [ ] Sonuç kaynak sisteme yansıdı

**Sonrası**
- [ ] İlk gün/hafta: her fatura manuel onaylı; loglar (`logs\`) ve `audit_log` günlük kontrol
- [ ] Hata oranı ve farklar değerlendirildikten sonra `AUTO_INVOICE` kararı (ayrı onay)
