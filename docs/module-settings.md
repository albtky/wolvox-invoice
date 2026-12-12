# Modül Ayarları: modülü aktif / pasif yapma (2026-11-05)

Kolay Fatura → **Ayarlar → Modül Ayarları** (yalnızca yönetici): projedeki tüm modüller listelenir; her biri **aktif / pasif** yapılabilir. Pasif modül **menüden kalkar**, adresi elle yazılsa da **açılmaz** (arayüz) ve sunucu uçlarına **doğrudan istek** de reddedilir (HTTP 423). **Veri hiçbir zaman silinmez**; modül tekrar aktif edilince her şey olduğu gibi geri gelir. Ayar **şirket başına** tutulur (001 ve 007 birbirinden bağımsız). Varsayılan: **hepsi AKTİF** (kayıt yok = aktif), yani mevcut davranış hiçbir şey yapılmadan aynen sürer.

## Modül kaydı (tek kaynak): `Core/Modules/ModuleRegistry.cs`
Menü, Modül Ayarları sayfası, sunucu koruması ve bağımlılık denetimi hep buradan beslenir. Kayıt: anahtar (kalıcı), ad, açıklama, simge, arayüz rotaları, sunucu uç önekleri, yetki (kullanıcı / yönetici), bağımlılıklar, çekirdek mi.

| Anahtar | Ad | Rotalar | Sunucu uçları | Bağımlı olduğu |
|---|---|---|---|---|
| `fatura` | Fatura | `""` (sihirbaz), `#faturalar` | `/preview` `/parse` `/invoices` | — |
| `gelen-faturalar` | Gelen Faturalar | `#gelen-faturalar` | `/incoming` | — |
| `periyodik` | Periyodik Faturalar | `#periyodik` | `/recurring` | fatura |
| `teklifler` | Teklifler | `#teklifler` | `/documents` (tür = teklif) | siparisler |
| `siparisler` | Siparişler | `#siparisler` | `/documents` (tür = sipariş) | fatura |
| `uretim` | Üretim | `#uretim` | `/production` | teklifler, siparisler |
| `cari` | Cari | `#cari-ekle`, `#cari-listesi` | `/customers/list` `/cards/customers` | — |
| `stok` | Stok | `#stok-ekle`, `#stok-listesi` | `/stocks/list` `/cards/stocks` | — |
| `fiyat` | Fiyat Gör | `#fiyat` | `/prices` | — |
| `sayim` | Stok Sayımı | `#sayim`, `#sayim-silinenler` | `/stockcount` | stok |
| `tahsilat` | Tahsilat / Tediye | `#tahsilat` | `/collections` | — |
| `banka` | Banka | `#banka` | `/bank` | — |
| `rapor` | Rapor | `#rapor` | `/reports` | — |
| `uzaktan-destek` | Uzaktan Destek | `#uzaktan-destek` | `/uzd` | fatura |
| `irsaliye` | e-İrsaliye | `#irsaliye`, `#irsaliyeler` | `/despatches` | — |
| `ayarlar` | Ayarlar *(çekirdek)* | `#ayarlar` | `/settings` | — |
| `modul-ayarlari` | Modül Ayarları *(çekirdek, yalnızca yönetici)* | — | `/settings/modules` | — |

- **Çekirdek modüller** (Ayarlar, Modül Ayarları) pasife alınamaz: **Modül Ayarları kendini kapatamaz** (sayfa kilitlenmesin).
- **Bağımlılık** = modülün olağan akışında doğrudan kullandığı başka modül (Teklif → Sipariş → Fatura; Üretim teklif + sipariş belgelerini kullanır; Sayım stok kartı düzenleme uçlarını kullanır). **Ana modül, ona bağlı bir modül AKTİFKEN pasife alınamaz** (sunucu `MODULE_DEPENDENCY` ile reddeder); arayüz bunu kolaylaştırır: ana modülü kapatınca ona bağlı aktif modüller **birlikte pasife işaretlenir** (satır notu + onay penceresinde liste), bağımlı modülü açınca gerekli ana modüller **birlikte açılır**. Hepsi tek istekte, ya hep ya hiç gönderilir.
- **Ortak uçlar** hiçbir modüle bağlı değildir ve modül kapansa da çalışır: `/me` `/config` `/csrf` `/login` `/logout` `/companies` `/customers` `/stocks` `/rate` `/stockcount/depots` `/settings` (cari / stok **arama** gibi başka modüllerin kullandığı ortak aramalar).
- **`/documents/price`** (belge satır fiyatı) `/documents` altındadır ve **belge türüne** bağlıdır; `/prices/lookup` yalnızca Fiyat Gör'ündür. Böylece Fiyat Gör pasifken de teklif / sipariş fiyatı gelir. Tür verilmezse 400 (koruma atlanamaz).

