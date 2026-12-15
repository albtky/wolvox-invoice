// GERÇEK yığın denemesi (bkz. README.md): tarayıcı → PHP sitesi (oturum, CSRF, Admin.php yönetici + şifre) → GERÇEK .NET geçidi → iki şirketin SQLite depoları;
// ayrıca .NET web arayüzü (WebSetup gerçek rotaları). WOLVOX yok: bağlantı reddedilir → çıktı stok kodu + cari ünvanıyla yine üretilir.
// Ortam (run.sh verir): KF_PHP, KF_WEB, KF_PW (kullanıcı şifresi, her koşuda rastgele), KF_OUT (çıktılar), KF_API_LOG (API günlüğü).
const { chromium } = require("playwright");
const { execFileSync } = require("child_process");
const fs = require("fs");
const path = require("path");

const PHP = process.env.KF_PHP || "http://127.0.0.1:8081";
const WEB = process.env.KF_WEB || "http://127.0.0.1:8091";
const PW = process.env.KF_PW;
const PARTNER = process.env.KF_PARTNER || "http://127.0.0.1:9391";
const SALES_KEY = process.env.KF_SALES_KEY;
const OUT = process.env.KF_OUT || "/tmp/kf-real-out";
if (!PW) { console.error("KF_PW gerekli (run.sh verir)."); process.exit(2); }
fs.mkdirSync(OUT, { recursive: true });

const results = []; let failures = 0;
const ok = (name, cond, extra = "") => { results.push((cond ? "✔ " : "✘ ") + name + (cond || !extra ? "" : "  → " + extra)); if (!cond) failures++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const pdfText = (f) => execFileSync("pdftotext", ["-layout", f, "-"], { encoding: "utf8" });
const pdfImages = (f) => execFileSync("pdfimages", ["-list", f], { encoding: "utf8" }).split("\n").filter((l) => /^\s*\d+\s+\d+\s+image/.test(l)).length;
const visible = (page, sel) => page.locator(sel).first().isVisible();
async function goHash(page, h) { await page.evaluate((x) => { location.hash = x; }, h); await sleep(300); }
async function waitText(page, sel, t, ms = 10000) { try { await page.waitForFunction(([s, x]) => (document.querySelector(s)?.textContent || "").includes(x), [sel, t], { timeout: ms }); return true; } catch { return false; } }
async function download(page, click) { const [dl] = await Promise.all([page.waitForEvent("download", { timeout: 20000 }), click()]); const f = path.join(OUT, dl.suggestedFilename()); await dl.saveAs(f); return { name: dl.suggestedFilename(), file: f }; }
const getPhp = (page, p, company) => page.evaluate(async ([p, c]) => {
  const r = await fetch("/api.php?r=" + encodeURIComponent(p.split("?")[0]) + (p.includes("?") ? "&" + p.split("?")[1] : ""), { credentials: "same-origin", headers: c ? { "X-Company": c } : {} });
  let j = null; try { j = await r.json(); } catch { /* ikili yanıt */ }
  return { status: r.status, json: j };
}, [p, company || ""]);

async function newContext(browser, company) {
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 900 }, acceptDownloads: true });
  await ctx.addInitScript((c) => { try { if (c) localStorage.setItem("kf-company", c); localStorage.setItem("kf-theme", "classic"); } catch { /* yoksay */ } }, company || "");
  await ctx.addInitScript(() => {
    // Yazdır: gizli çerçevenin print() çağrısı izlenir (başsız tarayıcıda yazdırma penceresi açılamaz); PDF baytları createObjectURL'e verilen Blob'dan okunur
    // (uygulamanın CSP'si connect-src'de blob: fetch'ine izin vermez)
    window.__prints = []; window.__blobs = {};
    const orig = URL.createObjectURL.bind(URL);
    URL.createObjectURL = (b) => { const u = orig(b); window.__blobs[u] = b; return u; };
    const d = Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype, "contentWindow");
    Object.defineProperty(HTMLIFrameElement.prototype, "contentWindow", { get() {
      const w = d.get.call(this);
      if (!w || !this.classList || !this.classList.contains("print-frame")) return w;
      const frame = this;
      return new Proxy(w, { get(t, k) {
        if (k === "print") return () => { const rec = { b64: null }; window.__prints.push(rec);
          const fr = new FileReader(); fr.onload = () => { rec.b64 = String(fr.result).split(",")[1]; }; fr.readAsDataURL(window.__blobs[frame.src]); };
        const v = t[k]; return typeof v === "function" ? v.bind(t) : v; } });
    } });
  });
  const page = await ctx.newPage();
  const errors = [];
  page.on("pageerror", (e) => errors.push("pageerror: " + e.message));
  page.on("console", (m) => { if (m.type() === "error" && !/status of (423|403|404|400|401|500)/.test(m.text())) errors.push("console: " + m.text()); });
  page.on("dialog", (d) => { errors.push("dialog: " + d.message()); d.dismiss(); });
  return { ctx, page, errors };
}

