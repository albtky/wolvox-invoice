// Teklif / Sipariş çıktısı (Yazdır + PDF İndir), satır iskontosu, Şirket bilgileri ve Modül Ayarları uçtan uca denemesi:
// gerçek arayüz + gerçek DocumentService / DocumentPdfService (PDF şablonu) / CompanyProfileService / ModuleService (+ModuleGuard) — yalnızca WOLVOX sahte (bkz. README.md).
// Çalıştırma: UiHarness'i TAZE başlatın (bellek içi veri), sonra: node tests/ui-harness/documents-modules-smoke.js
// Ortam: KF_BASE (varsayılan http://127.0.0.1:8777), KF_SHOTS (ekran görüntüleri / PDF'ler). PDF denetimi için poppler araçları (pdftotext, pdfimages, pdftoppm) gerekir.
const { chromium } = require("playwright");
const { execFileSync } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");
const crypto = require("crypto");

const BASE = process.env.KF_BASE || "http://127.0.0.1:8777";
const SHOTS = process.env.KF_SHOTS || path.join(os.tmpdir(), "kf-ui-shots");
fs.mkdirSync(SHOTS, { recursive: true });

const results = [];
let failures = 0;
const ok = (name, cond, extra = "") => { results.push((cond ? "✔ " : "✘ ") + name + (cond || !extra ? "" : "  → " + extra)); if (!cond) failures++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const hex32 = () => crypto.randomBytes(16).toString("hex");

const pdfText = (file) => execFileSync("pdftotext", ["-layout", file, "-"], { encoding: "utf8" });
const pdfImages = (file) => execFileSync("pdfimages", ["-list", file], { encoding: "utf8" }).split("\n").filter((l) => /^\s*\d+\s+\d+\s+image/.test(l)).length;
const pdfPages = (file) => Number((/Pages:\s+(\d+)/.exec(execFileSync("pdfinfo", [file], { encoding: "utf8" })) || [])[1] || 0);
const pdfHash = (file) => {   // görünüm karşılaştırması: her sayfayı rasterle, baytları özetle
  const base = path.join(os.tmpdir(), "kf-cmp-" + crypto.randomBytes(4).toString("hex"));
  execFileSync("pdftoppm", ["-r", "50", "-png", file, base]);
  const hs = fs.readdirSync(os.tmpdir()).filter((f) => f.startsWith(path.basename(base) + "-")).sort()
    .map((f) => { const p = path.join(os.tmpdir(), f); const h = crypto.createHash("md5").update(fs.readFileSync(p)).digest("hex"); fs.unlinkSync(p); return h; });
  return hs.join(",");
};

async function boot(browser, user = "admin", hash = "", width = 1280, height = 900) {
  const ctx = await browser.newContext({ viewport: { width, height }, acceptDownloads: true, extraHTTPHeaders: { "X-Test-User": user } });
  // "Yazdır": gizli çerçevenin print() çağrısı izlenir (başsız tarayıcıda gerçek yazdırma penceresi açılamaz); çerçevedeki PDF baytları kaydedilir
  await ctx.addInitScript(() => {
    window.__prints = [];
    const d = Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype, "contentWindow");
    Object.defineProperty(HTMLIFrameElement.prototype, "contentWindow", {
      get() {
        const w = d.get.call(this);
        if (!w || !this.classList || !this.classList.contains("print-frame")) return w;
        const frame = this;
        return new Proxy(w, {
          get(t, k) {
            if (k === "print") return () => {
              const rec = { src: frame.src, b64: null };
              window.__prints.push(rec);
              fetch(frame.src).then((r) => r.arrayBuffer()).then((buf) => { let s = ""; const u = new Uint8Array(buf); for (let i = 0; i < u.length; i++) s += String.fromCharCode(u[i]); rec.b64 = btoa(s); });
            };
            const v = t[k];
            return typeof v === "function" ? v.bind(t) : v;
          },
        });
      },
    });
  });
  const page = await ctx.newPage();
  const errors = [];
  page.on("pageerror", (e) => errors.push("pageerror: " + e.message));
  page.on("console", (m) => { if (m.type() === "error" && !/status of 423|status of 404|status of 500/.test(m.text())) errors.push("console: " + m.text()); });
  page.on("dialog", (d) => { errors.push("dialog: " + d.message()); d.dismiss(); });
  await page.goto(BASE + "/" + hash);
  await page.waitForSelector("#app:not([hidden])", { timeout: 15000 });
  return { ctx, page, errors };
}

async function api(page, method, p, data) {
  const r = await page.request.fetch(BASE + "/web/api" + p, { method, data, headers: { "Content-Type": "application/json" } });
  return { status: r.status(), json: await r.json().catch(() => ({})) };
}