## Veri modeli ve "migration"
Şirket başına SQLite (`submissions.db` / `submissions-<kod>.db`): `module_settings(module_key PK, is_active, updated_at, updated_by)` — istenen `ModuleSettings { sirketId, moduleKey, isActive, updatedAt, updatedBy }` biçimi; **şirket = dosyanın kendisi** (ayrı `sirketId` sütunu gerekmez, iki şirket aynı dosyayı paylaşamaz).
- **Seed / migration yok:** tablo servis açılırken `CREATE TABLE IF NOT EXISTS` ile oluşur (mevcut hiçbir veriye dokunmaz); **satır yoksa aktif** sayılır, yani eski veriler hiçbir işlem yapılmadan "hepsi aktif" olur. Aynı durum yeniden kaydedilirse satır yazılmaz. Eski sürüme dönülürse tablo yok sayılır.
- **Önbellek:** durum bellekte tutulur, her yazımda geçersiz kılınır; sunucu her istekte veritabanına gitmez. Arayüz durumu açılışta **bir kez** `/me` ile alır (`state.me.modules`), Modül Ayarları kaydedilince sunucunun döndürdüğü yeni liste ile değiştirilir (**sayfa yenilenmeden menü güncellenir**).

## Erişim güvenliği
- **Sunucu (asıl koruma):** `ModuleGuard` uç filtresi hem web `auth` grubunda hem PHP geçidinde çalışır; pasif modülün ucuna istek **423** + `error_code: MODULE_INACTIVE` + Türkçe iletiyle döner: "Bu modül şu anda aktif değil: Banka. Yöneticinizden Ayarlar → Modül Ayarları sayfasından açmasını isteyin." **403 DEĞİL 423:** PHP geçidin 401/403/3xx'ini "yapılandırma hatası" sayar. Okuma da yazma da kapalıdır (`POST /bank/import` dahil).
- **Arayüz:** `route()` her gezinmede modülü denetler → pasifse **"Bu modül şu anda aktif değil"** paneli (veriler silinmedi uyarısı, "başka sayfaya git" ve Ayarlar bağlantıları); ana sayfa (Fatura) pasifse açılış **ilk aktif modüle yönlenir**. Menü bağlantıları ve kısayollar `data-module` ile gizlenir (`.module-off`; `hidden` özniteliğine dokunulmaz): sihirbazdaki "Yeni cari / stok kartı ekle", periyodik hatırlatma bandı, Gelen Faturalar'daki "Cari ekle ile aç / Yeni stok kartı aç", kart sayfalarındaki "Faturaya dön / Sayıma devam". Başka bir yönetici modülü bu oturum açıkken kapatırsa ilk **423** yanıtı menüyü günceller ve açık sayfayı açıklama paneline çevirir.
- **Yetki:** Modül Ayarları yalnızca **yönetici** (PHP `ADMIN_USERS` / `users.is_admin`) + **şifre yeniden girişi** (Mali müşavir / Şirket bilgileri ile aynı kural); yanlış şifre kilit sayacına işler; yönetici olmayana PHP 403 döner, sekme görünmez. Her değişiklik işlem kaydına düşer (`module_settings`, "banka=kapalı"). .NET web arayüzünde Ayarlar yönetimi yoktur: durum PHP sitesinden değişir, .NET arayüzü **aynı şirket deposunu** okur.

