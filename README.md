# WOLVOX 9 Claude Skill Paketi

Bu paket, Claude Code ile AKINSOFT WOLVOX 9 fatura entegrasyonu geliştirirken kullanılmak üzere hazırlanmıştır.

## Kurulum

Bu ZIP içeriğini projenizin kök dizinine çıkarın.

Beklenen yapı:

```text
proje/
├── CLAUDE.md
├── .env.example
├── .gitignore
├── README.md
├── .claude/
│   └── skills/
│       └── wolvox-invoice-automation/
│           └── SKILL.md
├── docs/
├── scripts/
└── src/
```

## Claude Code'a ilk komut

```text
WOLVOX entegrasyonuna başla. CLAUDE.md ve ilgili WOLVOX skill dosyasını oku. Önce discovery aşamasını tamamla ve production veritabanına hiçbir yazma işlemi yapma.
```

## Not

`.env.example` dosyasını `.env` olarak kopyalayabilir, fakat gerçek şifre/API key/token değerlerini Git'e göndermemelisiniz.

## Entegrasyon servisi (.NET 8)

Durum: **doğrulama fazı.** Servis faturayı doğrular, WOLVOX'ta cari ve stok eşleştirir, tutarları yeniden hesaplar ve `APPROVAL_REQUIRED` durumunda bırakır. **WOLVOX'a yazma kodu yok.** WOLVOX erişimi yalnızca READ ONLY transaction ile yapılıyor.

```text
src/
├── Wolvox.Invoice.Core/              WOLVOX'tan bağımsız çekirdek
│   ├── Invoice/                      normalize model, durum makinesi, hata kodları, decimal tutar hesabı
│   ├── Validation/                   yapısal doğrulama, VKN/TCKN kontrol hanesi
│   ├── Customer/  Stock/             eşleştirme kuralları (VKN → TCKN → kod; stok yalnız stock_code)
│   ├── Idempotency/                  SQLite: external_id rezervasyonu + audit log
│   ├── Processing/                   akış: RECEIVED → … → APPROVAL_REQUIRED
│   └── Config/                       .env okuma, AUTO_INVOICE / DRY_RUN / ALLOW_DIRECT_DB_WRITE
├── Wolvox.Invoice.Adapters.Wolvox/   Firebird (FirebirdClient 10.x, WIN1254) salt okunur CARI/STOK aramaları
├── Wolvox.Invoice.Api/               HTTP API v1 (docs/api.md)
└── Wolvox.Invoice.Cli/               check-connection, process
tests/Wolvox.Invoice.Tests/           xUnit
scripts/discovery, scripts/diff       salt okunur şema keşfi ve DB diff araçları (PowerShell + isql)
docs/                                 keşif raporları, fatura yazma modeli
```

```bash
dotnet test WolvoxInvoice.sln
```

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- check-connection --target test
```

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- process docs/examples/invoice-test-cari.json --target test
```

```bash
dotnet run --project src/Wolvox.Invoice.Cli -- compare-golden docs/examples/golden-16028.json --golden 16028 --target test
```

`--target test` → `.env` içindeki `WOLVOX_TEST_*` (WEB test şirketi); `--target prod` → `WOLVOX_*`.

`plan` ve `compare-golden` yazma planını yalnızca üretir (DRY_RUN). WOLVOX'a yazan tek CLI komutu `write-test`: yalnızca WEB test DB'sine, `.env` izinleri + `--confirm` ile.

**Sunucuya kurulum (Windows servisi):** [docs/deployment-windows-service.md](docs/deployment-windows-service.md). Paket: `scripts\deploy\publish.ps1`; sunucuda `install-service.ps1` / `update-service.ps1` / `uninstall-service.ps1`.
`show-invoice <id>` bir faturanın dolu alanlarını gösterir. `golden-request <id>` WOLVOX'ta kesilmiş bir faturadan eşdeğer istek dosyası üretir (`docs/diff/golden-<id>.json`, git dışı — gerçek cari verisi içerebilir). `docs/examples/` altındakiler yalnızca TEST_CARI verisi içerir.
