"use strict";
// Gelen Faturalar arayüz denemesi: tarih hapı + hazır aralıklar (62 günlük dilimler), liste türü, arama, toplu PDF (tek PDF'te birleştirme). GERÇEK index.html + app.js statik
// sunucudan açılır, sunucu uçları (/web/api/*) Playwright ile taklit edilir (EDM'nin sahtesi yok; sahte uç gerçek sunucu gibi en çok 93 günlük aralık kabul eder).
// Playwright depoda bağımlılık değildir:
//   PLAYWRIGHT_PATH=<...>/node_modules/playwright node tests/js/incoming-bulk-pdf.e2e.js [ekran-görüntüsü-klasörü]
const assert = require("assert");
const fs = require("fs");
const http = require("http");
const path = require("path");
const { chromium } = require(process.env.PLAYWRIGHT_PATH || "playwright");
const { PDFDocument } = require(path.join(__dirname, "..", "..", "src", "Wolvox.Invoice.Api", "wwwroot", "js", "lib", "pdf-lib.min.js"));   // sahte PDF üretir + sonucu okur

const WWW = path.join(__dirname, "..", "..", "src", "Wolvox.Invoice.Api", "wwwroot");
const SHOTS = process.argv[2] || null;
const MIME = { ".html": "text/html; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".png": "image/png", ".ico": "image/x-icon", ".woff2": "font/woff2" };

// php/kolay-fatura/src/Http.php ile aynı CSP: betik kaynağı yalnızca kendi alan adı (pdf-lib'in dinamik yüklenmesi bununla çalışmalı)
const CSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' https: wss:; font-src 'self'; frame-src blob:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

function serve() {
  return new Promise((resolve) => {
    const srv = http.createServer((req, res) => {
      const p = path.join(WWW, decodeURIComponent(new URL(req.url, "http://x").pathname).replace(/^\/+/, "") || "index.html");
      if (!p.startsWith(WWW) || !fs.existsSync(p) || fs.statSync(p).isDirectory()) { res.writeHead(404); res.end(); return; }
      res.writeHead(200, { "Content-Type": MIME[path.extname(p)] || "application/octet-stream", "Content-Security-Policy": CSP });
      fs.createReadStream(p).pipe(res);
    }).listen(0, "127.0.0.1", () => resolve(srv));
  });
}

// ---- sahte gelen kutusu: 2026-01-01'den bugüne (2026-12-08) günde bir fatura; her 9. (8,17,…) PDF'siz; 3 ve 4 aynı fatura numarası ----
const TODAY = "2026-12-08";
const addDays = (iso, n) => { const d = new Date(iso + "T00:00:00Z"); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); };
const daysBetween = (a, b) => Math.round((new Date(b + "T00:00:00Z") - new Date(a + "T00:00:00Z")) / 86400000);
const uuidOf = (i) => `00000000-0000-4000-8000-${String(i).padStart(12, "0")}`;
const DB = Array.from({ length: daysBetween("2026-01-01", TODAY) + 1 }, (_, i) => ({
  uuid: uuidOf(i), invoice_no: i === 4 ? "TST2026000000103" : `TST2026${String(100 + i).padStart(9, "0")}`,
  issue_date: addDays("2026-01-01", i), received_at: addDays("2026-01-01", i) + "T10:35:00", sender_name: "Şirket Ünvanı Ğ.Ü.Ş. " + i, sender_tax_id: "175043" + String(5000 + i),
  amount: 1000 + i, currency: i % 7 === 0 ? "USD" : "TRY", profile: "TEMELFATURA", invoice_type: "SATIS", response: null, status: "SUCCEED",
  has_pdf: i % 9 !== 8,
  processed_wolvox_no: i % 3 === 0 ? "AF" + i : null, processed_at: i % 3 === 0 ? "2026-12-01T09:00:00" : null, in_wolvox: i % 5 === 0 && i % 3 !== 0,
}));
const inRange = (f, t) => DB.filter((x) => x.issue_date >= f && x.issue_date <= t).sort((a, b) => b.issue_date.localeCompare(a.issue_date));
const isDone = (x) => !!(x.processed_wolvox_no || x.in_wolvox);
const idxOf = (uuid) => parseInt(String(uuid).slice(-12), 10);
const pagesOf = (uuid) => (idxOf(uuid) % 4 === 0 ? 2 : 1);
const widthOf = (uuid) => 100 + idxOf(uuid);
const pdfCache = new Map();
async function makePdf(uuid) {   // gerçek (geçerli) PDF: fatura başına pagesOf sayfa, genişlik widthOf → birleşik dosyada sıra/sayfa sayısı doğrulanır
  if (!pdfCache.has(uuid)) {
    const d = await PDFDocument.create();
    for (let i = 0; i < pagesOf(uuid); i++) d.addPage([widthOf(uuid), 140]);
    pdfCache.set(uuid, Buffer.from(await d.save()));
  }
  return pdfCache.get(uuid);
}
const expectedWidths = (items) => items.flatMap((x) => Array(pagesOf(x.uuid)).fill(widthOf(x.uuid)));
const widthsOf = async (buf) => (await PDFDocument.load(buf)).getPages().map((p) => Math.round(p.getWidth()));
const DEF_FROM = addDays(TODAY, -29);   // "Son 30 gün"
const chunkSizes = (n) => { const a = []; for (let i = 0; i < n; i += 10) a.push(Math.min(10, n - i)); return a; };