const visible = (page, sel) => page.locator(sel).first().isVisible();
async function goHash(page, hash) { await page.evaluate((h) => { location.hash = h; }, hash); await sleep(250); }
async function waitText(page, sel, text, ms = 8000) {
  try { await page.waitForFunction(([s, t]) => (document.querySelector(s)?.textContent || "").includes(t), [sel, text], { timeout: ms }); return true; }
  catch { return false; }
}

async function download(page, click) {
  const [dl] = await Promise.all([page.waitForEvent("download", { timeout: 15000 }), click()]);
  const file = path.join(SHOTS, dl.suggestedFilename());
  await dl.saveAs(file);
  return { name: dl.suggestedFilename(), file };
}

async function newDoc(page, type, customerQ, stockQ, qty, discount) {
  await goHash(page, type === "order" ? "#siparisler" : "#teklifler");
  await page.click("#dc-new");
  await page.fill("#de-customer-q", customerQ);
  await page.locator("#de-customer-results .result").first().click();
  await page.fill("#de-stock-q", stockQ);
  await page.locator("#de-stock-results .result").first().click();
  const line = page.locator(".dc-line").first();
  await page.waitForFunction(() => !!document.querySelector(".dc-line .dc-num"));
  await line.locator("label", { hasText: "Adet" }).locator("input").fill(String(qty));
  if (discount) await line.locator("label", { hasText: "İskonto" }).locator("input").fill(String(discount));
}

