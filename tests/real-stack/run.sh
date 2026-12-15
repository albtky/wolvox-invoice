#!/usr/bin/env bash
# GERÇEK yığın denemesi: yalıtılmış geçici klasörde gerçek .NET servisi (iki şirket: 001 + 007, sahte WOLVOX adresi) + gerçek PHP sitesi + e2e.js (Playwright).
# Hiçbir gizli değer dosyaya yazılmaz: anahtarlar / şifre her koşuda rastgele üretilir, geçici klasör bitince silinir (KF_KEEP=1: silinmez).
# Gereken: dotnet SDK 8, php 8.1+, node + playwright, python3, poppler (pdftotext / pdfimages). Ayrıntı: README.md
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HERE="$ROOT/tests/real-stack"
WORK="${KF_WORK:-$(mktemp -d "${TMPDIR:-/tmp}/kf-real-XXXXXX")}"
API_PORT="${KF_PORT_API:-5191}"; GW_PORT="${KF_PORT_GATEWAY:-9291}"; WEB_PORT="${KF_PORT_WEB:-8091}"; PHP_PORT="${KF_PORT_PHP:-8081}"; PARTNER_PORT="${KF_PORT_PARTNER:-9391}"

for c in dotnet php node python3 pdftotext pdfimages curl; do
  command -v "$c" >/dev/null || { echo "Gerekli araç yok: $c" >&2; exit 2; }
done