## Arayüz (Ayarlar → Modül Ayarları)
Her modül için simge, ad, kısa açıklama, "Gerektirir: …" / "Her zaman açık" / "Yalnızca yönetici" rozetleri, son değişiklik (kim, ne zaman) ve **aktif / pasif anahtarı**. Anahtarlar toplu değişir; "N değişiklik kaydedilmeyi bekliyor", "Değişiklikleri geri al" ve **Kaydet** (yönetici şifresiyle). **Pasife alma onay ister** (sayfa içi pencere; `confirm()` gömülü tarayıcılarda görünmez): "Bu modül pasife alınırsa menüden kaldırılır ve erişilemez olur. Mevcut verileriniz silinmez." + etkilenen modüllerin listesi. Aktif etme onay istemez. Kayıttan sonra "Modül ayarları kaydedildi. Menü güncellendi."

## Yeni modül eklemek (kontrol listesi)
1. `ModuleRegistry.All`'a **tek satır** (anahtar küçük harf / tire, ad, açıklama, simge adı (`index.html` sembolü `#i-<simge>`), rotalar, uç önekleri, bağımlılıklar). Kayıtsız modül zaten aktiftir.
2. `index.html`: menü bağlantısına `data-module="<anahtar>"`; modülün sayfaya gömülü kısayolları varsa onlara da.
3. `app.js` `VIEWS`'a rota (`ModuleTests.Menu_baglantilari_ve_arayuz_rotalari_modul_kaydiyla_tutarli` rota ↔ kayıt tutarlılığını denetler).
4. Başka bir modülün kullandığı ortak uç ise `ModuleRegistry.SharedPaths`'e ekleyin (ya da türe duyarlı ayrı uç açın, `/documents/price` gibi).
5. Servis yeni ise **hem `WebSetup.cs` hem `CompanyRuntime.cs`'e** kaydedin; `bash tests/real-stack/run.sh` ile gerçek yığında deneyin.

## Varsayımlar (kullanıcıya açık)
1. "Modül" = sol menüdeki sayfalar + Ayarlar'daki çekirdek sayfalar (kodu taramayla bulunan 13 kapatılabilir + 2 çekirdek). Cari ve Stok **ekle + liste** tek modül, Sayım "silinenler" alt sayfasıyla birlikte tek modüldür.
2. Bağımlılık grafiği (yukarıdaki tablo) benim çıkarımımdır: değiştirmek tek satırdır (`DependsOn`). Özellikle Teklifler → Siparişler (siparişe çevirme) ve Siparişler → Fatura (faturaya aktarma) bağları olağan akıştandır.
3. Ana modül kapatılırken seçenek olarak "bağlıları birlikte pasife al" uygulandı (yalnızca uyarı vermek yerine); onay penceresi hepsini listeler, sunucu aynı kuralı yeniden denetler.
4. Pasif modülün **verisi ve arka plan işleri** (ör. zamanı gelen periyodik fatura hatırlatması) yalnızca erişimi kapatır; Periyodik pasifken hatırlatma sayacı sorgulanmaz.
5. "Dashboard widget / hızlı eylem" olarak projede yalnızca sihirbazdaki kısayollar ve hatırlatma bandı vardı; hepsi modüle bağlandı.
6. Modül durumu şirket başına olduğundan, üstteki şirket seçici ile şirket değişince menü o şirketin durumuna göre yeniden kurulur (sayfa yenilenir).

## Test
- `ModuleTests.cs` (46 test): kayıt tutarlılığı, yol ↔ modül eşleşmesi, varsayılan aktif, kalıcılık (yeniden açılışta, **veri korunur**), bağımlılık kuralları, çekirdek koruma, önbellek, iki şirket yalıtımı, belge türüne duyarlı koruma, gerçek sunucuda 423 (`/web/api` + `/gateway/v1`), menü ↔ rota ↔ kayıt tutarlılığı (index.html / app.js taranır).
- `tests/ui-harness/documents-modules-smoke.js`: menünün anında güncellenmesi (sayfa yenilenmeden), açıklama paneli, API 423, bağımlılık zinciri + onay, geri al, yeniden aktifte veri, başka oturumdaki değişiklik, ana sayfa yönlendirmesi, yönetici olmayan kullanıcı.
- `tests/real-stack`: gerçek PHP + gerçek geçit + iki şirket (şirket başına yalıtım, PHP'de 423 aktarımı, yönetici + şifre, kalıcılık).