(async () => {
  const srv = await serve();
  const base = "http://127.0.0.1:" + srv.address().port;
  const browser = await chromium.launch();
  let failures = 0;
  const check = (name, fn) => fn().then(() => console.log("  ✓ " + name)).catch((e) => { failures++; console.log("  ✗ " + name + "\n    " + String(e.message).split("\n").slice(0, 6).join("\n    ")); });

  async function open(width, scenario = {}) {
    const ctx = await browser.newContext({ viewport: { width, height: 900 }, acceptDownloads: true });
    const page = await ctx.newPage();
    const pdfCalls = [], listCalls = [], errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    page.on("console", (m) => { if (/Content Security Policy|violates the following|integrity/i.test(m.text())) errors.push("CSP/SRI: " + m.text()); });
    await page.route("**/web/api/**", async (route) => {
      const req = route.request(), url = new URL(req.url());
      const api = url.pathname.replace(/^.*\/web\/api/, "");
      const json = (o, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(o) });
      if (api === "/me") return json({ username: "t", display_name: "Test Kullanıcı", target: "test", dry_run: true, write_allowed: false, e_belge: false, ai: false, today: TODAY, max_backdate_days: 7 });
      if (api === "/csrf") return json({ token: "t" });
      if (api === "/companies") return json({ multi: false, companies: [] });
      if (api === "/incoming") {
        const f = url.searchParams.get("from"), t = url.searchParams.get("to");
        listCalls.push([f, t]);
        if (scenario.listDelay) await new Promise((r) => setTimeout(r, scenario.listDelay));
        if (daysBetween(f, t) + 1 > 93) return json({ error_code: "VALIDATION_ERROR", errors: ["Gelen faturalarda en fazla 93 günlük aralık listelenir."] });
        if (scenario.failFrom && scenario.failFrom.includes(f)) return json({ error_code: "EDM_ERROR", errors: ["EDM'ye ulaşılamadı ya da gelen faturalar okunamadı; biraz sonra tekrar deneyin."] });
        const items = inRange(f, t);
        return json({ from: f, to: t, count: items.length, total_tl: 0, other_currencies: 0, items, warnings: [] });
      }
      if (api === "/incoming/pdfs") {
        const uuids = JSON.parse(req.postData()).uuids;
        pdfCalls.push(uuids);
        if (scenario.pdfDelay) await new Promise((r) => setTimeout(r, scenario.pdfDelay));
        if (scenario.pdfFailAll) return json({ error_code: "EDM_ERROR", errors: ["EDM'ye ulaşılamadı; biraz sonra tekrar deneyin."] });
        return json({ items: await Promise.all(uuids.map(async (u) => u === scenario.badUuid
          ? { uuid: u.toUpperCase(), file_name: null, pdf: null, error: "EDM'de bu faturanın PDF'i bulunamadı." }
          : u === scenario.corruptUuid
            ? { uuid: u.toUpperCase(), file_name: u + ".pdf", pdf: Buffer.from("bu bir PDF degil").toString("base64"), error: null }
            : { uuid: u.toUpperCase(), file_name: u + ".pdf", pdf: (await makePdf(u)).toString("base64"), error: null })) });
      }
      return json({});
    });
    await page.goto(base + "/index.html#gelen-faturalar");
    await page.waitForSelector("#g-list .incoming-table tbody tr");
    return { ctx, page, pdfCalls, listCalls, errors };
  }
  const bar = (page) => ({ count: page.locator("#g-list .bulk-count"), all: page.locator(".bulk-bar input[type=checkbox]"), pdf: page.locator(".bulk-actions .btn-primary"),
    clear: page.locator(".bulk-actions .btn-ghost").first(), cancel: page.locator(".bulk-actions .btn-ghost").nth(1), msg: page.locator("#g-list .bulk-msg") });
  const boxes = (page) => page.locator("#g-list input.sel-box");
  const heading = (page) => page.locator("#g-summary h2");
  const settled = (page) => page.waitForFunction(() => !document.querySelector("#g-list .spinner") && document.querySelector("#g-summary h2, #g-warnings .alert, #g-list .list-empty"));
  const headingIs = (page, text) => page.waitForFunction((t) => document.querySelector("#g-summary h2")?.textContent === t, text);
  const rowsCount = (page) => page.locator("#g-list .incoming-table tbody tr").count();
  const countsOf = async (page) => ({ all: +(await page.locator("#g-count-all").innerText()), todo: +(await page.locator("#g-count-todo").innerText()), done: +(await page.locator("#g-count-done").innerText()) });

  const def = inRange(DEF_FROM, TODAY), defPdf = def.filter((x) => x.has_pdf);

  console.log("Filtre çubuğu: tarih hapı, hazır aralıklar, liste türü, arama (1280)");
  {
    const { ctx, page, listCalls, errors } = await open(1280);
    await check("açılışta son 30 gün tek istekle okunur; sayılar ve özet doğru", async () => {
      assert.deepStrictEqual(listCalls, [[DEF_FROM, TODAY]]);
      assert.strictEqual(await page.inputValue("#g-from"), DEF_FROM); assert.strictEqual(await page.inputValue("#g-to"), TODAY);
      assert.strictEqual(await heading(page).innerText(), def.length + " gelen fatura");
      assert.deepStrictEqual(await countsOf(page), { all: def.length, todo: def.filter((x) => !isDone(x)).length, done: def.filter(isDone).length });
      assert.ok(await page.locator("#g-presets button[data-range='30']").evaluate((b) => b.classList.contains("active")));
      assert.strictEqual(await page.locator("#g-filter button[type=submit]").count(), 0);   // "Listele" düğmesi yok
    });
    if (SHOTS) await page.screenshot({ path: path.join(SHOTS, "filtre-1280.png") });
    if (SHOTS) { await page.setViewportSize({ width: 1600, height: 900 }); await page.screenshot({ path: path.join(SHOTS, "filtre-1600.png") }); await page.setViewportSize({ width: 1280, height: 900 }); }

    await check("tarih değişince liste kendiliğinden yenilenir (geçmiş bir hafta)", async () => {
      listCalls.length = 0;
      await page.fill("#g-from", "2026-03-02"); await page.waitForFunction(() => true);
      await page.fill("#g-to", "2026-03-08");
      await headingIs(page, "7 gelen fatura");
      assert.deepStrictEqual(listCalls.at(-1), ["2026-03-02", "2026-03-08"]);
      const first = await page.locator("#g-list tbody tr:first-child td.date strong").innerText();
      assert.match(first, /08\.03\.2026/);   // en yeni önde
      assert.strictEqual(await page.locator("#g-presets button.active").count(), 0);   // hazır aralık değil
    });

    await check("Son 90 gün: 62 + 28 günlük iki dilim, tek birleşik liste", async () => {
      listCalls.length = 0;
      await page.click("#g-presets button[data-range='90']");
      const from = addDays(TODAY, -89), exp = inRange(from, TODAY);
      await headingIs(page, exp.length + " gelen fatura");
      assert.strictEqual(listCalls.length, 2);
      assert.deepStrictEqual(listCalls[0], [addDays(TODAY, -61), TODAY]);        // en yeni dilim önce
      assert.deepStrictEqual(listCalls[1], [from, addDays(TODAY, -62)]);          // çakışma yok
      assert.strictEqual(await rowsCount(page), exp.length);
    });

    await check("Bu yıl: 6 dilim (≤62 gün, kesintisiz, çakışmasız), tüm yıl sıralı listelenir, ilerleme yazılır", async () => {
      const ctx2 = await open(1280, { listDelay: 350 });
      const p = ctx2.page;
      ctx2.listCalls.length = 0;
      await p.click("#g-presets button[data-range='year']");
      await p.waitForFunction(() => /\d\/6/.test(document.querySelector("#g-list .row.muted")?.textContent || ""));
      await headingIs(p, DB.length + " gelen fatura");
      const calls = ctx2.listCalls;
      assert.strictEqual(calls.length, 6);
      assert.strictEqual(calls[0][1], TODAY); assert.strictEqual(calls.at(-1)[0], "2026-01-01");
      for (let i = 0; i < calls.length; i++) {
        assert.ok(daysBetween(calls[i][0], calls[i][1]) + 1 <= 62, "dilim 62 günü aşıyor: " + calls[i]);
        if (i) assert.strictEqual(addDays(calls[i][1], 1), calls[i - 1][0], "dilimler kesintisiz/çakışmasız değil");
      }
      assert.strictEqual(await rowsCount(p), DB.length);
      const dates = await p.locator("#g-list tbody tr td.date strong").allInnerTexts();
      const iso = dates.map((d) => d.split(".").reverse().join("-"));
      assert.deepStrictEqual(iso, [...iso].sort().reverse());   // tarihe göre azalan
      assert.strictEqual(new Set(await p.locator("#g-list tbody tr td.no strong").allInnerTexts()).size, DB.length - 1);   // yinelenen fatura numarası tek satıra inmez
      await ctx2.ctx.close();
    });

    await check("1 yılı aşan aralık: açıklayıcı hata, EDM'ye istek gitmez", async () => {
      listCalls.length = 0;
      await page.fill("#g-from", "2025-01-01"); await page.fill("#g-to", "2026-12-08");
      await page.waitForFunction(() => /En fazla 1 yıllık/.test(document.querySelector("#g-error").textContent));
      assert.strictEqual(listCalls.length, 0);
      await page.fill("#g-from", "2026-12-09");
      await page.waitForFunction(() => /bitiş tarihinden sonra olamaz/.test(document.querySelector("#g-error").textContent));
    });

    await check("liste türü: Alışa işlenecek / İşlenmiş sayıları tutarlı, özet 'N / M' yazar, süzgeç sunucuya gitmez", async () => {
      await page.click("#g-presets button[data-range='30']");
      await headingIs(page, def.length + " gelen fatura");
      listCalls.length = 0;
      const c = await countsOf(page);
      assert.strictEqual(c.todo + c.done, c.all);
      await page.click("#g-view button[data-v='todo']");
      await headingIs(page, c.todo + " / " + c.all + " gelen fatura");
      assert.strictEqual(await rowsCount(page), c.todo);
      assert.strictEqual(await page.locator("#g-list tbody .processed-tag").count(), 0);   // hiçbiri işlenmiş değil
      await page.click("#g-view button[data-v='done']");
      await headingIs(page, c.done + " / " + c.all + " gelen fatura");
      assert.strictEqual(await rowsCount(page), c.done);
      assert.strictEqual(await page.locator("#g-list tbody .processed-tag").count(), c.done);
      await page.click("#g-view button[data-v='all']");
      await headingIs(page, c.all + " gelen fatura");
      assert.strictEqual(listCalls.length, 0);
      assert.strictEqual(await page.locator("#g-view button.active").getAttribute("data-v"), "all");
    });

    await check("arama: fatura no, gönderen (Türkçe harf farkı gözetilmez), VKN; sayılar aramaya göre; eşleşme yoksa açıklama", async () => {
      listCalls.length = 0;
      const target = def[3];
      await page.fill("#g-q", target.invoice_no);
      await headingIs(page, "1 / " + def.length + " gelen fatura");
      assert.strictEqual(await rowsCount(page), 1);
      assert.deepStrictEqual(await countsOf(page), { all: 1, todo: isDone(target) ? 0 : 1, done: isDone(target) ? 1 : 0 });
      await page.fill("#g-q", "SIRKET UNVANI GUS " + target.sender_name.split(" ").pop());   // Ş→S, İ→I, Ğ→G, Ü→U
      await headingIs(page, "1 / " + def.length + " gelen fatura");
      await page.fill("#g-q", target.sender_tax_id);
      await headingIs(page, "1 / " + def.length + " gelen fatura");
      await page.fill("#g-q", "yok-boyle-bir-fatura");
      await page.waitForSelector("#g-list .list-empty");
      assert.match(await page.locator("#g-list .list-empty").innerText(), /Süzgece uyan/);
      await page.fill("#g-q", "");
      await headingIs(page, def.length + " gelen fatura");
      assert.strictEqual(listCalls.length, 0);   // arama sunucuya gitmez
    });
    await check("sayfa hatası yok", async () => assert.deepStrictEqual(errors, []));
    await ctx.close();
  }

  console.log("Kısmi hata ve yeniden giriş");
  {
    const failFrom = [addDays(TODAY, -61 - 62)];   // 2. dilimin başlangıcı
    const { ctx, page, listCalls } = await open(1280, { failFrom });
    await check("bir dilim okunamazsa kalan liste gelir, eksik aralık uyarıda yazar", async () => {
      await page.click("#g-presets button[data-range='year']");
      await page.waitForSelector("#g-warnings .alert-warn");
      const w = await page.locator("#g-warnings").innerText();
      assert.match(w, /Şu aralıklar okunamadı/);
      assert.match(w, /EDM'ye ulaşılamadı/);
      const total = await rowsCount(page);
      assert.ok(total > 0 && total < DB.length, "kısmi liste: " + total);
    });
    await check("uzun aralıkta başka sayfadan dönüşte yeniden okunmaz; eksik liste ise yeniden okunur", async () => {
      // eksik okunmuş liste "yeni okundu" sayılmaz → dönüşte yeniden denenir
      listCalls.length = 0;
      await page.evaluate(() => { location.hash = "#bos"; });
      await page.waitForTimeout(100);
      await page.evaluate(() => { location.hash = "#gelen-faturalar"; });
      await page.waitForFunction(() => document.querySelector("#g-list tbody tr") || document.querySelector("#g-list .spinner"));
      assert.ok(listCalls.length > 0, "eksik liste yeniden okunmalıydı");
    });
    await ctx.close();
  }
  {
    const { ctx, page, listCalls } = await open(1280);
    await check("tam okunmuş uzun aralık: dönüşte (2 dk içinde) yeniden okunmaz; 30 günlük aralık her gelişte tazelenir", async () => {
      await page.click("#g-presets button[data-range='year']");
      await headingIs(page, DB.length + " gelen fatura");
      listCalls.length = 0;
      await page.evaluate(() => { location.hash = "#bos"; });
      await page.waitForTimeout(100);
      await page.evaluate(() => { location.hash = "#gelen-faturalar"; });
      await page.waitForTimeout(400);
      assert.strictEqual(listCalls.length, 0);
      assert.strictEqual(await rowsCount(page), DB.length);
      await page.click("#g-presets button[data-range='30']");
      await headingIs(page, def.length + " gelen fatura");
      listCalls.length = 0;
      await page.evaluate(() => { location.hash = "#bos"; });
      await page.waitForTimeout(100);
      await page.evaluate(() => { location.hash = "#gelen-faturalar"; });
      await page.waitForFunction(() => document.querySelector("#g-list tbody tr"));
      assert.strictEqual(listCalls.length, 1);
    });
    await ctx.close();
  }
  {
    const sc = {};
    const { ctx, page, listCalls } = await open(1280, sc);
    await check("üst üste iki dilim başarısız: durur (kalan dilimler denenmez), okunanlar listelenir, okunamayan aralıklar yazılır", async () => {
      sc.failFrom = [addDays(TODAY, -123), addDays(TODAY, -185)];   // yıllık aralığın 2. ve 3. dilimi
      listCalls.length = 0;
      await page.click("#g-presets button[data-range='year']");
      await page.waitForSelector("#g-warnings .alert-warn");
      assert.strictEqual(listCalls.length, 3);   // 4., 5. ve 6. dilim denenmedi
      const w = await page.locator("#g-warnings").innerText();
      assert.match(w, /Şu aralıklar okunamadı/);
      assert.strictEqual(await rowsCount(page), inRange(addDays(TODAY, -61), TODAY).length);
    });
    await check("tüm dilimler başarısızsa liste yerine hata gösterilir", async () => {
      sc.failFrom = [addDays(TODAY, -61), addDays(TODAY, -89)];
      await page.click("#g-presets button[data-range='90']");
      await page.waitForSelector("#g-warnings .alert-error");
      assert.match(await page.locator("#g-warnings").innerText(), /EDM'ye ulaşılamadı/);
      assert.strictEqual(await rowsCount(page), 0);
      assert.strictEqual(await page.locator("#g-summary h2").count(), 0);
    });
    await ctx.close();
  }

  console.log("Toplu PDF (1280): tek PDF dosyasında birleştirme");
  {
    const { ctx, page, pdfCalls, errors } = await open(1280);
    const b = bar(page);
    await check("yalnızca PDF'i olan satırlarda onay kutusu var; çubuk sayısı doğru", async () => {
      assert.strictEqual(await boxes(page).count(), defPdf.length);
      assert.match(await page.locator(".bulk-bar .check-line").innerText(), new RegExp("Tümünü seç \\(" + defPdf.length + "\\)"));
      assert.strictEqual(await b.count.innerText(), "Toplu PDF için fatura seçin");
      assert.ok(await b.pdf.isDisabled());
      assert.strictEqual(await b.pdf.innerText(), "Seçilenleri tek PDF indir");
    });
    await check("seçim sayacı, kısmi seçim durumu ve satır vurgusu", async () => {
      await boxes(page).nth(0).check(); await boxes(page).nth(2).check();
      assert.strictEqual(await b.count.innerText(), "2 fatura seçili");
      assert.strictEqual(await b.all.evaluate((e) => e.indeterminate), true);
      assert.strictEqual(await page.locator("#g-list tr.selected").count(), 2);
    });
    await check("2 fatura: tek istek, dosya adı aralıkla, TEK PDF'te ardışık sayfalar (liste sırası)", async () => {
      const [dl] = await Promise.all([page.waitForEvent("download"), b.pdf.click()]);
      assert.strictEqual(dl.suggestedFilename(), `gelen-faturalar_${DEF_FROM}_${TODAY}.pdf`);
      const buf = fs.readFileSync(await dl.path());
      assert.strictEqual(buf.subarray(0, 5).toString(), "%PDF-");
      const want = expectedWidths([defPdf[0], defPdf[2]]);
      assert.deepStrictEqual(await widthsOf(buf), want);
      assert.strictEqual(pdfCalls.length, 1);
      await page.waitForFunction((t) => document.querySelector("#g-list .bulk-msg").textContent.includes(t), "2 fatura tek PDF olarak indirildi (" + want.length + " sayfa)");
      assert.ok(await page.evaluate(() => typeof window.PDFLib === "object"), "pdf-lib yüklenmedi (CSP/SRI)");
    });
    await check("Tümünü seç: parçalar 10'arlı, tek PDF, tüm faturalar liste sırasıyla", async () => {
      pdfCalls.length = 0;
      await b.all.check();
      assert.strictEqual(await b.count.innerText(), defPdf.length + " fatura seçili");
      const [dl] = await Promise.all([page.waitForEvent("download"), b.pdf.click()]);
      const buf = fs.readFileSync(await dl.path());
      assert.deepStrictEqual(pdfCalls.map((c) => c.length), chunkSizes(defPdf.length));
      assert.deepStrictEqual(await widthsOf(buf), expectedWidths(defPdf));
    });
    await check("süzgeç seçimi budar: yalnızca görünen faturalar birleşir; 'Tümünü seç' görünenleri seçer", async () => {
      pdfCalls.length = 0;
      await b.all.check();
      await page.click("#g-view button[data-v='todo']");
      const todoPdf = defPdf.filter((x) => !isDone(x));
      await headingIs(page, def.filter((x) => !isDone(x)).length + " / " + def.length + " gelen fatura");
      // görünmeyen (işlenmiş) faturalar seçimden düşer: sayaç yalnızca görünen PDF'li faturaları sayar
      assert.strictEqual(await bar(page).count.innerText(), todoPdf.length + " fatura seçili");
      const [dl] = await Promise.all([page.waitForEvent("download"), bar(page).pdf.click()]);
      assert.deepStrictEqual(await widthsOf(fs.readFileSync(await dl.path())), expectedWidths(todoPdf));
      await page.click("#g-view button[data-v='all']");
    });
    await check("Listele/aralık değişimi seçimi sıfırlar", async () => {
      await b.all.check();
      await page.click("#g-presets button[data-range='month']");
      await page.waitForFunction(() => document.querySelector("#g-list .bulk-count")?.textContent === "Toplu PDF için fatura seçin");
    });
    await check("sayfa hatası / CSP / SRI ihlali yok", async () => assert.deepStrictEqual(errors, []));
    await ctx.close();
  }
  {
    const bad = defPdf[5];
    const { ctx, page, errors } = await open(1280, { badUuid: bad.uuid });
    const b = bar(page);
    await check("PDF'i alınamayan fatura atlanır, kalanı tek PDF'te iner, uyarıda fatura no yazar", async () => {
      await b.all.check();
      const [dl] = await Promise.all([page.waitForEvent("download"), b.pdf.click()]);
      assert.deepStrictEqual(await widthsOf(fs.readFileSync(await dl.path())), expectedWidths(defPdf.filter((x) => x !== bad)));
      await page.waitForFunction(() => /1 fatura alınamadı/.test(document.querySelector("#g-list .bulk-msg").textContent));
      const msg = await b.msg.innerText();
      assert.ok(msg.includes(bad.invoice_no) && msg.includes("PDF'i bulunamadı"), msg);
    });
    await check("sayfa hatası yok", async () => assert.deepStrictEqual(errors, []));
    await ctx.close();
  }
  {
    const bad = defPdf[3];
    const { ctx, page, errors } = await open(1280, { corruptUuid: bad.uuid });
    const b = bar(page);
    await check("bozuk (PDF olmayan) dosya birleştirilemez ama kalanı iner; uyarıda fatura no yazar", async () => {
      await b.all.check();
      const [dl] = await Promise.all([page.waitForEvent("download"), b.pdf.click()]);
      assert.deepStrictEqual(await widthsOf(fs.readFileSync(await dl.path())), expectedWidths(defPdf.filter((x) => x !== bad)));
      await page.waitForFunction(() => /birleştirilemedi/.test(document.querySelector("#g-list .bulk-msg").textContent));
      const msg = await b.msg.innerText();
      assert.ok(msg.includes(bad.invoice_no) && msg.startsWith((defPdf.length - 1) + " fatura tek PDF olarak indirildi"), msg);
    });
    await check("sayfa hatası yok", async () => assert.deepStrictEqual(errors, []));
    await ctx.close();
  }
  {
    const { ctx, page, pdfCalls } = await open(1280, { pdfFailAll: true });
    const b = bar(page);
    await check("üst üste iki parça başarısız olunca durur, PDF üretilmez, hata gösterilir", async () => {
      await b.all.check();
      let downloaded = false; page.on("download", () => { downloaded = true; });
      await b.pdf.click();
      await page.waitForFunction(() => /PDF indirilemedi/.test(document.querySelector("#g-list .bulk-msg").textContent));
      assert.strictEqual(pdfCalls.length, 2);
      const msg = await b.msg.innerText();
      assert.ok(/durduruldu/.test(msg) && new RegExp((defPdf.length - 20) + " fatura denenmedi").test(msg) && /EDM'ye ulaşılamadı/.test(msg), msg);
      assert.strictEqual(downloaded, false);
      assert.ok(await b.pdf.isEnabled());
    });
    await ctx.close();
  }
  {
    const { ctx, page, pdfCalls } = await open(1280, { pdfDelay: 700 });
    const b = bar(page);
    await check("İptal: sürerken düğme kilitli + ilerleme gösterilir; iptalde PDF üretilmez", async () => {
      await b.all.check();
      let downloaded = false; page.on("download", () => { downloaded = true; });
      await b.pdf.click();
      assert.ok(await b.pdf.isDisabled());
      assert.match(await b.pdf.innerText(), new RegExp("Hazırlanıyor… \\d+/" + defPdf.length));
      assert.ok(await b.cancel.isVisible());
      assert.ok(await boxes(page).first().isDisabled());
      await b.cancel.click();
      await page.waitForFunction(() => /İptal edildi; PDF oluşturulmadı/.test(document.querySelector("#g-list .bulk-msg").textContent));
      assert.strictEqual(downloaded, false);
      assert.ok(pdfCalls.length < chunkSizes(defPdf.length).length);
      assert.ok(await b.pdf.isDisabled() === false);
      assert.ok(await b.cancel.isHidden());
    });
    await ctx.close();
  }

  console.log("Dar ekran (390)");
  {
    const { ctx, page, errors } = await open(390);
    const b = bar(page);
    await check("filtre çubuğu ve liste: yatay taşma yok; onay kutusu görünür; seçili satır vurgulu", async () => {
      await boxes(page).nth(1).check();
      assert.ok(await boxes(page).first().isVisible());
      for (const sel of ["#g-view", "#g-range .date-pill", "#g-q"]) assert.ok(await page.locator(sel).isVisible(), sel + " görünmüyor");
      const over = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      assert.ok(over <= 1, "yatay taşma: " + over + "px");
      assert.strictEqual(await page.locator("#g-list tr.selected").count(), 1);
      assert.ok(await b.pdf.isVisible());
    });
    if (SHOTS) await page.screenshot({ path: path.join(SHOTS, "mobil-390.png") });
    await check("sayfa hatası yok", async () => assert.deepStrictEqual(errors, []));
    await ctx.close();
  }

  await browser.close(); srv.close();
  console.log(failures ? failures + " denetim BAŞARISIZ" : "incoming (filtre + toplu PDF): tüm denetimler geçti");
  process.exit(failures ? 1 : 0);
})().catch((e) => { console.error(e); process.exit(1); });