async function loginPhp(browser, user, company) {
  const c = await newContext(browser, company);
  await c.page.goto(PHP + "/login.php");
  await c.page.fill("#username", user); await c.page.fill("#password", PW); await c.page.click("#login-btn");
  await c.page.waitForSelector("#app:not([hidden])", { timeout: 20000 });
  return c;
}

(async () => {
  const browser = await chromium.launch();

  // ===== 1) PHP: yönetici girişi, açılış modül durumu =====
  {
    const { ctx, page, errors } = await loginPhp(browser, "admin1", "");
    ok("PHP girişi sonrası uygulama açıldı; menü tam (16 bağlantı)", (await page.locator("a.nav-btn[data-module]").count()) === 16 && (await page.locator("a.nav-btn.module-off").count()) === 0);
    ok("şirket seçici iki şirketi listeler", (await page.locator("#company-select option").count()) === 2);

    // ===== 2) 001: Yazdır + PDF İndir (PHP aktarımı) =====
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    const row = page.locator("#dc-list .ct-sess").first();
    const dl = await download(page, () => row.locator("button[title='PDF indir']").click());
    const t001 = pdfText(dl.file);
    ok("001: PHP üzerinden PDF indirildi (Teklif_TKL-2026-0001_ACME_LTD_STI.pdf)", dl.name === "Teklif_TKL-2026-0001_ACME_LTD_STI.pdf" && fs.readFileSync(dl.file).subarray(0, 5).toString() === "%PDF-", dl.name);
    ok("001 PDF: şirket 001 bilgisi, iskontolu toplam 434,00, Türkçe karakter (ŞTİ)", /Prodos Bilisim \(deneme\)/.test(t001) && /434,00/.test(t001) && /ACME LTD ŞTİ\./.test(t001), t001.slice(0, 300));
    ok("001 PDF: WOLVOX erişilemese de çıktı üretildi (stok kodu yazıldı)", /ST1/.test(t001) && /Mamul Kutu/.test(t001));
    await row.locator("button[title='Yazdır']").click();
    await page.waitForFunction(() => window.__prints.length === 1 && window.__prints[0].b64, null, { timeout: 20000 });
    fs.writeFileSync(path.join(OUT, "yazdirilan-001.pdf"), Buffer.from(await page.evaluate(() => window.__prints[0].b64), "base64"));
    ok("001: Yazdır aynı PDF'i (metin birebir) PHP üzerinden getirdi", pdfText(path.join(OUT, "yazdirilan-001.pdf")) === t001);

    // ===== 3) şirket değiştir → 007'nin belgeleri; 001'inkiler görünmez =====
    await page.selectOption("#company-select", "007");
    await page.waitForSelector("#app:not([hidden])"); await sleep(600);
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    const list007 = await page.locator("#dc-list").innerText();
    ok("007: yalnızca kendi teklifi listelenir (Yz Müşteri), 001'inki yok", /Yz Müşteri/.test(list007) && !/ACME/.test(list007), list007.replace(/\s+/g, " ").slice(0, 200));
    const dl7 = await download(page, () => page.locator("#dc-list .ct-sess").first().locator("button[title='PDF indir']").click());
    const t007 = pdfText(dl7.file);
    ok("007 PDF: şirket 007 bilgisi ve kendi müşterisi; 001 bilgisi yok", /Yz Robotik \(deneme\)/.test(t007) && /Yz Müşteri A\.Ş\./.test(t007) && !/Prodos Bilisim|ACME/.test(t007), t007.slice(0, 200));
    ok("007 PDF: 1.200,00 toplam", /1\.200,00/.test(t007));
    const cross = await getPhp(page, "/documents/" + "a1".repeat(16) + "/pdf", "007");
    ok("şirket sınırı: 007 bağlamında 001 belgesinin PDF'i yok (404, Türkçe)", cross.status === 404 && /bulunamadı/.test((cross.json && cross.json.errors || [""])[0]), JSON.stringify(cross));

    // ===== 4) 007: Şirket bilgileri (yönetici + şifre; PHP Admin.php) =====
    await goHash(page, "#ayarlar"); await page.waitForSelector("#st-tabs:not([hidden])");
    await page.click("#st-tabs button[data-v='company']"); await page.waitForFunction(() => document.getElementById("st-co-trade").value !== "");
    ok("007: öneri 007 şirket adı (001'inkiyle karışmaz)", (await page.inputValue("#st-co-trade")) === "Yz Robotik (deneme)");
    await page.fill("#st-co-trade", "YZ ROBOTIK YAZILIM LTD. STI."); await page.fill("#st-co-address", "Teknopark No:3\nGebze / Kocaeli");
    await page.fill("#st-co-email", "info@yzrobotik.example"); await page.fill("#st-co-taxno", "29134321904");
    await page.fill("#st-co-bank", "Ziraat · TR33 0006 1005 1978 6457 8413 26"); await page.fill("#st-co-payment", "Teslimatta nakit / havale.");
    await page.fill("#st-co-admin-pw", "yanlis-" + PW); await page.click("#st-co-save");
    ok("PHP: yanlış yönetici şifresi reddedildi", await waitText(page, "#st-co-msg", "ifre"), await page.locator("#st-co-msg").innerText());
    await page.fill("#st-co-admin-pw", PW);
    const logoUrl = await page.evaluate(() => { const c = document.createElement("canvas"); c.width = 260; c.height = 100; const g = c.getContext("2d"); g.fillStyle = "#14532d"; g.fillRect(0, 0, 260, 100); g.fillStyle = "#fff"; g.font = "bold 34px sans-serif"; g.fillText("YZ ROBOTIK", 14, 62); return c.toDataURL("image/png"); });
    await page.setInputFiles("#st-logo-file", { name: "yz.png", mimeType: "image/png", buffer: Buffer.from(logoUrl.split(",")[1], "base64") });
    await page.click("#st-co-save");
    ok("PHP → geçit: şirket bilgileri + logo kaydedildi (data_base64 alanı geçitte eşleşti)", await waitText(page, "#st-co-msg", "Logo yüklendi"), await page.locator("#st-co-msg").innerText());
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    const dl7b = await download(page, () => page.locator("#dc-list .ct-sess").first().locator("button[title='PDF indir']").click());
    const t7b = pdfText(dl7b.file);
    ok("007 PDF: kayıtlı unvan, adres, e-posta, VKN, IBAN, ödeme koşulu + logo", /YZ ROBOTIK YAZILIM LTD\. STI\./.test(t7b) && /Teknopark No:3/.test(t7b) && /info@yzrobotik\.example/.test(t7b)
      && /29134321904/.test(t7b) && /TR33 0006 1005 1978 6457 8413 26/.test(t7b) && /Teslimatta nakit/.test(t7b) && pdfImages(dl7b.file) >= 1, t7b.slice(0, 500));

    // büyük logo: genel istek sınırından (256 KB) büyük ama 512 KB'ın altında → Admin::LARGE_BODY_BYTES yolu
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='company']"); await page.waitForFunction(() => document.getElementById("st-co-trade").value !== ""); await sleep(400);
    const big = await page.evaluate((n) => { const c = document.createElement("canvas"); c.width = n; c.height = n; const g = c.getContext("2d"); const d = g.createImageData(n, n);
      for (let i = 0; i < d.data.length; i += 4) { d.data[i] = Math.random() * 255; d.data[i + 1] = Math.random() * 255; d.data[i + 2] = Math.random() * 255; d.data[i + 3] = 255; }
      g.putImageData(d, 0, 0); return c.toDataURL("image/png").split(",")[1]; }, 330);
    const bigBuf = Buffer.from(big, "base64");
    await page.setInputFiles("#st-logo-file", { name: "buyuk.png", mimeType: "image/png", buffer: bigBuf });
    await page.fill("#st-co-admin-pw", PW); await page.click("#st-co-save");
    ok("büyük logo (" + Math.round(bigBuf.length / 1024) + " KB; base64 > 256 KB) PHP'den geçer", bigBuf.length < 512 * 1024 && Math.ceil(bigBuf.length * 4 / 3) > 256 * 1024 && await waitText(page, "#st-co-msg", "Logo yüklendi"), await page.locator("#st-co-msg").innerText());

    // ===== 5) 007: Banka kapat (menü + 423 + panel); Teklifler kapat → veri silinmez, tekrar açınca geri gelir =====
    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']"); await page.waitForSelector("#st-md-list .md-row");
    await page.locator(".md-row[data-key='banka'] input").click();
    await page.fill("#st-md-admin-pw", PW); await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("PHP → geçit: 007'de Banka pasife alındı, menü anında kalktı", await waitText(page, "#st-md-msg", "kaydedildi") && !(await visible(page, "#nav-bank")));
    const bank7 = await getPhp(page, "/bank", "007");
    ok("PHP: pasif modül ucu 423 + MODULE_INACTIVE olarak aktarılır (yapılandırma hatasına dönüşmez)", bank7.status === 423 && bank7.json && bank7.json.error_code === "MODULE_INACTIVE", JSON.stringify(bank7).slice(0, 200));
    await goHash(page, "#banka");
    ok("007: #banka açıklama paneli", await visible(page, "#module-off-view"));
    const bank1 = await getPhp(page, "/bank", "001");
    ok("001'de Banka hâlâ aktif (modül ayarı şirket başına)", bank1.status !== 423, JSON.stringify(bank1).slice(0, 120));
    await page.reload(); await page.waitForSelector("#app:not([hidden])");
    ok("yenilemeden sonra da 007'de Banka pasif (kalıcı)", !(await visible(page, "#nav-bank")));

    await goHash(page, "#ayarlar"); await page.click("#st-tabs button[data-v='modules']"); await page.waitForSelector("#st-md-list .md-row");
    await page.locator(".md-row[data-key='teklifler'] input").click();
    ok("Teklifler kapatılınca bağlı Üretim de işaretlenir", (await page.locator(".md-row[data-key='uretim'].changed").count()) === 1);
    await page.fill("#st-md-admin-pw", PW); await page.click("#st-md-save"); await page.click("#md-confirm-ok");
    ok("007: Teklifler + Üretim pasif", await waitText(page, "#st-md-msg", "kaydedildi") && !(await visible(page, "#nav-quotes")) && !(await visible(page, "#nav-production")));
    const q423 = await getPhp(page, "/documents?type=quote", "007");
    const pdf423 = await getPhp(page, "/documents/" + "c3".repeat(16) + "/pdf", "007");
    const o200 = await getPhp(page, "/documents?type=order", "007");
    ok("007: teklif listesi ve teklif PDF'i 423, sipariş ucu açık", q423.status === 423 && pdf423.status === 423 && o200.status === 200, JSON.stringify([q423.status, pdf423.status, o200.status]));
    await page.locator(".md-row[data-key='teklifler'] input").click();
    await page.fill("#st-md-admin-pw", PW); await page.click("#st-md-save");
    ok("007: Teklifler yeniden aktif", await waitText(page, "#st-md-msg", "kaydedildi") && (await visible(page, "#nav-quotes")));
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    ok("pasife alma veriyi SİLMEDİ: teklif ve PDF'i geri geldi", /Yz Müşteri/.test(await page.locator("#dc-list").innerText()) && (await getPhp(page, "/documents/" + "c3".repeat(16), "007")).status === 200);
    ok("PHP oturumu) sayfa / konsol hatası yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ===== 6) 001'e geçince 007'nin şirket bilgisi / modül ayarı sızmaz =====
  {
    const { ctx, page, errors } = await loginPhp(browser, "admin1", "001");
    ok("001 oturumunda Banka menüde (007'deki kapatma sızmadı)", await visible(page, "#nav-bank"));
    await goHash(page, "#ayarlar"); await page.waitForSelector("#st-tabs:not([hidden])");
    await page.click("#st-tabs button[data-v='company']"); await page.waitForFunction(() => document.getElementById("st-co-trade").value !== "");
    ok("001 şirket bilgisi 007'ninkinden bağımsız (öneri: Prodos Bilisim, logo yok)", (await page.inputValue("#st-co-trade")) === "Prodos Bilisim (deneme)" && (await page.locator("#st-logo-preview img").count()) === 0);
    ok("001) sayfa / konsol hatası yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ===== 7) yönetici olmayan kullanıcı: PHP sunucu tarafı reddeder =====
  {
    const { ctx, page, errors } = await loginPhp(browser, "user1", "");
    await goHash(page, "#ayarlar"); await sleep(600);
    ok("yönetici olmayan: sekmeler görünmez", !(await visible(page, "#st-tabs")));
    const m = await getPhp(page, "/settings/modules", "001");
    const c = await getPhp(page, "/settings/company-profile", "001");
    ok("PHP: yönetici olmayana GET /settings/modules ve /settings/company-profile reddedilir (403)", m.status === 403 && c.status === 403, JSON.stringify([m.status, c.status]));
    ok("yönetici olmayan yine de kendi belgelerini görebilir (oturum açmış kullanıcı yetkisi)", (await getPhp(page, "/documents/" + "a1".repeat(16), "001")).status === 200);
    ok("kullanıcı) sayfa hatası yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ===== 8) .NET web arayüzü: gerçek WebSetup rotaları; yönetim yok, durum PHP'den gelir =====
  {
    const { ctx, page, errors } = await newContext(browser, "001");
    await page.goto(WEB + "/login.html"); await page.fill("#username", "admin1"); await page.fill("#password", PW); await page.click("#login-btn");
    await page.waitForSelector("#app:not([hidden])", { timeout: 20000 });
    ok(".NET web: giriş + menü tam (15 bağlantı, pasif yok)", (await page.locator("a.nav-btn[data-module]").count()) === 15 && (await page.locator("a.nav-btn.module-off").count()) === 0);
    const me = await page.evaluate(async () => (await (await fetch("/web/api/me", { credentials: "same-origin", headers: { "X-Company": "001" } })).json()));
    ok("/web/api/me modül listesi: ad + rota + aktif", Array.isArray(me.modules) && me.modules.length === 13 && me.modules.every((m) => m.key && m.name && Array.isArray(m.routes) && m.active === true), JSON.stringify(me.modules && me.modules[0]));
    await goHash(page, "#teklifler"); await page.waitForSelector("#dc-list .ct-sess");
    const [dl] = await Promise.all([page.waitForEvent("download", { timeout: 20000 }), page.locator("#dc-list .ct-sess").first().locator("button[title='PDF indir']").click()]);
    const f = path.join(OUT, "web-" + dl.suggestedFilename()); await dl.saveAs(f);
    const t = pdfText(f);
    ok(".NET web: PDF indirildi (gerçek WebSetup rotası) ve içeriği doğru", /^Teklif_TKL-2026-0001/.test(dl.suggestedFilename()) && fs.readFileSync(f).subarray(0, 5).toString() === "%PDF-" && /Prodos Bilisim/.test(t) && /434,00/.test(t), dl.suggestedFilename());
    const price = await page.evaluate(async () => { const r = await fetch("/web/api/documents/price?type=quote&code=ST1", { credentials: "same-origin" }); return { s: r.status }; });
    const log = process.env.KF_API_LOG ? fs.readFileSync(process.env.KF_API_LOG, "utf8") : "";
    ok("/documents/price: tür verilince uç çözüldü (DI + rota); Firebird yok → 500 beklenir, nedeni DI değil Firebird bağlantısı", price.s === 500 && /FbException/.test(log) && !/Unable to resolve service/.test(log), JSON.stringify(price));
    const noType = await page.evaluate(async () => { const r = await fetch("/web/api/documents/price?code=ST1", { credentials: "same-origin" }); return { s: r.status, j: await r.json().catch(() => null) }; });
    ok("/documents/price: türsüz çağrı 400 (modül koruması atlanamaz)", noType.s === 400 && noType.j.error_code === "VALIDATION_ERROR", JSON.stringify(noType));
    const settings = await page.evaluate(async () => (await fetch("/web/api/settings/modules", { credentials: "same-origin" })).status);
    ok(".NET web arayüzünde modül yönetimi ucu yok (yönetim yalnızca PHP + yönetici + şifre)", settings === 404 || settings === 405, String(settings));

    // PHP sitesinde yönetici Tahsilat'ı kapatır → .NET web arayüzü AYNI şirket deposundan okur
    const adm = await loginPhp(browser, "admin1", "001");
    await goHash(adm.page, "#ayarlar"); await adm.page.waitForSelector("#st-tabs:not([hidden])");
    await adm.page.click("#st-tabs button[data-v='modules']"); await adm.page.waitForSelector("#st-md-list .md-row");
    await adm.page.locator(".md-row[data-key='tahsilat'] input").click(); await adm.page.fill("#st-md-admin-pw", PW); await adm.page.click("#st-md-save"); await adm.page.click("#md-confirm-ok");
    await waitText(adm.page, "#st-md-msg", "kaydedildi");
    await adm.ctx.close();
    const col = await page.evaluate(async () => { const r = await fetch("/web/api/collections", { credentials: "same-origin", headers: { "X-Company": "001" } }); return { s: r.status, j: await r.json().catch(() => null) }; });
    ok(".NET web: PHP'den pasife alınan modülün ucu 423 (aynı şirket deposu)", col.s === 423 && col.j.error_code === "MODULE_INACTIVE" && /Bu modül şu anda aktif değil: Tahsilat/.test(col.j.errors[0]), JSON.stringify(col));
    await goHash(page, "#tahsilat"); await sleep(900);
    ok(".NET web: açık oturum 423'ten öğrenir → menü güncellendi + açıklama paneli", !(await visible(page, "#nav-collection")) && (await visible(page, "#module-off-view")));
    await page.reload(); await page.waitForSelector("#app:not([hidden])");
    ok(".NET web: yenilemeden sonra Tahsilat menüde yok", !(await visible(page, "#nav-collection")));
    ok(".NET web) sayfa hatası / konsol hatası yok", errors.length === 0, errors.join(" | "));
    await ctx.close();
  }

  // ---- Atölye (Üretim → Atölye sekmesi): gerçek PHP + gerçek geçit + şirket deposu; yönetici (PRODUCTION_ADMINS=admin1) ----
  {
    const adm = await loginPhp(browser, "admin1", "001");
    const pg = adm.page, errs = []; pg.on("pageerror", (e) => errs.push(String(e)));
    await goHash(pg, "#uretim"); await pg.waitForSelector("#pd-view:not([hidden])");
    ok("Atölye: sekme açılır, boş liste dürüstçe boş (demo veri yok)", await waitText(pg, "#pd-list", "Henüz atölye iş emri yok"));
    await pg.locator("#pd-list button", { hasText: "Tanımlar" }).click(); await waitText(pg, "#pd-d-body", "Operasyon tipleri");
    await pg.locator("#pd-d-body button", { hasText: "Varsayılan operasyonları yükle" }).click(); await waitText(pg, "#pd-d-body", "Testere");
    ok("Atölye: varsayılan operasyon tipleri yetkili tarafından yüklendi", /Testere/.test(await pg.locator("#pd-d-body").innerText()));
    await pg.click("#pd-back"); await pg.waitForSelector("#pd-list-wrap:not([hidden])");
    await pg.locator("#pd-list button", { hasText: /^Yeni$/ }).click(); await pg.waitForSelector("#pd-d-body select");
    await pg.locator("label", { hasText: "Ürün / iş tanımı" }).locator("input").fill("M16 SOMUN");
    await pg.locator("label", { hasText: "Müşteri (serbest" }).locator("input").fill("ÇOLAKOĞLU METALURJİ");
    await pg.locator("label", { hasText: "Hedef miktar" }).locator("input").fill("150");
    await pg.locator("#pd-d-body select").nth(0).selectOption({ label: "Testere" });
    await pg.locator("#pd-d-body select").nth(2).selectOption({ label: "CNC Torna" });
    await pg.locator("#pd-d-body button", { hasText: "Taslağı kaydet" }).click();
    ok("Atölye: taslak iş emri oluştu (numara otomatik)", await waitText(pg, "#pd-d-title", "UE-"), await pg.locator("#pd-d-msg").innerText());
    const no = (await pg.locator("#pd-d-title").innerText()).split(" ")[0];
    await pg.locator("#pd-d-body button", { hasText: "Onayla" }).click(); await waitText(pg, "#pd-d-body", "Onaylı");
    await pg.locator("#pd-d-body button", { hasText: "Başlat" }).first().click(); await waitText(pg, "#pd-d-body", "Devam ediyor");
    await pg.locator("#pd-d-body input[placeholder='Sağlam']").fill("60"); await pg.locator("#pd-d-body input[placeholder='Fire']").fill("0");
    await pg.locator("#pd-d-body button", { hasText: "Miktar gir" }).click(); await waitText(pg, "#pd-d-body", "sağlam 60");
    ok("Atölye: operasyon başlatıldı, sağlam miktar girildi; kalan = hedef − kabul (operasyondan değil): 150", /Kalan\s*150/.test((await pg.locator("#pd-d-body").innerText()).replace(/\n/g, " ")));
    const dlr = await download(pg, () => pg.locator("#pd-d-body button", { hasText: "Barkodlu PDF" }).click()), dl = dlr.file;
    const txt = pdfText(dl);
    ok("Atölye: barkodlu A4 PDF indirildi (Türkçe karakter + emir no + 3 barkod görseli)", fs.readFileSync(dl).subarray(0, 5).toString() === "%PDF-" && txt.includes("ÜRETİM İŞ EMRİ") && txt.includes("ÇOLAKOĞLU") && txt.includes(no) && pdfImages(dl) >= 3, `${pdfImages(dl)} görsel`);
    const dup = await pg.evaluate(async (n) => (await (await fetch("/api.php?r=" + encodeURIComponent("/production/shop/resolve") + "&code=" + encodeURIComponent(n + "/10"), { credentials: "same-origin" })).json()), no);
    ok("Atölye: barkod çözümleme (PHP → geçit → servis)", !!dup.order_id && !!dup.op_id, JSON.stringify(dup));
    const other = await getPhp(pg, "/production/shop/orders", "007");
    ok("Atölye: 007'de Üretim pasif → atölye uçları da 423 MODULE_INACTIVE (modül koruması /production/shop'u kapsar; veri yalıtımı birim testte)", other.status === 423 && other.json.error_code === "MODULE_INACTIVE", JSON.stringify(other));
    ok("Atölye: sayfa hatası yok", errs.length === 0, errs.join(" | "));
    await adm.ctx.close();
  }

  // ===== Satış kapısı: yönetim panelinin (MYP) satış bırakması → personel ekranı (WOLVOX yok: eşlenmemiş ürün açık hatayla döner) =====
  if (SALES_KEY) {
    const sale = (company, product) => ({ external_id: "MYP-ABN-000123-R1", source: "MYP", company,
      customer: { tax_id: "1234567890", name: "Deneme Müşteri A.Ş.", musteri_no: "PRD-00042" },
      lines: [{ product_code: product, description: "Mila aylık abonelik", quantity: 2, unit_price_kurus: 150000, period: "2026-12-01/2026-12-31" }],
      net_total_kurus: 300000, currency: "TRY" });
    const call = async (p, body, headers) => {
      const r = await fetch(PARTNER + p, { method: "POST", headers: { "Content-Type": "application/json", ...headers }, body: JSON.stringify(body) });
      return { status: r.status, json: await r.json().catch(() => null) };
    };
    const auth = () => ({ "X-Partner-Key": SALES_KEY, "X-Sent-At": new Date().toISOString() });
    const noKey = await call("/partner/v1/sales", sale("001", "ABN-AYLIK"), { "X-Sent-At": new Date().toISOString() });
    ok("Satış kapısı: anahtarsız istek 401 (hata gövdesi error.code)", noKey.status === 401 && noKey.json?.error?.code === "UNAUTHORIZED", JSON.stringify(noKey));
    const late = await call("/partner/v1/sales", sale("001", "ABN-AYLIK"), { "X-Partner-Key": SALES_KEY });
    ok("Satış kapısı: X-Sent-At olmadan 400", late.status === 400, JSON.stringify(late));
    const noCompany = await call("/partner/v1/sales", sale("002", "ABN-AYLIK"), auth());
    ok("Satış kapısı: listede olmayan şirket 422 COMPANY_NOT_ALLOWED", noCompany.status === 422 && noCompany.json?.error?.code === "COMPANY_NOT_ALLOWED", JSON.stringify(noCompany));
    const unknown = await call("/partner/v1/sales", sale("001", "ABN-AYLIK"), auth());
    ok("Satış kapısı: eşlenmemiş ürün 422 UNKNOWN_PRODUCT (WOLVOX'a gitmeden)", unknown.status === 422 && unknown.json?.error?.code === "UNKNOWN_PRODUCT", JSON.stringify(unknown));
    const st = await call("/partner/v1/sales/status", { external_ids: ["MYP-ABN-000123-R1", "MYP-YOK-000001-R1"] }, auth());
    const item = st.json?.items?.[0];
    ok("Satış kapısı: durum sorgusu kaydı 001'de failed + releasable döner, bilinmeyen kimlik yer almaz",
      st.status === 200 && st.json.items.length === 1 && item.status === "failed" && item.releasable === true && item.company === "001", JSON.stringify(st));
    const otherSource = await call("/partner/v1/sales/status", { external_ids: ["UZD-ABN-000123-R1"] }, auth());
    ok("Satış kapısı: başka kaynağın kimliği sorgulanamaz (boş liste)", otherSource.status === 200 && otherSource.json.items.length === 0, JSON.stringify(otherSource));
    const anon = await fetch(PHP + "/api.php?r=" + encodeURIComponent("/sales/records/API-SAT-MYP-ABN-000123-R1/approve"), { method: "POST" });
    ok("Satış kapısı: PHP'de oturumsuz onay isteği reddedilir", anon.status === 401 || anon.status === 403, String(anon.status));

    const adm = await loginPhp(browser, "admin1", "");
    const pg = adm.page, errs = adm.errors;
    ok("Satış kapısı: menüde görünür (bu şirkette açık)", await visible(pg, "#nav-sales"));
    await goHash(pg, "#satis-kapisi"); await pg.waitForSelector("#sales-view:not([hidden])");
    await pg.locator("#sk-filter button[data-v='all']").click();
    ok("Satış kapısı: kayıt personel listesinde (PHP → geçit → servis)", await waitText(pg, "#sk-list", "MYP-ABN-000123-R1"), await pg.locator("#sk-list").innerText());
    await pg.locator("#sk-list button", { hasText: /Ayrıntı|İncele/ }).first().click();
    ok("Satış kapısı: ayrıntıda durum ve ürün eşlemesi hatası gösterilir", await waitText(pg, "#sk-detail", "Alınamadı") && await waitText(pg, "#sk-detail", "eşlenmemiş"),
      await pg.locator("#sk-detail").innerText());
    await pg.locator("#sk-filter button[data-v='products']").click();
    ok("Satış kapısı: yetkili kullanıcı ürün eşlemesi formunu görür", await waitText(pg, "#sk-list", "Henüz eşleme yok") && (await pg.locator("#sk-list input").count()) === 2);
    await pg.locator("#sk-list input").nth(0).fill("ABN-AYLIK"); await pg.locator("#sk-list input").nth(1).fill("ST1");
    await pg.locator("#sk-list button", { hasText: "Eşle" }).click();
    ok("Satış kapısı: WOLVOX erişilemezken eşleme kaydedilmez, açık hata gösterilir", await waitText(pg, "#sk-list", "erişilemiyor"), await pg.locator("#sk-list").innerText());
    const user = await loginPhp(browser, "user1", "");
    const products = await getPhp(user.page, "/sales/products");
    ok("Satış kapısı: yetkisiz kullanıcı eşlemeyi değiştiremez (can_edit=false)", products.status === 200 && products.json.can_edit === false, JSON.stringify(products));
    const asUser = await user.page.evaluate(async () => {
      const t = await (await fetch("/api.php?r=" + encodeURIComponent("/csrf"), { credentials: "same-origin" })).json();
      const r = await fetch("/api.php?r=" + encodeURIComponent("/sales/products"), { method: "POST", credentials: "same-origin",
        headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": t.token }, body: JSON.stringify({ product_code: "ABN-AYLIK", stock_code: "ST1" }) });
      return { status: r.status, json: await r.json().catch(() => null) };
    });
    ok("Satış kapısı: yetkisiz kullanıcının eşleme isteği 403", asUser.status === 403 && asUser.json?.error_code === "FORBIDDEN", JSON.stringify(asUser));
    ok("Satış kapısı: sayfa hatası yok", errs.length === 0 && user.errors.length === 0, errs.concat(user.errors).join(" | "));
    await adm.ctx.close(); await user.ctx.close();
  }

  await browser.close();
  console.log(results.join("\n"));
  console.log(`\n${results.length - failures}/${results.length} denetim başarılı` + (failures ? ` — ${failures} BAŞARISIZ` : ""));
  process.exit(failures ? 1 : 0);
})().catch((e) => { console.log(results.join("\n")); console.error("BETİK HATASI:", e); process.exit(2); });