PIDS=()
cleanup() {
  for p in "${PIDS[@]:-}"; do [ -n "$p" ] && kill "$p" 2>/dev/null || true; done
  if [ "${KF_KEEP:-0}" = "1" ]; then echo "Geçici klasör korundu: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

rand() { python3 -c "import secrets,sys;print(secrets.token_hex(int(sys.argv[1])))" "$1"; }
API_KEY="$(rand 16)"; GW_KEY="$(rand 24)"; APP_SECRET="$(rand 24)"
export KF_SALES_KEY="$(rand 24)"   # satış kapısı (MYP) anahtarı; yalnızca bu koşuda geçerli
export KF_PW="Kf-$(rand 8)-Aa1!"   # kullanıcı şifresi (en az 12 karakter); yalnızca bu koşuda geçerli

mkdir -p "$WORK/api" "$WORK/php" "$WORK/out"
if [ "${KF_SINGLE_FILE:-0}" = "1" ]; then
  # Sunucu paketiyle AYNI yayın biçimi (tek dosya + gömülü runtime + sıkıştırma; Linux hedefli): tek dosyaya özgü sorunları (Assembly.Location, gömülü yazı tipi,
  # yerel SQLite kütüphanesi) paketlemeden önce yakalar. Paketin kendisi win-x64'tür (scripts\deploy\publish.ps1); burada yalnızca RID farklıdır.
  echo "== .NET servisi tek dosya (linux-x64, runtime gömülü) yayımlanıyor"
  dotnet publish "$ROOT/src/Wolvox.Invoice.Api" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None \
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$WORK/api/bin" -v quiet -nologo >/dev/null
  API_CMD=("$WORK/api/bin/Wolvox.Invoice.Api")
else
  echo "== .NET servisi yayımlanıyor"
  dotnet publish "$ROOT/src/Wolvox.Invoice.Api" -c Release -o "$WORK/api/bin" -v quiet -nologo >/dev/null
  API_CMD=(dotnet "$WORK/api/bin/Wolvox.Invoice.Api.dll")
fi

# --- API .env: iki şirket, WOLVOX adresleri SAHTE (bağlantı reddedilir), yazma kapalı, PHP geçidi + .NET web arayüzü açık (yalnızca localhost) ---
cat > "$WORK/api/.env" <<EOF
API_KEY=$API_KEY
API_URLS=http://127.0.0.1:$API_PORT
WOLVOX_API_TARGET=test
WOLVOX_TEST_HOST=127.0.0.1
WOLVOX_TEST_PORT=39050
WOLVOX_TEST_USER=deneme
WOLVOX_TEST_PASSWORD=deneme
WOLVOX_TEST_DB=C:\\deneme\\001.FDB
DRY_RUN=true
ALLOW_DIRECT_DB_WRITE=false
COMPANIES=001,007
DEFAULT_COMPANY=001
COMPANY_001_NAME=Prodos Bilisim (deneme)
COMPANY_007_NAME=Yz Robotik (deneme)
COMPANY_007_WOLVOX_API_TARGET=test
COMPANY_007_WOLVOX_TEST_HOST=127.0.0.1
COMPANY_007_WOLVOX_TEST_PORT=39050
COMPANY_007_WOLVOX_TEST_USER=deneme
COMPANY_007_WOLVOX_TEST_PASSWORD=deneme
COMPANY_007_WOLVOX_TEST_DB=C:\\deneme\\007.FDB
PRODUCTION_ADMINS=admin1
WEB_ENABLED=true
WEB_URLS=http://127.0.0.1:$WEB_PORT
WEB_REQUIRE_2FA=false
GATEWAY_ENABLED=true
GATEWAY_URLS=http://127.0.0.1:$GW_PORT
GATEWAY_API_KEY=$GW_KEY
SUBMISSION_DB_PATH=data/submissions.db
WEB_USERS_DB=data/web.db
PARTNER_ENABLED=true
PARTNER_URLS=http://127.0.0.1:$PARTNER_PORT
PARTNER_SALES_KEY_MYP=$KF_SALES_KEY
PARTNER_SALES_COMPANIES=001,007
SALES_ADMINS=admin1
EOF
chmod 600 "$WORK/api/.env"

# --- PHP uygulaması: depodaki kopya + arayüz dosyaları (scripts\php\package.ps1 -Dev karşılığı) ---
APP="$WORK/php/app"
cp -r "$ROOT/php/kolay-fatura" "$APP"
mkdir -p "$APP/templates" "$APP/data"
cp "$ROOT/src/Wolvox.Invoice.Api/wwwroot/index.html" "$ROOT/src/Wolvox.Invoice.Api/wwwroot/login.html" "$ROOT/src/Wolvox.Invoice.Api/wwwroot/qr.html" "$APP/templates/"
for d in css js img; do rm -rf "$APP/public/$d"; cp -r "$ROOT/src/Wolvox.Invoice.Api/wwwroot/$d" "$APP/public/$d"; done
cat > "$APP/.env" <<EOF
GATEWAY_URL=http://127.0.0.1:$GW_PORT
GATEWAY_API_KEY=$GW_KEY
USERS_DB=data/users.db
REQUIRE_2FA=false
REQUIRE_HTTPS=false
ADMIN_USERS=admin1
APP_SECRET=$APP_SECRET
EOF
chmod 600 "$APP/.env"
(cd "$APP" && echo "$KF_PW" | php bin/kf-user.php add admin1 --name "Yonetici" --no-2fa >/dev/null && echo "$KF_PW" | php bin/kf-user.php add user1 --name "Kullanici" --no-2fa >/dev/null)
# .NET web arayüzü aynı kullanıcı tablosunu okur (PHP ile ortak yapı)
mkdir -p "$WORK/api/data"; cp "$APP/data/users.db" "$WORK/api/data/web.db"

echo "== servis başlatılıyor"
(cd "$WORK/api" && exec "${API_CMD[@]}" > "$WORK/api.log" 2>&1) &
PIDS+=($!)
for i in $(seq 1 60); do
  curl -fs -o /dev/null -H "X-Gateway-Key: $GW_KEY" -H "X-Web-User: admin1" "http://127.0.0.1:$GW_PORT/gateway/v1/companies" && break
  sleep 1
  [ "$i" = "60" ] && { echo "Servis açılmadı:"; tail -20 "$WORK/api.log"; exit 1; }
done
# her iki şirketin deposu açılsın (tablolar oluşsun), sonra tohum belgeler
for c in 001 007; do curl -fs -o /dev/null -H "X-Gateway-Key: $GW_KEY" -H "X-Web-User: admin1" -H "X-Company: $c" "http://127.0.0.1:$GW_PORT/gateway/v1/documents?type=quote"; done
python3 "$HERE/seed.py" "$WORK/api"

echo "== PHP sitesi başlatılıyor"
(cd "$APP" && exec php -S "127.0.0.1:$PHP_PORT" -t public > "$WORK/php.log" 2>&1) &
PIDS+=($!)
for i in $(seq 1 30); do curl -fs -o /dev/null "http://127.0.0.1:$PHP_PORT/login.php" && break; sleep 1; done

echo "== e2e"
export KF_PHP="http://127.0.0.1:$PHP_PORT" KF_WEB="http://127.0.0.1:$WEB_PORT" KF_PARTNER="http://127.0.0.1:$PARTNER_PORT" KF_OUT="$WORK/out" KF_API_LOG="$WORK/api.log"
cd "$ROOT" && node "$HERE/e2e.js"