(async () => {
  const browser = await chromium.launch();

  // ================== A) TEKLİF: iskonto, toplamlar, kaydet, Yazdır / PDF İndir ==================
  {
    const { ctx, page, errors } = await boot(browser, "admin", "#teklifler");
    ok("menü: Teklifler açık (data-module=teklifler)", await visible(page, "#nav-quotes"));

    await newDoc(page, "quote", "ACME", "Mamul", 3, 10);
    const price = await page.locator(".dc-line label", { hasText: "Birim fiyat" }).locator("input").inputValue();
    ok("satır fiyatı belge ucundan (Fiyat Gör'den bağımsız) otomatik geldi", price === "100", price);
    const tot = await page.locator("#de-totals").innerText();
    ok("toplamlar iskontolu: ara toplam 300,00 · iskonto −30,00 · matrah 270,00 · KDV 54,00 · genel 324,00",
      /300,00 ₺/.test(tot) && /−30,00 ₺/.test(tot) && /270,00 ₺/.test(tot) && /54,00 ₺/.test(tot) && /324,00 ₺/.test(tot), tot.replace(/\s+/g, " "));
    ok("yeni belgede Yazdır / PDF İndir gizli (henüz kayıt yok)", !(await visible(page, "#de-print")) && !(await visible(page, "#de-pdf")));
    await page.fill("#de-note", "Teslim: stoktan. Ödeme: peşin.");
    await page.click("#de-save");
    ok("kaydedildi", await waitText(page, "#de-msg", "kaydedildi"));
    ok("kayıttan sonra Yazdır ve PDF İndir görünür", (await visible(page, "#de-print")) && (await visible(page, "#de-pdf")));
    const quoteNo = (await page.locator("#de-title").innerText()).trim();

    // PDF İndir
    const dl = await download(page, () => page.click("#de-pdf"));
    ok("PDF dosya adı Teklif_<No>_<Müşteri>.pdf", /^Teklif_.+_ACME_LTD\.pdf$/.test(dl.name) && dl.name.includes(quoteNo.replace(/[^A-Za-z0-9-]/g, "")), dl.name);
    const head = fs.readFileSync(dl.file).subarray(0, 5).toString();
    ok("indirilen dosya gerçek PDF", head === "%PDF-");
    const txt = pdfText(dl.file);
    ok("PDF: başlık TEKLİF, şirket unvanı, cari ve iletişim bilgisi", /TEKLİF/.test(txt) && /Prodos Bilişim/.test(txt) && /ACME LTD/.test(txt) && /0262 000 00 00/.test(txt), txt.slice(0, 400));
    ok("PDF: tutarlar Türkçe biçimde (324,00 · 270,00) ve ₺", /324,00/.test(txt) && /270,00/.test(txt) && /₺/.test(txt));
    ok("PDF: yazıyla tutar", /Yalnız Üç Yüz Yirmi Dört Türk Lirasıdır\./.test(txt.replace(/\s+/g, " ")), txt.replace(/\s+/g, " ").slice(-300));
    ok("PDF: Türkçe karakterler bozulmadı (ı ş ğ ü ö ç İ)", /Bilişim/.test(txt) && /KOCAELİ|Kocaeli/.test(txt) && !/�/.test(txt));
    ok("PDF: belge notu yazıldı", /Teslim: stoktan\. Ödeme: peşin\./.test(txt.replace(/\s+/g, " ")));

    // Yazdır: aynı PDF gizli çerçevede yazdırılır
    await page.click("#de-print");
    await page.waitForFunction(() => window.__prints.length === 1 && window.__prints[0].b64, null, { timeout: 15000 });
    const printed = await page.evaluate(() => window.__prints[0]);
    ok("Yazdır: blob PDF çerçevede yazdırma penceresine gönderildi", printed.src.startsWith("blob:"));
    const pfile = path.join(SHOTS, "yazdirilan.pdf");
    fs.writeFileSync(pfile, Buffer.from(printed.b64, "base64"));
    ok("Yazdır ve PDF İndir AYNI görünüm (metin ve sayfa görüntüsü birebir)", pdfText(pfile) === txt && pdfHash(pfile) === pdfHash(dl.file), "metin: " + (pdfText(pfile) === txt));
    await sleep(300);
    ok("düğmeler çıktıdan sonra yeniden açıldı", !(await page.locator("#de-print").isDisabled()) && !(await page.locator("#de-pdf").isDisabled()));

    // bekleyen değişiklikle yazdır → önce kaydedilir
    await page.locator(".dc-line label", { hasText: "Adet" }).locator("input").fill("4");
    const dl2 = await download(page, () => page.click("#de-pdf"));
    const txt2 = pdfText(dl2.file);
    ok("bekleyen değişiklik çıktıdan önce kaydedildi (4 adet → 432,00)", /432,00/.test(txt2), txt2.slice(0, 300));

    // liste: her satırda Yazdır ve PDF İndir
    await page.click("#de-back");
    await page.waitForSelector("#dc-list .ct-sess");
    const row = page.locator("#dc-list .ct-sess").first();
    ok("liste satırında Yazdır ve PDF İndir simge düğmeleri", (await row.locator("button[title='Yazdır']").count()) === 1 && (await row.locator("button[title='PDF indir']").count()) === 1);
    const dl3 = await download(page, () => row.locator("button[title='PDF indir']").click());
    ok("liste satırından indirilen PDF aynı belge", /^Teklif_/.test(dl3.name) && /432,00/.test(pdfText(dl3.file)));
    await row.locator("button[title='Yazdır']").click();
    await page.waitForFunction(() => window.__prints.length === 2, null, { timeout: 15000 });
    ok("liste satırından Yazdır çalışır", true);

    // hata mesajları (Türkçe, ham değer yok)
    await page.route("**/documents/*/pdf", (route) => route.continue({ url: route.request().url().replace(/documents\/[0-9a-f]{32}\/pdf/, "documents/" + "0".repeat(32) + "/pdf") }));
    await row.locator("button[title='PDF indir']").click();
    ok("kayıt bulunamadı → Türkçe hata", await waitText(page, "#dc-msg", "bulunamadı (silinmiş olabilir)"));
    await page.unroute("**/documents/*/pdf");
    await page.route("**/documents/*/pdf", (route) => route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error_code: "PDF_FAILED", errors: ["PDF oluşturulamadı. Lütfen tekrar deneyin; sorun sürerse yöneticinize bildirin."] }) }));
    await row.locator("button[title='PDF indir']").click();
    ok("PDF üretilemedi → Türkçe hata", await waitText(page, "#dc-msg", "PDF oluşturulamadı"));
    await page.unroute("**/documents/*/pdf");

    await page.screenshot({ path: path.join(SHOTS, "teklif-liste.png") });
    ok("A) sayfa hatası / konsol hatası / alert yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ================== B) SİPARİŞ: teslim tarihi, çok sayfalı çıktı ==================
  {
    const { ctx, page, errors } = await boot(browser, "admin", "#siparisler");
    await page.click("#dc-new");
    ok("siparişte 'Teslim tarihi' alanı var", (await visible(page, "#de-valid")) && (await page.locator("#de-valid-lbl").innerText()) === "Teslim tarihi");
    await goHash(page, "#teklifler"); await page.click("#dc-new");
    ok("teklifte alan 'Geçerlilik tarihi'", (await page.locator("#de-valid-lbl").innerText()) === "Geçerlilik tarihi");

    await newDoc(page, "order", "TEDAR", "Ham madde 1", 2, 0);
    const d = new Date(); d.setDate(d.getDate() + 10);
    const deliver = d.toISOString().slice(0, 10);
    await page.fill("#de-valid", deliver);
    await page.click("#de-save");
    ok("sipariş kaydedildi", await waitText(page, "#de-msg", "kaydedildi"));
    const dl = await download(page, () => page.click("#de-pdf"));
    const txt = pdfText(dl.file);
    ok("sipariş PDF: dosya adı Siparis_…, başlık SİPARİŞ, teslim tarihi", /^Siparis_.+_TEDARIKCI_A_S\.pdf$/.test(dl.name) && /SİPARİŞ/.test(txt) && /Teslim/i.test(txt), dl.name);
    ok("sipariş PDF: teklife özgü bölüm (geçerlilik şartları) yok", !/Teklif Geçerlilik/i.test(txt));
    await page.click("#de-back");

    // çok sayfalı: API ile 70 satırlı sipariş (uzun açıklamalar, farklı KDV, kısmen iskontolu)
    const lines = Array.from({ length: 70 }, (_, i) => ({
      stock_code: i % 2 ? "HAM1" : "MAMUL1", description: `SATIR${i + 1} ` + (i % 7 === 0 ? "çok uzun açıklama metni ".repeat(9) : "kısa"), quantity: 1 + (i % 3), price: 10 + i,
      price_includes_vat: i % 5 === 0, vat_rate: [1, 10, 20][i % 3], discount_rate: i % 4 === 0 ? 5 : 0 }));
    const saved = await api(page, "POST", "/documents", { id: hex32(), type: "order", customer_code: "PBE1", date: new Date().toISOString().slice(0, 10), price_currency: "TRY", lines });
    ok("70 satırlı sipariş kaydedildi", !saved.json.error_code, JSON.stringify(saved.json).slice(0, 200));
    await goHash(page, "#teklifler"); await goHash(page, "#siparisler");
    await page.waitForSelector("#dc-list .ct-sess");
    const big = page.locator("#dc-list .ct-sess", { hasText: "70 kalem" }).first();
    const dlb = await download(page, () => big.locator("button[title='PDF indir']").click());
    const tb = pdfText(dlb.file), pages = pdfPages(dlb.file);
    ok("çok sayfalı PDF (" + pages + " sayfa)", pages >= 3, String(pages));
    ok("alt bilgi 'Sayfa 1/N' ve son sayfa 'Sayfa N/N'", new RegExp("Sayfa 1/" + pages).test(tb) && new RegExp("Sayfa " + pages + "/" + pages).test(tb));
    const rowPages = tb.split("\f").filter((t) => /SATIR\d+/.test(t));   // son sayfada yalnızca toplamlar olabilir; satır içeren her sayfada başlık olmalı
    ok("tablo başlığı satır içeren HER sayfada tekrarlanır (" + rowPages.length + " sayfa)", rowPages.length >= 2 && rowPages.every((t) => /Birim Fiyat/.test(t)), String(rowPages.length));
    ok("70 satırın hepsi çıktıda (SATIR1 … SATIR70) ve satırlar bölünmedi", Array.from({ length: 70 }, (_, i) => `SATIR${i + 1}`).every((s) => tb.includes(s)));
    ok("farklı KDV oranları dökümü (%1 · %10 · %20) ve iskonto satırı", /%1\b/.test(tb) && /%10\b/.test(tb) && /%20\b/.test(tb) && /İskonto/i.test(tb));
    fs.copyFileSync(dlb.file, path.join(SHOTS, "siparis-cok-sayfali.pdf"));
    ok("B) sayfa hatası / konsol hatası / alert yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ================== C) ŞİRKET BİLGİLERİ + LOGO → çıktıya yansır; eksik alan gizlenir ==================
  {
    const { ctx, page, errors } = await boot(browser, "admin", "#ayarlar");
    await page.waitForSelector("#st-tabs:not([hidden])");
    ok("Ayarlar: 'Şirket bilgileri' ve 'Modül Ayarları' sekmeleri yönetici için görünür", (await visible(page, "#st-tabs button[data-v='company']")) && (await visible(page, "#st-tabs button[data-v='modules']")));
    await page.click("#st-tabs button[data-v='company']");
    await page.waitForSelector("#st-pane-company:not([hidden])");
    await page.waitForFunction(() => document.getElementById("st-co-trade").value !== "");
    ok("kayıt yokken şirket adı önerilir ve bilgi notu görünür", (await page.inputValue("#st-co-trade")) === "Prodos Bilişim" && (await visible(page, "#st-co-seed")));

    await page.fill("#st-co-address", "Test Mah. Fabrika Cad. No:7\nGebze / Kocaeli");
    await page.fill("#st-co-phone", "0262 111 22 33");
    await page.fill("#st-co-email", "satis@prodos.example");
    await page.fill("#st-co-taxoffice", "Gebze");
    await page.fill("#st-co-taxno", "1234567890");
    await page.fill("#st-co-bank", "Garanti BBVA · TR33 0006 1005 1978 6457 8413 26");
    await page.fill("#st-co-payment", "Siparişte %50 peşin, kalanı teslimde.");
    await page.fill("#st-co-validity", "Fiyatlar 15 gün geçerlidir.");
    await page.click("#st-co-save");
    ok("şifre girilmeden kayıt reddedilir (Türkçe)", await waitText(page, "#st-co-msg", "yönetici şifrenizi girin"));
    await page.fill("#st-co-admin-pw", "yanlis");
    await page.click("#st-co-save");
    ok("yanlış yönetici şifresi reddedilir", await waitText(page, "#st-co-msg", "Şifre doğrulanamadı"));
    ok("yanlış şifrede şifre alanı temizlenir", (await page.inputValue("#st-co-admin-pw")) === "");
    await page.fill("#st-co-bank", "Garanti BBVA · TR33 0006 1005 1978 6457 8413 27");
    await page.fill("#st-co-admin-pw", "pw-ok");
    await page.click("#st-co-save");
    ok("geçersiz IBAN sunucuda reddedilir", await waitText(page, "#st-co-msg", "IBAN geçersiz"));
    await page.fill("#st-co-bank", "Garanti BBVA · TR33 0006 1005 1978 6457 8413 26");

    // logo seç → önizleme (kaydedilmeden)
    const dataUrl = await page.evaluate(() => { const c = document.createElement("canvas"); c.width = 240; c.height = 90; const g = c.getContext("2d"); g.fillStyle = "#0b5fd7"; g.fillRect(0, 0, 240, 90); g.fillStyle = "#fff"; g.font = "bold 40px sans-serif"; g.fillText("PRODOS", 20, 58); return c.toDataURL("image/png"); });
    await page.setInputFiles("#st-logo-file", { name: "logo.png", mimeType: "image/png", buffer: Buffer.from(dataUrl.split(",")[1], "base64") });
    await page.waitForSelector("#st-logo-preview img");
    ok("logo seçilince önizleme görünür; 'Seçimi geri al' düğmesi", (await page.locator("#st-logo-remove span").innerText()) === "Seçimi geri al");
    await page.setInputFiles("#st-logo-file", { name: "x.gif", mimeType: "image/gif", buffer: Buffer.from("GIF89a") });
    ok("PNG/JPEG olmayan dosya Türkçe hatayla reddedilir", await waitText(page, "#st-co-msg", "PNG ya da JPEG"));
    await page.setInputFiles("#st-logo-file", { name: "logo.png", mimeType: "image/png", buffer: Buffer.from(dataUrl.split(",")[1], "base64") });
    await page.waitForSelector("#st-logo-preview img");
    await page.fill("#st-co-admin-pw", "pw-ok");
    await page.click("#st-co-save");
    ok("şirket bilgileri ve logo kaydedildi", await waitText(page, "#st-co-msg", "Logo yüklendi"));
    ok("kayıttan sonra önerilen-bilgi notu kalktı, logo önizlemesi kayıtlı logodan", !(await visible(page, "#st-co-seed")) && (await page.locator("#st-logo-preview img").count()) === 1);
    await page.screenshot({ path: path.join(SHOTS, "ayarlar-sirket.png"), fullPage: true });

    // çıktıya yansıma
    await goHash(page, "#teklifler");
    await page.waitForSelector("#dc-list .ct-sess");
    const dl = await download(page, () => page.locator("#dc-list .ct-sess").first().locator("button[title='PDF indir']").click());
    const txt = pdfText(dl.file);
    ok("PDF: kayıtlı adres, vergi, IBAN, koşullar ve geçerlilik şartı", /Test Mah\. Fabrika Cad\. No:7/.test(txt) && /1234567890/.test(txt) && /TR33 0006 1005 1978 6457 8413 26/.test(txt)
      && /Siparişte %50 peşin/.test(txt) && /Fiyatlar 15 gün geçerlidir/.test(txt), txt.slice(0, 600));
    ok("PDF: logo gömülü", pdfImages(dl.file) >= 1, String(pdfImages(dl.file)));
    fs.copyFileSync(dl.file, path.join(SHOTS, "teklif-logolu.pdf"));

    // boş bırakılan alanlar çıktıda görünmez
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='company']");
    await page.waitForFunction(() => document.getElementById("st-co-phone").value !== "");
    await sleep(500);   // ardışık okumalar bitsin
    await page.fill("#st-co-phone", ""); await page.fill("#st-co-email", ""); await page.fill("#st-co-bank", ""); await page.fill("#st-co-validity", "");
    await page.fill("#st-co-admin-pw", "pw-ok");
    await page.click("#st-co-save");
    ok("alanlar boşaltılıp kaydedildi", await waitText(page, "#st-co-msg", "kaydedildi"));
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    const dl2 = await download(page, () => page.locator("#dc-list .ct-sess").first().locator("button[title='PDF indir']").click());
    const t2 = pdfText(dl2.file);
    ok("PDF: boş telefon / e-posta / banka / geçerlilik şartı satırları hiç görünmüyor", !/0262 111 22 33/.test(t2) && !/satis@prodos\.example/.test(t2) && !/TR33 0006/.test(t2)
      && !/Fiyatlar 15 gün/.test(t2) && !/Banka/i.test(t2.split("\n").slice(0, 14).join("\n")), t2.slice(0, 500));
    ok("C) sayfa hatası / konsol hatası / alert yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ================== D) MODÜL AYARLARI: menü, rota koruması, API 423, bağımlılık, veri korunumu ==================
  {
    const { ctx, page, errors } = await boot(browser, "admin", "#ayarlar");
    await page.waitForSelector("#st-tabs:not([hidden])");
    await page.evaluate(() => { window.__marker = 42; });
    await page.click("#st-tabs button[data-v='modules']");
    await page.waitForSelector("#st-md-list .md-row");
    const rows = await page.locator("#st-md-list .md-row").count();
    ok("tüm modüller listelenir (" + rows + " satır: 13 modül + 2 çekirdek)", rows === 15, String(rows));
    ok("çekirdek modüller kapatılamaz (anahtar devre dışı, 'Her zaman açık')", (await page.locator(".md-row[data-key='ayarlar'] input").isDisabled()) && (await page.locator(".md-row[data-key='modul-ayarlari'] input").isDisabled())
      && /Her zaman açık/.test(await page.locator(".md-row[data-key='modul-ayarlari']").innerText()));
    ok("hepsi varsayılan AKTİF; kaydet düğmesi pasif", (await page.locator(".md-row input:checked").count()) === 15 && (await page.locator("#st-md-save").isDisabled()));

    // Banka: kapat → şifre yok → yanlış şifre → doğru şifre + onay
    await page.locator(".md-row[data-key='banka'] input").click();
    ok("değişiklik sayacı ve kaydet etkin", /1 değişiklik/.test(await page.locator("#st-md-status").innerText()) && !(await page.locator("#st-md-save").isDisabled()));
    await page.click("#st-md-save");
    ok("şifre yok → Türkçe uyarı", await waitText(page, "#st-md-msg", "yönetici şifrenizi girin"));
    await page.fill("#st-md-admin-pw", "yanlis"); await page.click("#st-md-save");
    ok("pasife alma onay penceresi: metin ve modül adı", (await visible(page, "#md-confirm")) && /Bu modül pasife alınırsa menüden kaldırılır ve erişilemez olur\. Mevcut verileriniz silinmez\./.test(await page.locator("#md-confirm-text").innerText())
      && /Banka/.test(await page.locator("#md-confirm-list").innerText()));
    await page.click("#md-confirm-cancel");
    ok("onaydan vazgeçilince hiçbir şey kaydedilmez, menü yerinde", (await visible(page, "#nav-bank")) && (await api(page, "GET", "/settings/modules")).json.items.find((m) => m.key === "banka").active === true);
    await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("yanlış şifre → sunucu reddeder", await waitText(page, "#st-md-msg", "Şifre doğrulanamadı"));
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("kaydedildi bildirimi", await waitText(page, "#st-md-msg", "Modül ayarları kaydedildi"));
    ok("menüden Banka anında kalktı — SAYFA YENİLENMEDEN", !(await visible(page, "#nav-bank")) && (await page.evaluate(() => window.__marker)) === 42);
    ok("öteki menü öğeleri yerinde", (await visible(page, "#nav-invoices")) && (await visible(page, "#nav-report")));

    // doğrudan adres: açıklama paneli; API 423
    await goHash(page, "#banka");
    ok("pasif modülün adresi → 'Bu modül şu anda aktif değil' paneli, bank sayfası açılmaz", (await visible(page, "#module-off-view")) && !(await visible(page, "#bank-view"))
      && /Banka modülü şu anda pasif/.test(await page.locator("#module-off-text").innerText()));
    const bank = await api(page, "GET", "/bank");
    ok("API: pasif modül ucu 423 + MODULE_INACTIVE + Türkçe mesaj", bank.status === 423 && bank.json.error_code === "MODULE_INACTIVE" && /Bu modül şu anda aktif değil: Banka/.test(bank.json.errors[0]), JSON.stringify(bank));
    const bank2 = await api(page, "POST", "/bank/import", { rows: [] });
    ok("API: yazan uç da kapalı (POST /bank/import → 423)", bank2.status === 423);
    ok("ortak uçlar (cari/stok arama) pasif modülden etkilenmez", (await api(page, "GET", "/customers?q=ACME")).status === 200);
    await page.screenshot({ path: path.join(SHOTS, "modul-pasif-panel.png") });

    // yeniden aktif: veri ve erişim geri gelir
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']");
    await page.waitForSelector("#st-md-list .md-row");
    await page.locator(".md-row[data-key='banka'] input").click();
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save");
    ok("yeniden aktif edildi (pasife alma olmadığından onay penceresi yok)", await waitText(page, "#st-md-msg", "kaydedildi") && !(await visible(page, "#md-confirm")));
    ok("menü geri geldi, adres açılır, API 200", (await visible(page, "#nav-bank")) && (await api(page, "GET", "/bank")).status === 200);
    await goHash(page, "#banka");
    ok("Banka sayfası yeniden açılır", await visible(page, "#bank-view"));

    // bağımlılık: Fatura kapatılınca bağlı modüller de işaretlenir (şeffaf), onay penceresi hepsini listeler
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']");
    await page.waitForSelector("#st-md-list .md-row");
    await page.locator(".md-row[data-key='fatura'] input").click();
    const note = await page.locator(".md-row[data-key='fatura'] .md-note").innerText();
    ok("Fatura kapatılınca bağlı modüller de pasife işaretlenir (uyarı notu)", /Periyodik Faturalar/.test(note) && /Siparişler/.test(note) && /Teklifler/.test(note) && /Üretim/.test(note), note);
    ok("bağlı satırlar işaretli, değişiklik sayısı 5", (await page.locator(".md-row.changed").count()) === 5, String(await page.locator(".md-row.changed").count()));
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save");
    const listed = await page.locator("#md-confirm-list").innerText();
    ok("onay penceresi 5 modülü listeler", ["Fatura", "Periyodik", "Siparişler", "Teklifler", "Üretim"].every((n) => listed.includes(n)), listed.replace(/\s+/g, " "));
    await page.click("#md-confirm-cancel");
    await page.click("#st-md-reset");
    ok("'Değişiklikleri geri al' hepsini eski haline getirir", (await page.locator(".md-row.changed").count()) === 0 && (await page.locator("#st-md-save").isDisabled()));
    // Üretim'i aç (zaten açık) ve Teklifler'i kapat → Üretim bağlı olduğundan birlikte kapanır
    await page.locator(".md-row[data-key='teklifler'] input").click();
    ok("Teklifler kapatılınca Üretim de işaretlenir", (await page.locator(".md-row[data-key='uretim'].changed").count()) === 1);
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("Teklifler + Üretim pasif, Siparişler açık kaldı", await waitText(page, "#st-md-msg", "kaydedildi") && !(await visible(page, "#nav-quotes")) && !(await visible(page, "#nav-production")) && (await visible(page, "#nav-orders")));
    // Teklifler pasifken oluşturulmuş teklif verisi silinmedi; belge uçları türe duyarlı
    ok("Teklifler pasif: teklif ucu 423, sipariş ucu 200", (await api(page, "GET", "/documents?type=quote")).status === 423 && (await api(page, "GET", "/documents?type=order")).status === 200);
    // Üretim'i aç → gerekli Teklifler de otomatik açılır
    await page.locator(".md-row[data-key='uretim'] input").click();
    ok("Üretim açılınca gerekli Teklifler de açılacak olarak işaretlenir", /Gerekli modül.*Teklifler/.test(await page.locator(".md-row[data-key='uretim'] .md-note").innerText()));
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save");
    ok("ikisi de yeniden aktif; teklif verisi duruyor", await waitText(page, "#st-md-msg", "kaydedildi") && (await visible(page, "#nav-quotes")) && (await visible(page, "#nav-production"))
      && (await api(page, "GET", "/documents?type=quote")).json.items.length >= 1);

    // sunucu bağımlılık kuralı (arayüz dışı): ana modül tek başına kapatılamaz
    const dep = await api(page, "POST", "/settings/modules", { modules: [{ key: "fatura", active: false }], current_password: "pw-ok" });
    ok("API: bağlı modüller aktifken Fatura kapatılamaz (MODULE_DEPENDENCY)", dep.json.error_code === "MODULE_DEPENDENCY" && /aktif .* modülü ona bağlı/.test((dep.json.errors || []).join(" ")), JSON.stringify(dep.json).slice(0, 200));
    const core = await api(page, "POST", "/settings/modules", { modules: [{ key: "modul-ayarlari", active: false }], current_password: "pw-ok" });
    ok("API: Modül Ayarları kendini pasife alamaz", core.json.error_code === "VALIDATION_ERROR" && /çekirdek/.test((core.json.errors || []).join(" ")));

    // ana sayfa (Fatura) pasifken açılış ilk aktif modüle yönlenir; kısayollar
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']"); await page.waitForSelector("#st-md-list .md-row");
    await page.locator(".md-row[data-key='fatura'] input").click();
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("Fatura + bağlıları pasif; menüden kalktı", await waitText(page, "#st-md-msg", "kaydedildi") && !(await visible(page, "#nav-invoices")) && !(await visible(page, "#nav-orders")));
    await page.goto(BASE + "/");
    await page.waitForSelector("#app:not([hidden])");
    await sleep(400);
    const landed = await page.evaluate(() => location.hash);
    ok("ana sayfa (Fatura) pasif → açılış ilk aktif modüle yönlenir (" + landed + ")", landed === "#fiyat", landed);
    await goHash(page, "#faturalar");
    ok("#faturalar pasif modül paneli", (await visible(page, "#module-off-view")) && (await visible(page, "#module-off-home")));
    ok("kısayol: 'Başka sayfaya git' ilk aktif sayfayı gösterir", (await page.locator("#module-off-home").getAttribute("href")) === "#fiyat");
    // tekrar aç
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']"); await page.waitForSelector("#st-md-list .md-row");
    for (const k of ["fatura", "periyodik", "siparisler"]) await page.locator(`.md-row[data-key='${k}'] input`).click();
    await page.fill("#st-md-admin-pw", "pw-ok"); await page.click("#st-md-save");
    ok("Fatura ve bağlıları yeniden aktif", await waitText(page, "#st-md-msg", "kaydedildi") && (await visible(page, "#nav-invoices")) && (await visible(page, "#nav-orders")));
    await page.goto(BASE + "/"); await page.waitForSelector("#app:not([hidden])");
    ok("Fatura aktifken ana sayfa sihirbaz", (await visible(page, "#wizard-view")) && (await page.evaluate(() => location.hash)) === "");

    // başka bir yöneticinin değişikliği: açık oturum 423 ile öğrenir
    await api(page, "POST", "/__test/module", { modules: [{ key: "tahsilat", active: false }] });
    ok("(başka oturum) Tahsilat pasife alındı; bu sekmede menü henüz eski", await visible(page, "#nav-collection"));
    await page.click("#nav-collection");
    await sleep(800);
    ok("Tahsilat sayfası açılırken 423 alındı → menü güncellendi + açıklama paneli", !(await visible(page, "#nav-collection")) && (await visible(page, "#module-off-view")));
    await api(page, "POST", "/__test/module", { modules: [{ key: "tahsilat", active: true }] });

    // sihirbaz kısayolları: Cari pasifse 'Yeni cari ekle' bağlantısı görünmez
    await api(page, "POST", "/__test/module", { modules: [{ key: "cari", active: false }] });
    await page.goto(BASE + "/?yenile=" + Date.now() + "#"); await page.waitForSelector("#app:not([hidden])");   // modül durumu açılışta bir kez yüklenir → gerçek yenileme
    ok("Cari pasif: sihirbazdaki 'Yeni cari ekle' kısayolu ve menü öğeleri gizli", !(await visible(page, "#add-customer-link")) && !(await visible(page, "#nav-customer")) && !(await visible(page, "#nav-customer-list"))
      && (await page.locator("#add-stock-link").evaluate((e) => !e.classList.contains("module-off"))));   // stok kısayolu 2. adımda (gizli panel) ama pasif DEĞİL
    ok("Cari pasifken cari ARAMA (fatura sihirbazı) çalışır", (await api(page, "GET", "/customers?q=ACME")).status === 200);
    await api(page, "POST", "/__test/module", { modules: [{ key: "cari", active: true }] });
    ok("D) sayfa hatası / konsol hatası / alert yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ================== E) YETKİ: yönetici olmayan kullanıcı ==================
  {
    const { ctx, page, errors } = await boot(browser, "ayse", "#ayarlar");
    await sleep(600);
    ok("yönetici olmayan: Şirket bilgileri / Modül Ayarları sekmeleri görünmez", !(await visible(page, "#st-tabs")));
    ok("E) sayfa hatası yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  await browser.close();
  console.log(results.join("\n"));
  console.log(`\n${results.length - failures}/${results.length} denetim başarılı` + (failures ? ` — ${failures} BAŞARISIZ` : ""));
  process.exit(failures ? 1 : 0);
})().catch((e) => { console.log(results.join("\n")); console.error("BETİK HATASI:", e); process.exit(2); });
