# MilaERP (Kolay Fatura) — tanıtım ekran görüntüleri

> **Görüntüler tek dosyada:** [`mila-ekran-goruntuleri-20261215.zip`](mila-ekran-goruntuleri-20261215.zip) (30 MB, 93 PNG + bu açıklamanın bir kopyası).
> Zip'i açınca aşağıda anlatılan `acik-masaustu/`, `koyu-masaustu/`, `acik-mobil/` klasörleri çıkar.
> Doğrudan indirme: `https://github.com/albtky/wolvox-invoice/raw/tanitim-ekran-goruntuleri/docs/tanitim-ekran-goruntuleri/mila-ekran-goruntuleri-20261215.zip`
> (depo özel olduğundan indirmek için GitHub'da giriş yapmış ve depoya erişimi olan bir hesap gerekir).

Tanıtım sayfasında kullanılmak üzere, uygulamanın **güncel halindeki her sayfanın** ekran görüntüleri.
Üç set, her sette aynı 31 sayfa (adlar aynı, yalnızca klasör farklı):

| Klasör | Tema / cihaz | Boyut (piksel) |
|---|---|---|
| `acik-masaustu/` | Mila teması, **açık** mod, masaüstü | 2880 genişlik (1440 CSS px × 2), yükseklik sayfaya göre 2200–3700 |
| `koyu-masaustu/` | Mila teması, **koyu** mod, masaüstü | aynı |
| `acik-mobil/` | Mila teması, açık mod, **telefon** (390 CSS px × 2 = 780 genişlik) | yükseklik sayfaya göre |

Biçim PNG, 2 kat çözünürlük (retina). Web için küçültüp WebP/JPEG'e çevirmek serbest.

## Kaynak

- Kod: `Prodos-Bilisim/wolvox-invoice`, dal `main`, commit `c174da4` (15 Aralık 2026; "Taslak listesi: Sil öncesi onay").
- Ekran görüntüleri 15 Aralık 2026'da, yalnızca bu bilgisayarda çalışan **yalıtılmış bir demo kopyasından** alındı: örnek (kurgusal) WOLVOX veritabanı, gerçek WOLVOX / EDM / GİB bağlantısı yok.
- **Tüm firma, kişi, adres, VKN/TCKN, IBAN ve tutarlar kurgusaldır.** Gerçek müşteri verisi yoktur.
- Ürünün görünen adı arayüzde **MilaERP**'tir ("Kolay Fatura" iç ad / eski ad).

## Sayfa listesi

Her satır bir dosya adıdır (üç klasörde de aynı ad).

| Dosya | Sayfa | Not |
|---|---|---|
| `01-giris.png` | Giriş ekranı | |
| `02-giris-qr.png` | Telefonla QR okutarak giriş | |
| `03-fatura-cari-secimi.png` | Yeni fatura · 1. adım: cari seçimi | Cari araması sonuçla birlikte |
| `04-fatura-urunler.png` | Yeni fatura · 2. adım: ürünler | 3 kalem, fiyat/adet girilmiş, sağda fatura özeti |
| `05-fatura-bilgiler.png` | Yeni fatura · 3. adım: fatura bilgileri, önizleme ve "Faturayı kes" | |
| `10-fiyat-gor.png` | Fiyat gör (barkodla stok fiyatı, KDV hariç/dahil, döviz) | |
| `11-hizli-satis.png` | Hızlı Satış (POS) | Sepette 3 ürün |
| `12-cari-ekle.png` | Cari ekle | Örnek bilgilerle doldurulmuş, **kaydedilmedi** |
| `13-cari-listesi.png` | Cari listesi (filtreler: VKN durumu, eksik bilgi) | |
| `14-stok-ekle.png` | Stok ekle | Doldurulmuş, **kaydedilmedi** |
| `15-stok-listesi.png` | Stok listesi | |
| `16-teklifler.png` | Teklifler listesi (durum filtreleri, yazdır / PDF) | |
| `17-teklif-detay.png` | Teklif ayrıntısı (kalemler, toplam, siparişe çevir / faturaya aktar) | |
| `18-teklif-yeni.png` | Yeni teklif formu | |
| `19-siparisler.png` | Siparişler | |
| `20-uretim-atolye.png` | Üretim · Atölye iş emirleri listesi | Taslak / onaylı / üretimde / tamamlandı |
| `21-uretim-is-emri.png` | Atölye iş emri ayrıntısı (operasyon rotası, sağlam / fire, barkodlu saha girişi) | |
| `22-faturalar.png` | Faturalar listesi (Kolay Fatura'dan kesilenler) | |
| `23-faturalar-wolvox.png` | Faturalar · "WOLVOX'taki faturalar" görünümü | |
| `24-faturalar-taslak.png` | Faturalar · Taslak görünümü | |
| `25-gelen-faturalar.png` | Gelen Faturalar (EDM gelen kutusu, "Alışa işle") | **Benzetim** (aşağıya bak) |
| `26-periyodik.png` | Periyodik faturalar (bakım, hosting, VDS planları, hatırlatma) | |
| `27-tahsilat.png` | Tahsilat / Tediye | |
| `28-banka.png` | Banka hareketleri (Excel içe aktarma, cariye eşleme) | |
| `29-sayim.png` | Stok sayımı | |
| `30-rapor.png` | Rapor (giden / gelen, KDV dökümü, Zirve Excel) | |
| `31-uzaktan-destek.png` | Uzaktan Destek (destek panelinden gelen taslak faturalar) | **Benzetim** (aşağıya bak) |
| `32-ayarlar-hesap.png` | Ayarlar · Hesap ve yönetim (görünüm / tema seçimi, güvenlik) | |
| `33-ayarlar-musavir.png` | Ayarlar · Mali müşavir | |
| `34-ayarlar-sirket.png` | Ayarlar · Şirket bilgileri (belge çıktısı, logo, IBAN, koşullar) | |
| `35-ayarlar-moduller.png` | Ayarlar · Modül Ayarları (modülleri aç/kapat) | |

## Bilmen gerekenler

- **Benzetim (25 ve 31):** demo ortamında EDM ve destek paneli bağlantısı olmadığından bu iki ekran, ekranın okuduğu alanlarla birebir aynı biçimde **kurgusal verili sahte sunucu yanıtıyla** çizdirildi. Tasarım ve düzen gerçektir; içerik kurgudur.
- **Yapay zekâ ayarı:** demoda yapay zekâ anahtarı olmadığından "Mesajdan doldur" kutusu pasif görünür; "Yapay zekâ ayarlı değil" uyarı satırı görüntüden temizlendi.
- **Diğer ekranlar** gerçek uygulamanın gerçek sunucusundan, örnek veritabanı üzerinden alındı.
- **Pakete bilerek konmayanlar:**
  - *Ayarlar → Şirket ve bağlantılar:* veritabanı yolu / bağlantı bilgisi gösterdiği için.
  - *e-İrsaliye modülü:* `main` dalında henüz yok (yalnızca kişisel çatalda, birleşmedi).
  - *Portal:* menüdeki bağlantı harici EDM portalını açar, uygulama sayfası değil.
- Menüdeki **Uzaktan Destek** girişi, destek paneli bağlantısı kurulu şirketlerde görünür (demoda 25/31 gibi benzetimle açıldı).
- Fatura sihirbazı **3 adımdır** (Cari · Ürünler · Kontrol ve kes); eski "4 adım" ifadesi giriş ekranı metninde kalmıştır.
- Hiçbir fatura gerçekten kesilmedi; formlar doldurulup kaydedilmeden görüntülendi.
