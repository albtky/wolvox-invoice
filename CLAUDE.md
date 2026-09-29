# CLAUDE.md

## Proje amacı

Bu proje AKINSOFT WOLVOX 9 ERP ile güvenli ve izlenebilir otomatik/yarı otomatik fatura entegrasyonu geliştirmek için kullanılmaktadır.

WOLVOX ile ilgili tüm görevlerde:

```text
.claude/skills/wolvox-invoice-automation/SKILL.md
```

dosyasını oku ve uygula.

## Çalışma modu

Varsayılan mod:

```text
DISCOVERY
```

İlk aşamada yalnızca read-only analiz yap.

Production üzerinde doğrulanmamış veri değişikliği yapma.

## Ana kurallar

- Bilinmeyen WOLVOX tablo, kolon, API, trigger, generator veya sequence isimlerini uydurma.
- Önce mevcut projeyi ve dosyaları incele.
- Var olan mimariyi gereksiz yere yeniden yazma.
- Resmi AKINSOFT entegrasyon yöntemlerini doğrudan DB yazımına tercih et.
- Direct DB entegrasyonu gerekiyorsa önce şema ve manuel fatura DB diff analizi yap.
- Aynı external_id ile ikinci fatura oluşturma.
- Para hesaplarında float/double kullanma.
- İlk aşamada AUTO_INVOICE=false kullan.
- Production write öncesi backup, rollback ve kullanıcı onayı gereklidir.

## İlk görev

Kullanıcı “WOLVOX entegrasyonuna başla” dediğinde:

1. Repository'yi incele.
2. SKILL.md dosyasını oku.
3. `.env.example` dosyasını incele.
4. WOLVOX bağlantı yöntemini tespit et.
5. `docs/wolvox-discovery.md` oluştur.
6. Yalnızca read-only discovery yap.
7. WOLVOX'un resmi API/SDK/Web Entegrasyon seçeneği olup olmadığını kontrol et.
8. En güvenli entegrasyon yöntemini raporla.
9. Doğrulanmamış INSERT/UPDATE/DELETE kodu yazma.

## Tercih edilen proje yapısı

```text
src/
├── api/
├── adapters/
│   └── wolvox/
├── invoice/
├── customer/
├── stock/
├── validation/
├── database/
├── logging/
└── config/

tests/
scripts/
docs/
```

## İlk discovery raporu

`docs/wolvox-discovery.md` içinde:

```text
WOLVOX Version:
Database Type:
Database Version:
Database Host:
Company:
Period:
Integration API:
Web Integration:
Invoice Module:
E-Invoice Provider:
Customer Structure:
Stock Structure:
Recommended Integration Method:
Production Risk:
Missing Information:
```

başlıklarını kullan.

## Raporlama

Önemli görevlerin sonunda:

```text
Yapılanlar
Tespitler
Test sonucu
Riskler
Sonraki adım
```

şeklinde kısa rapor ver.
