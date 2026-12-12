# e-İrsaliye modülü

Kolay Fatura menüsünde **İrsaliye** (`#irsaliyeler`) ve **Yeni irsaliye** (`#irsaliye`). Meypa projesindeki irsaliye modülünün .NET karşılığıdır (2026-12-12).

**WOLVOX'a yazmaz; stok ve cari hareketi oluşturmaz.** Cari ve stok kartları WOLVOX'tan salt okunur gelir; irsaliye kayıtları şirket başına `submissions.db` içindedir (tablolar servis açılırken oluşur).

## Neler yapılır

| İş | Not |
|---|---|
| Kesme, düzenleme, iptal, silme | Düzenleme yalnızca EDM'ye yüklenmemiş ve faturaya bağlanmamış irsaliyede. Silme yalnızca iptal edilmiş ya da EDM'de silinmiş kayıtta |
| EDM'ye **taslak** yükleme | `LoadDespatch`; `SendDespatch` / `MarkDespatch` kodda yok. GİB'e gönderim EDM portalından |
| Giden / gelen liste, EDM'den güncelle | Güncelleme salt okunur, en çok 93 gün |
| PDF (EDM), XML, Excel, toplu PDF, taslak yazdırma | XML için satıcı bilgisi (`config/edm-supplier.local.json`) gerekir |
| XML içe aktarma | 1 MB'a kadar DespatchAdvice |
| Faturaya aktarma | Aynı carinin bir ya da birkaç irsaliyesi; miktarlar toplanır, fiyat fatura adımında girilir |
| Sipariş / tekliften irsaliye | Belge ekranındaki "İrsaliye" düğmesi |
| Varsayılan araç ve sürücü | Şirket başına |

## Ayarlar (`.env`)

- Kullanıcı, şifre ve bayraklar fatura ile ortaktır: yükleme için `EDM_SEND_ENABLED=true`, `EDM_DRAFT_ONLY=true` ve `DRY_RUN=false`.
- `EDM_DESPATCH_URL` boşsa `EDM_API_URL` içindeki `EFaturaEDM.svc` → `EIrsaliyeEDM.svc`.
- `EDM_SERIES_DESPATCH` (3 harf / rakam, isteğe bağlı), `EDM_DESPATCH_SENDER_ALIAS` (isteğe bağlı).
- İkinci şirkette son iki anahtar `COMPANY_<kod>_` önekiyle yazılır (001'den miras alınmaz).

Modül, Ayarlar → Modül Ayarları'ndan kapatılabilir (kapalıyken uçlar 423 döner). Fatura modülü kapalıysa "Faturaya aktar" gizlenir.

## Doğrulanmayanlar (canlıda ilk kullanımda bakılacak)

- **UBL alan yapısı gönderilmiş bir referans XML ile karşılaştırılmadı.** İlk EDM taslağı küçük bir irsaliyeyle birlikte incelenmeli.
- Bu kurulumun EDM hesabıyla `EIrsaliyeEDM.svc` bağlantısı denenmedi.
- Faturaya aktarınca fatura UBL'ine irsaliye referansı (`DespatchDocumentReference`) eklenmez; irsaliye numarası ve tarihi fatura notuna yazılır.

## Test

- `DespatchTests` (kurallar, UBL, sahte EDM ile servis).
- `tests/ui-harness/despatch-smoke.js` (21 denetim; gerçek arayüz + gerçek uçlar, sahte cari / stok / EDM).
