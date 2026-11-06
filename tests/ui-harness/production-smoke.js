// Üretim ekranı uçtan uca denemesi: gerçek arayüz + gerçek ProductionEndpoints/Service/Store (yalnızca WOLVOX sahte; bkz. README.md).
// Çalıştırma: önce UiHarness'i TAZE başlatın (bellek içi veri), sonra: node tests/ui-harness/production-smoke.js
// Ortam: KF_BASE (varsayılan http://127.0.0.1:8777), KF_SHOTS (ekran görüntüleri klasörü; varsayılan geçici klasör).
const { chromium } = require("playwright");
const fs = require("fs");
const os = require("os");
const path = require("path");

const BASE = process.env.KF_BASE || "http://127.0.0.1:8777";
const SHOTS = process.env.KF_SHOTS || path.join(os.tmpdir(), "kf-ui-shots");
fs.mkdirSync(SHOTS, { recursive: true });

const results = [];
let failures = 0;
const ok = (name, cond, extra = "") => { results.push((cond ? "✔ " : "✘ ") + name + (cond || !extra ? "" : "  → " + extra)); if (!cond) failures++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function boot(browser, user = "admin", width = 1280, height = 900) {
  const ctx = await browser.newContext({ viewport: { width, height }, extraHTTPHeaders: { "X-Test-User": user } });
  const page = await ctx.newPage();
  const errors = [];
  page.on("pageerror", (e) => errors.push("pageerror: " + e.message));
  page.on("console", (m) => { if (m.type() === "error") errors.push("console: " + m.text()); });
  page.on("dialog", (d) => { errors.push("dialog: " + d.message()); d.dismiss(); });
  await page.goto(BASE + "/#uretim");
  await page.waitForSelector("#app:not([hidden])", { timeout: 15000 });
  await page.waitForSelector("#pd-view:not([hidden])");
  await page.click('#pd-tabs button[data-v="requests"]');
  return { ctx, page, errors };
}

const body = (page) => page.locator("#pd-d-body");
const btn = (page, text) => body(page).locator("button", { hasText: text }).first();
const msg = (page) => page.locator("#pd-d-msg");

// ekrana sızan ham değer ("null", "undefined", "[object …]", "NaN") denetimi: tüm detay gövdesi
async function junk(page) {
  const t = await page.locator("#pd-d-body").innerText();
  const m = t.match(/\bnull\b|\bundefined\b|\[object|\bNaN\b/);
  return m ? m[0] + " … " + t.slice(Math.max(0, t.indexOf(m[0]) - 40), t.indexOf(m[0]) + 40).replace(/\s+/g, " ") : null;
}
async function expectMsg(page, text, name) {
  try { await page.waitForFunction((t) => document.getElementById("pd-d-msg").textContent.includes(t), text, { timeout: 8000 }); ok(name, true); }
  catch { ok(name, false, "mesaj: " + (await msg(page).innerText()).slice(0, 200)); }
  const j = await junk(page);
  if (j) ok(name + " [ekranda ham değer yok]", false, j);
}

async function pickFirst(page, input, text) {
  await input.fill(text);
  const r = page.locator("#pd-d-body .results .result").first();
  await r.waitFor({ timeout: 8000 });
  await r.click();
}

async function api(page, method, path, data) {
  const r = await page.request.fetch(BASE + "/web/api" + path, { method, data, headers: { "Content-Type": "application/json" } });
  return r.json();
}

async function newRequestThroughQuote(page, label) {
  await page.click("#pd-new");
  await page.waitForSelector("#pd-detail-wrap:not([hidden])");
  await pickFirst(page, body(page).getByPlaceholder("Cari adı, kodu ya da VKN ile arayın"), "acme");
  await pickFirst(page, body(page).getByPlaceholder("Mevcut ürün (stok kartı): ad, kod ya da barkod"), "mamul");
  await page.locator("label", { hasText: "Miktar *" }).locator("input").fill("10");
  await page.locator("label", { hasText: "Açıklama" }).locator("textarea").fill(label);
  await btn(page, "Talebi oluştur").click();
  await expectMsg(page, "kaydedildi", label + ": talep oluşturuldu");
  // teknik inceleme
  await body(page).getByPlaceholder("Teknik inceleme sonucu ve gerekçesi").fill("Üretilebilir; kalıp mevcut.");
  await btn(page, "İncelemeyi kaydet").click();
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Uygun: Üretilebilir"), null, { timeout: 8000 });
  ok(label + ": teknik inceleme talep detayında görünür", true);
  // maliyet (teklif fiyatından ayrı)
  await page.locator("label", { hasText: "Tahmini maliyet (₺) *" }).locator("input").fill("600");
  await btn(page, "Maliyeti kaydet").click();
  await page.locator("label", { hasText: "Birim fiyat *" }).locator("input").waitFor({ timeout: 8000 });
  await page.locator("label", { hasText: "Birim fiyat *" }).locator("input").fill("100");
  await btn(page, "Teklifi hazırla").click();
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Tahmini marj"), null, { timeout: 8000 });
  ok(label + ": maliyet ve teklif ayrı gösterilir (marj)", (await body(page).innerText()).includes("400,00"));
}

(async () => {
  const browser = await chromium.launch();
  let { ctx, page, errors } = await boot(browser);

  // ===== Senaryo A: reddedilen teklif =====
  await newRequestThroughQuote(page, "Senaryo A reddedilecek");
  await page.screenshot({ path: path.join(SHOTS, "a1-quote.png"), fullPage: true });
  await body(page).getByPlaceholder("Ret gerekçesi (ret için zorunlu)").fill("Fiyat yüksek bulundu");
  await btn(page, "Teklif reddedildi").click();
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Ret gerekçesi: Fiyat yüksek bulundu"), null, { timeout: 8000 });
  ok("A: ret gerekçesi kaydedilip gösterilir", true);
  ok("A: reddedilen talep ekranında ham değer yok", (await junk(page)) === null, String(await junk(page)));
  ok("A: reddedilen teklifte 'Siparişi ve iş emrini aç' düğmesi YOK", (await body(page).locator("button", { hasText: "Siparişi ve iş emrini aç" }).count()) === 0);
  let st = await api(page, "GET", "/__test/state");
  ok("A: sipariş / iş emri açılmadı", st.orders === 0 && st.work_orders === 0, JSON.stringify(st));
  // doğrudan istekle de açılamaz
  const reqList = await api(page, "GET", "/production/requests");
  const rejectedId = reqList.items.find((x) => x.status === "REJECTED").id;
  const direct = await api(page, "POST", `/production/requests/${rejectedId}/start-order`, {});
  ok("A: doğrudan start-order isteği QUOTE_REJECTED", direct.error_code === "QUOTE_REJECTED", JSON.stringify(direct.errors));
  await page.screenshot({ path: path.join(SHOTS, "a2-rejected.png"), fullPage: true });

  // ===== Senaryo B: kabul → iş emri → eksik malzeme → satın alma → kısmi kabul → üretim → kalite → sevkiyat → fatura → tahsilat → kapanış =====
  await api(page, "POST", "/__test/balance", { code: "HAM1", qty: 2 });   // gereken 5, mevcut 2
  await page.click("#pd-back"); await page.waitForSelector("#pd-list-wrap:not([hidden])");
  await newRequestThroughQuote(page, "Senaryo B tam akış");
  await btn(page, "Teklif kabul edildi").click();
  await btn(page, "Siparişi ve iş emrini aç").waitFor({ timeout: 8000 });
  ok("B: kabul sonrası 'Siparişi ve iş emrini aç' görünür", true);
  await btn(page, "Siparişi ve iş emrini aç").click();
  await page.waitForFunction(() => document.getElementById("pd-d-title").textContent.startsWith("IE-"), null, { timeout: 8000 });
  ok("B: iş emri açıldı (başlık IE-…)", true);
  st = await api(page, "GET", "/__test/state");
  ok("B: tam 1 sipariş ve 1 iş emri", st.orders === 1 && st.work_orders === 1, JSON.stringify(st));

  // plan: malzeme ekle
  await pickFirst(page, body(page).getByPlaceholder("Stok kodu, ad ya da barkod"), "ham madde 1");
  await body(page).getByLabel("Gereken miktar").fill("5");
  await page.locator("label", { hasText: "Planlanan başlangıç" }).locator("input").fill("2026-11-10");
  await page.locator("label", { hasText: "Planlanan bitiş" }).locator("input").fill("2026-11-20");
  await btn(page, "Planı kaydet").click();
  await expectMsg(page, "Plan kaydedildi", "B: plan kaydedildi");
  const matText = await body(page).locator(".pd-table").innerText();
  ok("B: stok tablosunda gereken/kullanılabilir/eksik", /Ham madde 1/.test(matText) && /\b3\b/.test(matText), matText.replace(/\s+/g, " ").slice(0, 200));
  await page.screenshot({ path: path.join(SHOTS, "b1-shortage.png"), fullPage: true });
  ok("B: aşama 'Malzeme eksik' ve geçişi engelleyen neden gösterilir", (await body(page).innerText()).includes("Malzeme eksik") && (await body(page).innerText()).includes("Geçişi engelleyen nedenler"));

  // eksikken üretime geçilemez
  await btn(page, "Üretimi başlat").click();
  await expectMsg(page, "eksik 3", "B: eksik varken üretim başlamaz (sunucu reddeder, eksik miktar yazar)");
  ok("B: durum hâlâ Açık (planlama)", (await body(page).innerText()).includes("Açık (planlama)"));

  // satın alma kaydı + kısmi kabul
  await page.locator("label", { hasText: "Sipariş miktarı" }).locator("input").fill("3");
  await body(page).getByPlaceholder("Tedarikçi cari kodu (isteğe bağlı)").fill("TED1");
  await btn(page, "Satın alma kaydı aç").click();
  await body(page).locator("button", { hasText: "Kabulü kaydet" }).waitFor({ timeout: 8000 });
  ok("B: satın alma kaydı açıldı", true);
  await body(page).getByPlaceholder("Kabul adedi").fill("1");
  await body(page).locator("button", { hasText: "Kabulü kaydet" }).click();
  await expectMsg(page, "Kabul kaydedildi", "B: kısmi kabul kaydedildi");
  let after = await body(page).innerText();
  ok("B: kısmi kabulden sonra kalan eksik 2", /Eksik[\s\S]*?\b2\b/.test(await body(page).locator(".pd-table").innerText()));
  await btn(page, "Üretimi başlat").click();
  await expectMsg(page, "eksik 2", "B: kısmi kabulle üretim hâlâ başlamaz");
  await body(page).getByPlaceholder("Kabul adedi").fill("2");
  await body(page).locator("button", { hasText: "Kabulü kaydet" }).click();
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Tamamen kabul"), null, { timeout: 8000 });
  ok("B: kalan kabulden sonra satın alma 'Tamamen kabul'", true);
  await page.screenshot({ path: path.join(SHOTS, "b2-received.png"), fullPage: true });
  await btn(page, "Üretimi başlat").click();
  await expectMsg(page, "Üretim başladı", "B: yeterli malzemeyle üretim başladı");
  ok("B: durum 'Üretimde'", (await body(page).innerText()).includes("Üretimde"));

  // üretim: tüketim + üretilen + ara kalite + tamamla
  await body(page).getByPlaceholder("Tüketilen adet").fill("5");
  await btn(page, "Tüketimi kaydet").click();
  await expectMsg(page, "Tüketim kaydedildi", "B: tüketim kaydedildi");
  await body(page).getByPlaceholder("Üretilen adet").fill("10");
  await btn(page, "Üretilen miktarı kaydet").click();
  await expectMsg(page, "Üretilen miktar kaydedildi", "B: üretilen miktar kaydedildi");
  const qcCard = page.locator("#pd-d-body .pd-card", { hasText: "Kalite kontrol" });
  await qcCard.locator("label", { hasText: "Uygun miktar" }).locator("input").fill("10");
  await qcCard.getByRole("button", { name: "Kontrolü kaydet" }).click();
  await expectMsg(page, "Kalite kaydı eklendi", "B: ara kalite kaydı eklendi");
  await btn(page, "Üretimi tamamla").click();
  await expectMsg(page, "Üretim tamamlandı", "B: üretim tamamlandı");
  ok("B: iş emrine bağlı stok hareketleri listelenir", (await body(page).innerText()).includes("Stok hareketleri (iş emrine bağlı)"));
  // final kalite: 9 uygun, 1 uygunsuz (neden zorunlu)
  const qc2 = page.locator("#pd-d-body .pd-card", { hasText: "Kalite kontrol" });
  await qc2.locator("label", { hasText: "Uygun miktar" }).locator("input").fill("9");
  await qc2.locator("label", { hasText: "Uygunsuz miktar" }).locator("input").fill("1");
  await qc2.getByRole("button", { name: "Kontrolü kaydet" }).click();
  await expectMsg(page, "neden", "B: uygunsuzlukta neden olmadan kayıt reddedilir");
  await qc2.locator("label", { hasText: "Açıklama" }).locator("input").fill("Yüzeyde çizik");
  await qc2.getByRole("button", { name: "Kontrolü kaydet" }).click();
  await expectMsg(page, "Kalite kaydı eklendi", "B: final kalite kaydı eklendi");
  const sevText = await body(page).innerText();
  ok("B: uygunsuz miktar sevkiyata kapalı olarak gösterilir", sevText.includes("Final kalite: uygunsuz (sevkiyata kapalı)"));
  await page.screenshot({ path: path.join(SHOTS, "b3-qc.png"), fullPage: true });

  // sevkiyat onayı (admin) → 10 onaylanamaz, 9 onaylanır
  const sc = page.locator("#pd-d-body .pd-card", { hasText: "Sevkiyat onayı ve sevkiyat" });
  await sc.locator("label", { hasText: "Onaylanan miktar" }).locator("input").fill("10");
  await sc.getByRole("button", { name: "Sevkiyatı onayla" }).click();
  await expectMsg(page, "aş", "B: uygun miktardan fazla onay reddedilir");   // 'aşamaz' / 'aşıyor'
  await sc.locator("label", { hasText: "Onaylanan miktar" }).locator("input").fill("9");
  await sc.getByRole("button", { name: "Sevkiyatı onayla" }).click();
  await expectMsg(page, "Sevkiyat onaylandı", "B: 9 adet sevkiyat onaylandı");
  // fatura kapısı: sevkiyat yokken kapalı
  const wos = await api(page, "GET", "/production/work-orders");
  const woId = wos.items[0].id;
  const detail = await api(page, "GET", "/production/work-orders/" + woId);
  const orderId = detail.order.id;
  const gate1 = await api(page, "POST", "/__test/invoice", { order_id: orderId });
  ok("B: sevkiyat kaydı yokken fatura kapısı kapalı", gate1.error_code === "NOT_ALLOWED", JSON.stringify(gate1));
  // sevkiyat: 10 kaydedilemez, 9 kaydedilir
  const ship = page.locator("#pd-d-body .pd-card", { hasText: "Sevkiyat onayı ve sevkiyat" });
  await ship.locator("label", { hasText: "Sevk edilen miktar" }).locator("input").fill("10");
  await ship.getByRole("button", { name: "Sevkiyatı kaydet" }).click();
  await expectMsg(page, "aş", "B: onaylanan miktardan fazla sevkiyat reddedilir");
  await ship.locator("label", { hasText: "Sevk edilen miktar" }).locator("input").fill("9");
  await ship.getByPlaceholder("Paketleme (ör. 2 koli, 1 palet)").fill("2 koli");
  await ship.getByRole("button", { name: "Sevkiyatı kaydet" }).click();
  await expectMsg(page, "Sevkiyat kaydedildi", "B: sevkiyat kaydedildi (paketleme ile)");
  // kısmi sevkiyat (9 / 10): fatura kartı uyarır, fatura sihirbazı sevk edilen miktarla dolar (9 × 100 × 1,20 = 1.080 ₺)
  const fcard = page.locator("#pd-d-body .pd-card").filter({ has: page.locator("h2", { hasText: "Fatura ve tahsilat" }) });
  ok("B: kısmi sevkiyatta fatura kartı uyarır", (await fcard.innerText()).includes("sevk edilen miktarla dolar"));
  await fcard.getByRole("button", { name: "Siparişi faturaya aktar" }).click();
  await page.waitForSelector("#wizard-view:not([hidden])", { timeout: 8000 });
  try { await page.waitForFunction(() => document.getElementById("wizard-view").textContent.includes("1.080,00"), null, { timeout: 8000 }); ok("B: fatura sihirbazı sevk edilen miktarla doldu (9 adet → 1.080,00 ₺)", true); }
  catch { ok("B: fatura sihirbazı sevk edilen miktarla doldu (9 adet → 1.080,00 ₺)", false, (await page.locator("#wizard-view").innerText()).replace(/\s+/g, " ").slice(0, 300)); }
  await page.evaluate(() => { location.hash = "#uretim"; });
  await page.waitForSelector("#pd-view:not([hidden])");
  await page.click('#pd-tabs button[data-v="requests"]');
  await page.click('#pd-tabs button[data-v="orders"]');
  await page.locator("#pd-list button", { hasText: "Aç" }).first().click();
  await page.waitForSelector("#pd-detail-wrap:not([hidden])");
  // fatura kapısı açık → faturalama (fatura sihirbazının etkisi) → tekrar faturalanamaz
  const gate2 = await api(page, "POST", "/__test/invoice", { order_id: orderId });
  ok("B: sevkiyattan sonra sipariş faturalanır", gate2.ok === true, JSON.stringify(gate2));
  const gate3 = await api(page, "POST", "/__test/invoice", { order_id: orderId });
  ok("B: aynı sipariş ikinci kez faturalanamaz", gate3.error_code === "NOT_ALLOWED", JSON.stringify(gate3));

  // tahsilat ve kapanış (iş emrini yeniden aç)
  await api(page, "POST", "/__test/collection", { amount: 500 });   // kısmi
  await page.click("#pd-back"); await page.waitForSelector("#pd-list-wrap:not([hidden])");
  await page.click('#pd-tabs button[data-v="orders"]');
  await page.locator("#pd-list button", { hasText: "Aç" }).first().click();
  await page.waitForSelector("#pd-detail-wrap:not([hidden])");
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Fatura ve tahsilat"), null, { timeout: 8000 });
  let fat = await body(page).innerText();
  ok("B: fatura ve tahsilat durumu iş emrinden görünür (fatura no, tahsilat yok)", /Fatura\s*PBE2026/.test(fat) && fat.includes("Tahsilat yok"), fat.replace(/\s+/g, " ").slice(0, 300));
  ok("B: bağlanmamış tahsilat aday olarak listelenir", fat.includes("Bu müşterinin bağlanmamış tahsilatları"));
  ok("B: tahsilat yokken kapatma yetkili onayı ister", fat.includes("Tam tahsilat şartı açık bir iş kararıdır"));
  await page.screenshot({ path: path.join(SHOTS, "b4-invoice-collection.png"), fullPage: true });
  // kısmi tahsilat bağla → 'Kısmi tahsilat'
  await body(page).locator("button", { hasText: "İş emrine bağla" }).first().click();
  await page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Kısmi tahsilat"), null, { timeout: 8000 });
  ok("B: bağlanan kısmi tahsilat durumu 'Kısmi tahsilat'", true);
  // onay kutusu / gerekçe olmadan kapatma reddedilir
  await btn(page, "İşi kapat").click();
  await expectMsg(page, "Tahsilat tamamlanmadı", "B: kısmi tahsilatta onay/gerekçe olmadan kapanmaz");
  await body(page).locator("label.check-line input[type=checkbox]").check();
  await body(page).getByPlaceholder("Gerekçe (zorunlu)").fill("Kalan bakiye 30 gün vadeli");
  await btn(page, "İşi kapat").click();
  await expectMsg(page, "İş kapatıldı", "B: yetkili onayı + gerekçe ile iş kapatıldı");
  ok("B: durum 'Kapalı' ve kapanış notu gösterilir", (await body(page).innerText()).includes("Tahsilat tamamlanmadan kapatıldı"));
  ok("B: kapalı iş emri ekranında ham değer yok", (await junk(page)) === null, String(await junk(page)));
  await page.screenshot({ path: path.join(SHOTS, "b5-closed.png"), fullPage: true });
  // durum geçmişi
  await body(page).locator("details summary").first().click();
  const hist = await body(page).innerText();
  ok("B: durum geçmişinde kullanıcı ve gerekçe var", hist.includes("Kapatıldı") && hist.includes("admin") && hist.includes("Kalan bakiye 30 gün vadeli"));

  // ===== Senaryo C: yetkisiz kullanıcı =====
  const op = await boot(browser, "operator");
  await op.page.click('#pd-tabs button[data-v="orders"]');
  await op.page.locator("#pd-list button", { hasText: "Aç" }).first().click();
  await op.page.waitForSelector("#pd-detail-wrap:not([hidden])");
  await op.page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("İşin kapatılması"), null, { timeout: 8000 });
  ok("C: kapalı iş emrinde yetkisiz kullanıcı için kapatma düğmesi yok", (await op.page.locator("#pd-d-body button", { hasText: "İşi kapat" }).count()) === 0);
  ok("C: yetkisiz kullanıcı ekranında ham değer yok", (await junk(op.page)) === null, String(await junk(op.page)));
  // doğrudan istekler sunucuda reddedilir
  const deny1 = await api(op.page, "POST", `/production/work-orders/${woId}/approve-shipment`, { client_id: "aaaaaaaaaaaaaaaaaaaa", qty: 1 });
  const deny2 = await api(op.page, "POST", `/production/work-orders/${woId}/close`, { reason: "x", acknowledge_partial: true });
  ok("C: yetkisiz kullanıcı sevkiyat onayı veremez (sunucu)", deny1.error_code === "NOT_AUTHORIZED", JSON.stringify(deny1.errors));
  ok("C: yetkisiz kullanıcı işi kapatamaz (sunucu)", deny2.error_code === "NOT_AUTHORIZED", JSON.stringify(deny2.errors));
  errors.push(...op.errors);
  await op.ctx.close();

  // ===== Senaryo D: yetkisiz kullanıcı aktif iş emrinde onay düğmesini pasif görür =====
  await api(page, "POST", "/__test/balance", { code: "HAM1", qty: 100 });
  await page.click("#pd-back"); await page.waitForSelector("#pd-list-wrap:not([hidden])");
  await newRequestThroughQuote(page, "Senaryo D yetki");
  await btn(page, "Teklif kabul edildi").click();
  await btn(page, "Siparişi ve iş emrini aç").click();
  await page.waitForFunction(() => document.getElementById("pd-d-title").textContent.startsWith("IE-"), null, { timeout: 8000 });
  const wo2 = (await api(page, "GET", "/production/work-orders")).items.find((x) => x.status === "OPEN").id;
  await api(page, "POST", `/production/work-orders/${wo2}/plan`, { depo: "MERKEZ", materials: [{ stock_code: "HAM1", required: 1 }] });
  await api(page, "POST", `/production/work-orders/${wo2}/start`, {});
  await api(page, "POST", `/production/work-orders/${wo2}/output`, { client_id: "dddddddddddddddd0001", qty: 10 });
  await api(page, "POST", `/production/work-orders/${wo2}/complete`, {});
  await api(page, "POST", `/production/work-orders/${wo2}/quality`, { client_id: "dddddddddddddddd0002", final: true, qty_ok: 10, qty_nok: 0 });
  const op2 = await boot(browser, "operator");
  await op2.page.click('#pd-tabs button[data-v="orders"]');
  await op2.page.locator("#pd-list .ct-sess", { hasText: "Senaryo D" }).first().locator("button", { hasText: "Aç" }).click().catch(async () => { await op2.page.locator("#pd-list button", { hasText: "Aç" }).first().click(); });
  await op2.page.waitForFunction(() => document.getElementById("pd-d-body").textContent.includes("Sevkiyat onayı"), null, { timeout: 8000 });
  const approveBtn = op2.page.locator("#pd-d-body button", { hasText: "Sevkiyatı onayla" });
  ok("D: yetkisiz kullanıcı onay ekranında ham değer yok", (await junk(op2.page)) === null, String(await junk(op2.page)));
  ok("D: yetkisiz kullanıcıda 'Sevkiyatı onayla' pasif ve uyarı var", (await approveBtn.isDisabled()) && (await op2.page.locator("#pd-d-body").innerText()).includes("yetkili kullanıcı gerektirir"));
  await op2.page.screenshot({ path: path.join(SHOTS, "d1-unauthorized.png"), fullPage: true });
  errors.push(...op2.errors);
  await op2.ctx.close();

  // ===== Senaryo E: dar ekran (mobil) taşma denetimi =====
  const mob = await boot(browser, "admin", 390, 800);
  await mob.page.click('#pd-tabs button[data-v="orders"]');
  await mob.page.locator("#pd-list button", { hasText: "Aç" }).first().click();
  await mob.page.waitForSelector("#pd-detail-wrap:not([hidden])");
  await mob.page.waitForFunction(() => document.getElementById("pd-d-body").textContent.length > 100);
  const overflow = await mob.page.evaluate(() => ({ sw: document.documentElement.scrollWidth, cw: document.documentElement.clientWidth }));
  ok("E: 390 px ekranda yatay taşma yok", overflow.sw <= overflow.cw + 1, JSON.stringify(overflow));
  await mob.page.screenshot({ path: path.join(SHOTS, "e1-mobile.png"), fullPage: true });
  errors.push(...mob.errors);
  await mob.ctx.close();

  // liste ekranı + filtre
  await page.click("#pd-back"); await page.waitForSelector("#pd-list-wrap:not([hidden])");
  await page.click('#pd-tabs button[data-v="requests"]');
  await page.screenshot({ path: path.join(SHOTS, "f1-list-requests.png"), fullPage: true });
  await page.click('#pd-status button[data-v="REJECTED"]');
  await sleep(500);
  const filtered = await page.locator("#pd-list .ct-sess").count();
  ok("F: durum filtresi (Teklif reddedildi) yalnızca reddedilenleri listeler", filtered === 1, "adet=" + filtered);
  await page.click('#pd-tabs button[data-v="orders"]');
  await page.click('#pd-status button[data-v="CLOSED"]');
  await sleep(500);
  ok("F: iş emri filtresi (Kapalı) 1 kayıt", (await page.locator("#pd-list .ct-sess").count()) === 1);

  ok("Konsol/sayfa hatası yok", errors.length === 0, errors.slice(0, 5).join(" | "));
  await browser.close();
  console.log(results.join("\n"));
  console.log(failures === 0 ? `\nHEPSİ GEÇTİ (${results.length})` : `\n${failures} BAŞARISIZ / ${results.length}`);
  process.exit(failures === 0 ? 0 : 1);
})().catch((e) => { console.log(results.join("\n")); console.error("BETİK HATASI:", e.message); process.exit(2); });
