// e-İrsaliye ekranları uçtan uca: gerçek arayüz + gerçek DespatchService / uçlar; cari / stok kartları ve EDM sahte (Program.cs).
// Çalıştırma: UiHarness'i TAZE başlatın, sonra: node tests/ui-harness/despatch-smoke.js   (KF_BASE, KF_SHOTS)
const { chromium } = require("playwright");
const fs = require("fs");
const os = require("os");
const path = require("path");

const BASE = process.env.KF_BASE || "http://127.0.0.1:8777";
const SHOTS = process.env.KF_SHOTS || path.join(os.tmpdir(), "kf-ui-shots");
fs.mkdirSync(SHOTS, { recursive: true });
const results = []; let failures = 0;
const ok = (name, cond, extra = "") => { results.push((cond ? "✔ " : "✘ ") + name + (cond || !extra ? "" : "  → " + extra)); if (!cond) failures++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const text = async (page, sel) => ((await page.locator(sel).first().textContent().catch(() => "")) || "");
async function waitText(page, sel, t) { try { await page.waitForFunction(([s, x]) => (document.querySelector(s)?.textContent || "").includes(x), [sel, t], { timeout: 10000 }); return true; } catch { return false; } }
async function download(page, click) { const [dl] = await Promise.all([page.waitForEvent("download", { timeout: 15000 }), click()]); const f = path.join(SHOTS, dl.suggestedFilename()); await dl.saveAs(f); return { name: dl.suggestedFilename(), head: fs.readFileSync(f).subarray(0, 5).toString() }; }

async function fill(page, edm) {
  await page.fill("#irs-customer-q", "ACME");
  await page.locator("#irs-customer-results .irs-option").first().click();
  await page.locator("#irs-lines .irs-line input[aria-label='Ürün ara']").first().fill("Mamul");
  await page.locator("#irs-lines .irs-option").first().click();
  await page.locator("#irs-lines input[aria-label='Miktar']").first().fill("2,5");
  await page.fill("#irs-plate", "41 ABC 123");
  await page.fill("#irs-driver", "Ali Veli");
  await page.fill("#irs-driver-tc", "10000000146");
  if (edm) await page.check("#irs-edm");
  await page.click("#irs-save");
}

(async () => {
  const browser = await chromium.launch();
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 900 }, acceptDownloads: true, extraHTTPHeaders: { "X-Test-User": "admin" } });
  await ctx.addInitScript(() => { window.__prints = 0; window.print = () => { window.__prints++; window.__printed = document.getElementById("irs-print")?.textContent || ""; window.dispatchEvent(new Event("afterprint")); }; });
  const page = await ctx.newPage();
  const errors = [];
  page.on("pageerror", (e) => errors.push("pageerror: " + e.message));
  page.on("console", (m) => { if (m.type() === "error" && !/status of (423|403|404|400)/.test(m.text())) errors.push("console: " + m.text()); });
  page.on("dialog", (d) => { errors.push("dialog: " + d.message()); d.dismiss(); });

  await page.goto(BASE + "/index.html#irsaliye");
  await page.waitForSelector("#despatch-view:not([hidden])");
  ok("yeni irsaliye sayfası açıldı; menüde İrsaliye etkin", (await page.locator("#nav-despatches.active").count()) === 1);
  await page.waitForSelector("#irs-edm-wrap:not([hidden])");

  // boş formda hata iletileri
  await page.click("#irs-save");
  ok("boş form: cari ve plaka hataları sayfada", await waitText(page, "#irs-messages", "Cari seçilmedi") && (await text(page, "#irs-messages")).includes("plakası"));

  // 1) EDM'ye yüklemeden kes
  await fill(page, false);
  ok("irsaliye kesildi (yerel numara)", await waitText(page, "#irs-result", "İrsaliye kesildi: IRS-"), await text(page, "#irs-messages"));
  await page.screenshot({ path: path.join(SHOTS, "irsaliye-yeni.png"), fullPage: true });
  await page.locator("#irs-result button", { hasText: "Yazdır" }).click();
  await page.waitForFunction(() => window.__prints === 1);
  const printed = await page.evaluate(() => window.__printed);
  ok("taslak çıktıda alıcı, plaka ve miktar var", printed.includes("ACME LTD") && printed.includes("41ABC123") && printed.includes("2,5"), printed.slice(0, 200));
  ok("yazdırmadan sonra çıktı alanı kaldırıldı", (await page.locator("#irs-print").count()) === 0);

  // 2) EDM taslağı ile kes
  await page.locator("#irs-result button", { hasText: "Yeni irsaliye" }).click();
  await fill(page, true);
  ok("EDM taslaklı irsaliye EDM numarasını aldı", await waitText(page, "#irs-result", "IRS2026000000001"), await text(page, "#irs-result"));

  // 3) liste
  await page.locator("#irs-result button", { hasText: "İrsaliyeler" }).click();
  await page.waitForSelector("#dl-list .irs-item");
  ok("listede iki irsaliye", (await page.locator("#dl-list .irs-item").count()) === 2 && (await text(page, "#dl-summary")).includes("2 giden"), await text(page, "#dl-summary"));
  const edmRow = page.locator("#dl-list .irs-item", { hasText: "IRS2026000000001" });
  const localRow = page.locator("#dl-list .irs-item").filter({ hasNotText: "IRS2026000000001" });
  await page.screenshot({ path: path.join(SHOTS, "irsaliye-liste.png"), fullPage: true });
  const xml = await download(page, () => edmRow.locator("button", { hasText: "XML" }).click());
  ok("XML indirildi", xml.name.endsWith(".xml") && xml.head.startsWith("<") || xml.head.includes("<"), xml.name + " " + xml.head);
  const xlsx = await download(page, () => edmRow.locator("button", { hasText: "Excel" }).click());
  ok("Excel indirildi", xlsx.name.endsWith(".xlsx") && xlsx.head.startsWith("PK"), xlsx.name);
  const pdf = await download(page, () => edmRow.locator("button", { hasText: "PDF" }).click());
  ok("EDM PDF indirildi", pdf.head.startsWith("%PDF"), pdf.name + " " + (await text(page, "#dl-messages")));
  await edmRow.locator("input[type=checkbox]").check();
  const all = await download(page, () => page.click("#dl-bulk-pdf"));
  ok("toplu PDF tek dosya", all.head.startsWith("%PDF") && all.name.startsWith("irsaliyeler_"), all.name);
  await edmRow.locator("input[type=checkbox]").uncheck();

  // 4) düzenle (yalnızca EDM'ye yüklenmemiş)
  ok("EDM'ye yüklenen irsaliyede Düzenle yok", (await edmRow.locator("button", { hasText: "Düzenle" }).count()) === 0);
  await localRow.locator("button", { hasText: "Düzenle" }).click();
  await page.waitForSelector("#irs-banner:not([hidden])");
  await page.locator("#irs-lines input[aria-label='Miktar']").first().fill("4");
  await page.click("#irs-save");
  ok("düzenleme kaydedildi", await waitText(page, "#irs-result", "İrsaliye güncellendi"), await text(page, "#irs-messages"));

  // 5) faturaya aktar
  await page.locator("#irs-result button", { hasText: "İrsaliyeler" }).click();
  await page.waitForSelector("#dl-list .irs-item");
  for (const row of await page.locator("#dl-list .irs-item input[type=checkbox]").all()) await row.check();
  await page.click("#dl-bulk-invoice");
  await page.waitForSelector("#despatch-active:not([hidden])", { timeout: 10000 }).catch(() => {});
  ok("iki irsaliye fatura sihirbazına aktarıldı (bant)", (await page.locator("#despatch-active:not([hidden])").count()) === 1, await text(page, "#dl-messages"));
  await page.screenshot({ path: path.join(SHOTS, "irsaliye-faturaya.png"), fullPage: true });
  const wizard = await page.evaluate(() => ({ lines: window.__kfHost.state.lines.filter((l) => l.stock).map((l) => [l.stock.code, l.quantity]), despatches: window.__kfHost.state.despatches.length, step: window.__kfHost.state.step }));
  ok("aynı ürün toplandı (2,5 + 4 = 6,5), fiyat adımında", JSON.stringify(wizard.lines) === '[["MAMUL1",6.5]]' && wizard.despatches === 2 && wizard.step === 2, JSON.stringify(wizard));

  // 6) iptal + sil (iki tıkla onay)
  await page.evaluate(() => { location.hash = "#irsaliyeler"; });
  await page.waitForSelector("#dl-list .irs-item");
  const target = page.locator("#dl-list .irs-item").filter({ hasNotText: "IRS2026000000001" });
  await target.locator("button", { hasText: "İptal" }).click();
  await target.locator("button", { hasText: "İptali onayla" }).click();
  ok("irsaliye iptal edildi", await waitText(page, "#dl-list", "İptal"));
  await page.locator("#dl-list .irs-item.is-cancelled button", { hasText: "Sil" }).click();
  await page.locator("#dl-list .irs-item.is-cancelled button", { hasText: "Silmeyi onayla" }).click();
  await sleep(800);
  ok("iptal edilen silindi", (await page.locator("#dl-list .irs-item").count()) === 1);

  // 7) XML içe aktarma (indirilen XML, ikinci kez reddedilir)
  await page.locator("#dl-form ~ details summary").click();
  await page.selectOption("#dl-import-dir", "IN");
  await page.setInputFiles("#dl-import-file", path.join(SHOTS, xml.name));
  await page.click("#dl-import-btn");
  ok("XML gelen irsaliye olarak içe aktarıldı", await waitText(page, "#dl-summary", "1 gelen"), await text(page, "#dl-messages"));

  // 8) dar ekran
  await page.setViewportSize({ width: 390, height: 844 });
  await sleep(300);
  const over = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  ok("390 px: liste yatay taşmıyor", (await over()) <= 0, String(await over()));
  await page.screenshot({ path: path.join(SHOTS, "irsaliye-liste-390.png"), fullPage: true });
  await page.evaluate(() => { location.hash = "#irsaliye"; });
  await sleep(300);
  ok("390 px: form yatay taşmıyor", (await over()) <= 0, String(await over()));

  ok("konsol / sayfa hatası yok", errors.length === 0, errors.join(" | "));
  await browser.close();
  console.log(results.join("\n"));
  console.log(failures ? `\n${failures} denetim BAŞARISIZ` : `\nTümü geçti (${results.length})`);
  process.exit(failures ? 1 : 0);
})().catch((e) => { console.log(results.join("\n")); console.error(e); process.exit(1); });
