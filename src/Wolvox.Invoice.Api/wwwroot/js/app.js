"use strict";
// Kolay Fatura: 4 adımlı sihirbaz. Tüm metinler textContent ile yazılır (HTML enjeksiyonu yok); satır içi betik/stil yok (CSP).
(() => {
  const $ = (id) => document.getElementById(id);

  // Sunucu adresleri sayfadaki <meta> etiketlerinden: .NET "web/api", PHP "api.php?r=" (sorgu biçimi; her sunucuda çalışır)
  const meta = (name, def) => document.querySelector(`meta[name="${name}"]`)?.content || def;
  const CFG = { api: meta("kf-api", "/web/api"), login: meta("kf-login", "/login.html") };
  function apiUrl(path) {
    if (!CFG.api.endsWith("=")) return CFG.api + path;
    const i = path.indexOf("?");
    return CFG.api + encodeURIComponent(i < 0 ? path : path.slice(0, i)) + (i < 0 ? "" : "&" + path.slice(i + 1));
  }
  const money = new Intl.NumberFormat("tr-TR", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const num = new Intl.NumberFormat("tr-TR", { maximumFractionDigits: 4 });
  const price4 = new Intl.NumberFormat("tr-TR", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
  const TL = (n) => money.format(n) + " ₺";
  const AMT = (n, cur) => money.format(n) + (cur === "USD" ? " $" : " ₺");
  const rate4 = new Intl.NumberFormat("tr-TR", { minimumFractionDigits: 4, maximumFractionDigits: 4 });
  const trDate = (iso) => iso ? new Date(iso + "T00:00:00").toLocaleDateString("tr-TR", { day: "2-digit", month: "long", year: "numeric" }) : "—";

  const state = {
    me: null, csrf: null, step: 1, clientId: newClientId(),
    customer: null, customerCandidates: [], lines: [], date: null, note: "", closed: false,
    preview: null, submitted: false,
    priceCurrency: "TRY",   // girilen fiyatların para birimi
    docCurrency: null,      // e-belge para birimi; null → cari kartı
    rate: null,             // 1 $ = ? ₺ (kullanıcı düzeltebilir)
    rateInfo: null,         // WOLVOX son kuru {sell, date}
    sendToEdm: true,        // e-belge EDM'ye taslak yüklensin (kapalı: yalnızca WOLVOX, WOLVOX'tan gönderilir)
    lastInvoice: null,      // kesilen ve EDM'ye yüklenen fatura {externalId, name}: PDF önizle/indir
    recurring: null,        // periyodik plandan hazırlanan fatura {id, due, title}: kesilince plan ilerler
    sourceDoc: null,        // sipariş / tekliften hazırlanan fatura {id, no, type}: kesilince belge "Faturalandı" olur
    despatches: null,       // irsaliyeden hazırlanan fatura [{id, no}]: kesilince irsaliyeler faturaya bağlanır
    savedDraftId: null,     // Faturalar ekranında listelenen kalıcı taslak kimliği
  };

  // ---------- modüller (Ayarlar → Modül Ayarları; şirket başına) ----------
  // Durum açılışta BİR KEZ /me ile gelir (state.me.modules: [{key, name, routes, active}]) ve burada önbelleğe alınır; Modül Ayarları kaydedilince sunucunun
  // döndürdüğü yeni liste ile değiştirilir (sayfa yenilenmez). Pasif modül: menüden kalkar (.module-off), adresi elle yazılsa da sayfa açılmaz (route()),
  // sunucu uçları da 423 MODULE_INACTIVE döner (api() bunu yakalayıp menüyü günceller). Listede olmayan modül (eski sunucu / yeni eklenen) AKTİF sayılır.
  const modState = { byKey: new Map() };
  const moduleOn = (key) => { const m = modState.byKey.get(key); return !m || m.active !== false; };

  /** Rota (hash; ana sayfa için boş) hangi modüle ait; kayıtlı olmayan rota null. */
  function moduleOfRoute(hash) {
    const h = hash === "#" ? "" : hash || "";
    for (const m of modState.byKey.values()) if ((m.routes || []).includes(h)) return m;
    return null;
  }

  /** data-module taşıyan her öğe (menü bağlantıları, hızlı kısayollar, bantlar) modül pasifse gizlenir. hidden özniteliğine dokunulmaz (başka kodlar kullanır). */
  function applyModules() {
    for (const e of document.querySelectorAll("[data-module]")) e.classList.toggle("module-off", !moduleOn(e.dataset.module));
  }

  /** Yeni modül listesi (açılışta /me, kayıttan sonra sunucu yanıtı). Pasiften aktife dönen modülün açılışta atlanan yüklemeleri şimdi yapılır. */
  function setModules(list) {
    const before = new Map([...modState.byKey].map(([k, m]) => [k, m.active !== false]));
    modState.byKey = new Map((Array.isArray(list) ? list : []).filter((m) => m && m.key).map((m) => [m.key, m]));
    if (state.me) state.me.modules = [...modState.byKey.values()];
    applyModules();
    for (const key of ["fatura", "periyodik"])
      if (before.get(key) === false && moduleOn(key)) { if (key === "fatura") loadRecent(); else refreshRecurringBadge(); }
  }

  /** Sunucu 423 MODULE_INACTIVE döndü: modül bu oturum açıkken pasife alınmış → menüyü güncelle, açık sayfa o modülse açıklama paneline geç. */
  function noteModuleInactive(key) {
    const m = key && modState.byKey.get(key);
    if (!m || m.active === false) return;
    m.active = false;
    applyModules();
    if (state.me && moduleOfRoute(routeKey()) === m) route();
  }

  /** Menüdeki ilk aktif sayfanın adresi (ana sayfa pasifken açılış hedefi); hiçbiri yoksa Ayarlar (çekirdek modül, her zaman açık). */
  function firstActiveRoute() {
    for (const a of document.querySelectorAll("a.nav-btn[data-module]")) if (moduleOn(a.dataset.module)) return a.getAttribute("href");
    return "#ayarlar";
  }

  // ---------- para birimi ----------
  const tracksUsd = () => !!(state.customer && state.customer.currency === "$");
  const docCur = () => tracksUsd() ? (state.docCurrency || state.customer.default_document_currency || "TRY") : "TRY";
  const usesUsd = () => state.priceCurrency === "USD" || docCur() === "USD";
  // Kesilen e-belge EDM'ye taslak yüklenecek mi: sunucu ayarı (WOLVOX_EBELGE + EDM_SEND_ENABLED) ve kullanıcının anahtarı
  const edmUpload = () => !!(state.me && state.me.edm_upload) && state.sendToEdm;
  // Dolar kuru yalnızca TCMB döviz satış ya da elle (kullanıcı kararı 2026-10-07): WOLVOX kuru (DOVIZ_HAREKET) arayüzde
  // gösterilmez ve önerilmez (döviz kartındaki eski kuru yeniden yazıyor). Dolar takipli caride kur her zaman faturaya
  // gider (alış = satış = kur); kur yoksa 3. adım geçilmez.
  const tcmbSell = () => (state.rateInfo && state.rateInfo.tcmb && state.rateInfo.tcmb.sell > 0) ? state.rateInfo.tcmb.sell : null;
  const needsRate = () => usesUsd() || tracksUsd();

  async function ensureRate() {
    if (!state.rateInfo) {
      try { state.rateInfo = await api("/rate"); } catch { state.rateInfo = null; }
    }
    // Önerilen kur TCMB döviz satış; okunamazsa boş kalır, kullanıcı elle girer
    if (!(state.rate > 0)) state.rate = tcmbSell();
    renderCurrency();
  }

  /** İş Bankası banka satış satırı (bilgi; "İş Bankası kurunu kullan" ile seçilebilir). Okunamadıysa gösterilmez. */
  function isbankLine(current, use) {
    const ib = state.rateInfo && state.rateInfo.isbank && state.rateInfo.isbank.sell > 0 ? state.rateInfo.isbank : null;
    if (!ib) return null;
    const at = new Date(ib.at).toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" });
    return el("span", {}, "İş Bankası satış: ", el("strong", { text: rate4.format(ib.sell) }), " (" + at + " itibarıyla)",
      current === ib.sell ? " · kullanılıyor" : [" · ", el("button", { class: "btn-link", type: "button", text: "İş Bankası kurunu kullan",
        onclick: () => use(ib.sell) })]);
  }

  function rateBox() {
    const input = el("input", { inputmode: "decimal", value: state.rate > 0 ? rate4.format(state.rate) : "", "aria-label": "Kur",
      onchange: (e) => { state.rate = parseTr(e.target.value); state.preview = null; renderCurrency(); updateTotals(); } });
    const tc = state.rateInfo && state.rateInfo.tcmb && state.rateInfo.tcmb.sell > 0 ? state.rateInfo.tcmb : null;
    const meta = el("div", { class: "rate-meta" }, tc
      ? el("span", {}, "TCMB döviz satış: ", el("strong", { text: rate4.format(tc.sell) }), " (" + shortDate(tc.date) + ")",
          state.rate === tc.sell ? " · kullanılıyor" : [" · ", el("button", { class: "btn-link", type: "button", text: "TCMB kurunu kullan",
            onclick: () => { state.rate = tc.sell; state.preview = null; renderCurrency(); updateTotals(); } })])
      : el("span", { class: "stale", text: state.rateInfo ? "TCMB kuru alınamadı; güncel kuru elle girin." : "Kur yükleniyor…" }),
      isbankLine(state.rate, (v) => { state.rate = v; state.preview = null; renderCurrency(); updateTotals(); }));
    return el("div", { class: "rate-box" },
      el("label", {}, usesUsd() ? "Dolar kuru (1 $ = ₺)" : "Dolar kuru (carinin $ karşılığı için, 1 $ = ₺)",
        el("span", { class: "rate-input" }, input, el("span", { class: "muted", text: "₺" }))),
      meta);
  }

  function renderCurrency() {
    for (const b of document.querySelectorAll("#price-cur button")) b.classList.toggle("active", b.dataset.cur === state.priceCurrency);
    for (const b of document.querySelectorAll("#doc-cur button")) b.classList.toggle("active", b.dataset.cur === docCur());
    $("currency-box").hidden = !tracksUsd();
    $("doc-cur-hint").textContent = !tracksUsd() ? "" : docCur() === "USD"
      ? "e-Belge tutarları dolar olur; kur faturada yazar."
      : state.priceCurrency === "USD"
        ? "Fiyatları dolar girdiniz ama e-Belge TL kesilecek. Dolar cinsinden e-Fatura için \"$ USD belge\"yi seçin."
        : "e-Belge TL; carinin dolar karşılığı WOLVOX'ta izlenir.";
    const s2 = clear($("rate-slot-2")), s3 = clear($("rate-slot-3"));
    // "$ fiyat" ile "USD belge" ayrı seçimler: dolar fiyat TL'ye çevrilir, fatura TL kalır (kullanıcı geri bildirimi 2026-10-05)
    if (state.priceCurrency === "USD" && docCur() !== "USD")
      s2.append(el("div", { class: "alert alert-warn" }, tracksUsd()
        ? "Dolar fiyatlar kurla TL'ye çevrilir; fatura TL kesilir. Dolar cinsinden e-Fatura için 3. adımda \"$ USD belge\"yi seçin."
        : "Dolar fiyatlar kurla TL'ye çevrilir; fatura TL kesilir. Bu cari dolar takipli olmadığı için USD belge kesilemez."));
    if (state.priceCurrency === "USD") s2.append(rateBox());
    else if (docCur() === "USD") s3.append(rateBox());
    else if (tracksUsd()) s3.append(rateBox());   // TL fatura: carinin $ karşılığı bu kurla (WOLVOX kuru eski olabilir)
    renderSummary();
    renderOptions();
  }

  // ---------- seçenek çubuğu: EDM taslağı, fatura TL/USD, PDF ----------
  function renderOptions() {
    const me = state.me || {};
    // Eski sunucu edm_upload göndermez: anahtar gösterilmez (seçim sunucuya ulaşmaz, fatura yine yüklenirdi)
    const edmKnown = typeof me.edm_upload === "boolean";
    $("opt-edm-box").hidden = !me.e_belge || !edmKnown;
    const t = $("opt-edm");
    t.disabled = !me.edm_upload || state.submitted;
    t.checked = !!me.edm_upload && state.sendToEdm;
    // Tek satır: kapalıyken etiket "Yalnızca WOLVOX" olur (uyarı rengi); ayrıntı ipucunda ve ekran okuyucuda
    const off = !!me.edm_upload && !state.sendToEdm;
    $("opt-edm-label").classList.toggle("off", off);
    $("opt-edm-long").textContent = off ? "Yalnızca WOLVOX" : "EDM'ye taslak";
    $("opt-edm-short").textContent = off ? "WOLVOX" : "EDM";
    const edmHint = !me.edm_upload ? "EDM yüklemesi sunucuda kapalı; e-belge WOLVOX'tan gönderilir."
      : state.sendToEdm ? "Kesilince numaralı taslak EDM portalına yüklenir; GİB'e gönderimi portaldan yaparsınız."
      : "EDM'ye yüklenmez: fatura yalnızca WOLVOX'a yazılır, e-belgeyi WOLVOX'tan siz gönderirsiniz.";
    $("opt-edm-box").title = edmHint;
    $("opt-edm-desc").textContent = edmHint;

    // Fatura para birimi = e-belge para birimi; seçim fiyat girişini de aynı birime çeker (karma durum 2./3. adımda)
    const cur = docCur();
    for (const b of document.querySelectorAll("#inv-cur button")) {
      b.classList.toggle("active", b.dataset.cur === cur);
      b.disabled = state.submitted || (b.dataset.cur === "USD" && !tracksUsd());
    }
    $("inv-cur").title = !state.customer ? "USD fatura yalnızca dolar takipli caride."
      : !tracksUsd() ? (state.priceCurrency === "USD" ? "Fiyatlar $ girildi; fatura TL kesilir (cari dolar takipli değil)." : "Bu cari dolar takipli değil; fatura TL.")
      : cur === "USD" ? (state.priceCurrency === "USD" ? "Fiyatlar ve e-belge dolar." : "Fiyatlar ₺ girildi; e-belge dolar (kurla çevrilir).")
      : state.priceCurrency === "USD" ? "Fiyatlar $ girildi; e-belge TL (kurla çevrilir)." : "Fiyatlar ve e-belge TL.";

    const inv = state.lastInvoice;
    const pdfHint = inv ? (inv.name || "Fatura") + " · EDM'deki PDF görüntüsü"
      : state.submitted ? "Bu fatura EDM'ye yüklenmedi; PDF yok."
      : "PDF, fatura kesilip EDM'ye yüklenince açılır.";
    $("opt-pdf-box").title = pdfHint;   // devre dışı düğmede ipucu her tarayıcıda görünmez
    for (const id of ["pdf-view-btn", "pdf-dl-btn"]) {
      const b = $(id);
      if (!b.classList.contains("busy")) b.disabled = !inv;
    }
  }

  function setInvoiceCurrency(c) {
    if (state.submitted || (c === "USD" && !tracksUsd())) return;
    state.priceCurrency = c;
    if (tracksUsd()) state.docCurrency = c;
    state.preview = null;
    if (c === "USD") ensureRate();
    renderCurrency(); renderLines();
    if (state.step === 4) loadPreview();
  }

  function setSendToEdm(on) {
    state.sendToEdm = on;
    renderOptions();
    if (state.step === 4 && state.preview) loadPreview();   // önizlemedeki bilgi notu güncellensin
  }

  function setPriceCurrency(c) {
    if (state.priceCurrency === c) return;
    state.priceCurrency = c; state.preview = null;
    if (c === "USD") ensureRate();
    renderCurrency(); renderLines();
  }

  function setDocCurrency(c) {
    state.docCurrency = c; state.preview = null;
    if (c === "USD") ensureRate();
    renderCurrency();
  }

  // ---------- yardımcılar ----------
  function newClientId() {
    const b = new Uint8Array(16);
    crypto.getRandomValues(b);
    return Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
  }

  function el(tag, attrs, ...children) {
    const e = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v === null || v === undefined || v === false) continue;
      if (k === "class") e.className = v;
      else if (k === "text") e.textContent = v;
      else if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
      else if (k === "value") e.value = v;
      else if (k === "checked") e.checked = !!v;
      else e.setAttribute(k, v === true ? "" : v);
    }
    for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) e.append(c instanceof Node ? c : document.createTextNode(String(c)));
    return e;
  }

  function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); return node; }

  /** "1.250,50" → 1250.5; "1250.50" → 1250.5; "1,5" → 1.5 */
  function parseTr(s) {
    if (s === null || s === undefined) return null;
    s = String(s).trim().replace(/\s|₺|TL/gi, "");
    if (s === "") return null;
    if (s.includes(",")) s = s.replace(/\./g, "").replace(",", ".");
    else if ((s.match(/\./g) || []).length > 1) s = s.replace(/\./g, "");
    const n = Number(s);
    return Number.isFinite(n) ? n : null;
  }

  function round(n, d) { const f = 10 ** d; return Math.round((n + Number.EPSILON) * f) / f; }
  function debounce(fn, ms) { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; }
  function initials(name) {
    return (name || "?").replace(/[^\p{L}\p{N} ]/gu, " ").trim().split(/\s+/).slice(0, 2).map((w) => w[0]).join("").toLocaleUpperCase("tr-TR") || "?";
  }
  function docType(c) { return !c ? "—" : c.public_institution ? "e-Fatura (KAMU)" : c.e_invoice || "e-belge yok"; }

  // ---------- şirket (çok şirketli çalışma) ----------
  // Seçili şirket tarayıcıda saklanır ve her istekte X-Company olarak gider (PHP ve .NET aynı başlığı okur). Boş: sunucunun varsayılan şirketi.
  const COMPANY_KEY = "kf-company";
  let companyCode = "";
  try { companyCode = localStorage.getItem(COMPANY_KEY) || ""; } catch { /* gizli pencere: varsayılan şirket */ }
  const withCompany = (headers) => { if (companyCode) headers["X-Company"] = companyCode; return headers; };

  async function api(path, opts = {}, retried = false) {
    const init = { method: opts.method || "GET", credentials: "same-origin", headers: withCompany({}) };
    if (opts.body !== undefined) { init.headers["Content-Type"] = "application/json"; init.body = JSON.stringify(opts.body); }
    if (init.method !== "GET") {
      if (!state.csrf) await refreshCsrf();
      init.headers["X-CSRF-TOKEN"] = state.csrf;
    }
    const r = await fetch(apiUrl(path), init);
    if (r.status === 401) { location.replace(CFG.login); throw new Error("Oturum kapandı."); }
    if (r.status === 429) throw new Error("Çok fazla istek; biraz bekleyin.");
    const j = await r.json().catch(() => ({}));
    if (r.status === 400 && j.error_code === "CSRF" && !retried) { await refreshCsrf(); return api(path, opts, true); }
    if (r.status === 423 && j.error_code === "MODULE_INACTIVE") noteModuleInactive(j.module);   // modül pasife alınmış: menü güncellenir, hata metni olduğu gibi gösterilir
    if (!r.ok && !j.error_code) throw new Error("Sunucu hatası (" + r.status + ").");
    return j;
  }

  /** EDM'deki fatura PDF'i (taslak dahil). Son alınan saklanır: önizle + indir EDM'yi iki kez çağırmaz. */
  let pdfCache = null;   // {externalId, blob}
  async function fetchPdf(externalId) {
    if (pdfCache && pdfCache.externalId === externalId) return pdfCache.blob;
    // Gelen faturada anahtar doğrudan yol: "/incoming/<UUID>/pdf"
    const path = externalId.startsWith("/") ? externalId : "/invoices/" + encodeURIComponent(externalId) + "/pdf";
    const r = await fetch(apiUrl(path), { credentials: "same-origin", headers: withCompany({}) });
    if (r.status === 401) { location.replace(CFG.login); throw new Error("Oturum kapandı."); }
    if (!r.ok || !(r.headers.get("content-type") || "").includes("pdf")) {
      const j = await r.json().catch(() => ({}));
      throw new Error((j.errors && j.errors[0]) || "PDF alınamadı (" + r.status + ").");
    }
    const blob = new Blob([await r.arrayBuffer()], { type: "application/pdf" });
    pdfCache = { externalId, blob };
    return blob;
  }

  const pdfName = (externalId, name) => (name || externalId).replace(/[^\p{L}\p{N}._-]/gu, "_") + ".pdf";

  function saveBlob(blob, fileName) {
    const url = URL.createObjectURL(blob);
    const a = el("a", { href: url, download: fileName });
    document.body.append(a); a.click(); a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 30000);
  }

  /** PDF'i al ve işle; basılan düğme beklerken kilitlenir ("Hazırlanıyor…"). */
  async function withPdf(externalId, btn, fn) {
    const text = btn.querySelector("span") || btn;
    const old = text.textContent;
    btn.disabled = true; btn.classList.add("busy"); text.textContent = "Hazırlanıyor…";
    try { fn(await fetchPdf(externalId)); }
    catch (e) { alert(e.message); }
    finally { btn.disabled = false; btn.classList.remove("busy"); text.textContent = old; }
  }

  function downloadPdf(externalId, name, btn) {
    return withPdf(externalId, btn, (blob) => saveBlob(blob, pdfName(externalId, name)));
  }

  let pdfUrl = null;
  /** PDF önizleme penceresi (EDM fatura görüntüsü ve belge çıktısı ortak). printable: pencerede "Yazdır" düğmesi de gösterilir. */
  function showPdfDialog(blob, fileName, title, printable) {
    if (pdfUrl) URL.revokeObjectURL(pdfUrl);
    pdfUrl = URL.createObjectURL(blob);
    $("pdf-title").textContent = title;
    $("pdf-frame").src = pdfUrl;
    $("pdf-dialog-dl").onclick = () => saveBlob(blob, fileName);
    const pr = $("pdf-dialog-print");
    pr.hidden = !printable;
    pr.onclick = () => { try { $("pdf-frame").contentWindow.focus(); $("pdf-frame").contentWindow.print(); } catch { $("pdf-dialog-dl").click(); } };   // yazdırılamazsa indir
    $("pdf-dialog").showModal();
  }

  function previewPdf(externalId, name, btn) {
    return withPdf(externalId, btn, (blob) => showPdfDialog(blob, pdfName(externalId, name), (name || "Fatura") + " · EDM görüntüsü", false));
  }

  function closePdf() {
    $("pdf-dialog").close();
  }

  async function refreshCsrf() {
    const r = await fetch(apiUrl("/csrf"), { credentials: "same-origin" });
    state.csrf = (await r.json()).token;
  }

  /** Simge setinden (#i-…) SVG; satır içi stil yok (CSP). */
  function icon(name) {
    const NS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(NS, "svg");
    svg.setAttribute("class", "i");
    svg.setAttribute("aria-hidden", "true");
    const use = document.createElementNS(NS, "use");
    use.setAttribute("href", "#i-" + name);
    svg.append(use);
    return svg;
  }

  function badge(text, cls, iconName) {
    const b = el("span", { class: "badge " + (cls || "") });
    if (iconName) b.append(icon(iconName));
    b.append(document.createTextNode(text));
    return b;
  }
  function alerts(container, list, cls) { for (const m of list || []) container.append(el("div", { class: "alert " + cls }, el("div", {}, m))); }
  function empty(text) { return el("div", { class: "empty", text }); }
  /** Kesin eşleşme yok, benzerlik önerileri geldi: kullanıcı seçmeli (otomatik seçilmez). */
  function suggestHint(list) {
    return list && list.length && list[0].suggested
      ? el("div", { class: "suggest", text: "Tam eşleşme yok — bunu mu demek istediniz?" })
      : null;
  }

  // ---------- başlangıç ----------
  /** Şirket seçici (sağ üst). Tek şirketli sunucuda (ya da eski sunucuda) görünmez. Seçim değişince sayfa yenilenir (durum sıfırlanır). */
  async function loadCompanies() {
    let list = null;
    try { list = await api("/companies"); } catch { list = null; }
    if (!list || !Array.isArray(list.companies) || !list.multi || list.companies.length < 2) { companyCode = ""; return; }
    if (!list.companies.some((c) => c.code === companyCode)) companyCode = "";   // kayıtlı şirket artık yok → varsayılan
    const current = companyCode || list.default_company;
    const sel = $("company-select");
    sel.replaceChildren(...list.companies.map((c) => el("option", {
      value: c.code, text: c.code + " · " + c.name + (!c.available ? " (kullanılamıyor)" : c.read_only ? " (salt okunur)" : ""),
    })));
    sel.value = current;
    $("company-box").hidden = false;
    document.body.classList.add("multi-company");
    document.body.classList.toggle("company-alt", current !== list.default_company);
    sel.addEventListener("change", () => {
      companyCode = sel.value === list.default_company ? "" : sel.value;
      try { localStorage.setItem(COMPANY_KEY, companyCode); } catch { /* gizli pencere: yalnızca bu yüklemede */ }
      location.reload();
    });
  }

  async function init() {
    await loadCompanies();
    state.me = await api("/me");
    if (state.me.error_code) {
      // Oturum var ama fatura servisine ulaşılamıyor (PHP sürümü: geçit kapalı/erişilemez) → girişe döndürme, hatayı göster
      const e = new Error((state.me.errors && state.me.errors[0]) || "Fatura servisine ulaşılamadı.");
      e.backend = true;
      e.company = state.me.error_code === "UNKNOWN_COMPANY" || state.me.error_code === "COMPANY_UNAVAILABLE";
      throw e;
    }
    setModules(state.me.modules);   // modül durumu bir kez yüklenir (eski sunucu göndermezse hepsi aktif)
    if (state.me.company && state.me.company.name) {
      $("sum-company-dt").hidden = $("sum-company").hidden = false;
      $("sum-company").textContent = state.me.company.code + " · " + state.me.company.name;
    }
    await refreshCsrf();
    const name = state.me.display_name || state.me.username;
    $("user-name").textContent = name;
    $("user-avatar").textContent = initials(name);
    $("user-link").setAttribute("href", "#ayarlar");   // kullanıcı adı Ayarlar'ı açar (PHP: hesap/yönetim + Görünüm; .NET: yalnızca Görünüm)
    const b = $("env-badges");
    b.append(badge(state.me.target === "prod" ? "Canlı" : "Test ortamı", state.me.target === "prod" ? "badge-danger" : "badge-info", "shield"));
    if (state.me.dry_run || !state.me.write_allowed) b.append(badge("Prova modu · WOLVOX'a yazılmaz", "badge-warn", "alert"));
    if (state.me.e_belge) b.append(badge("e-Belge açık", "badge-ok", "check"));
    if (state.me.cert_days_left !== null && state.me.cert_days_left !== undefined)
      b.append(badge("SSL sertifikası " + state.me.cert_days_left + " gün sonra doluyor", "badge-danger", "alert"));
    if (!state.me.ai) {
      $("ai-btn").disabled = true;
      $("ai-status").textContent = "Yapay zekâ ayarlı değil (.env AI_API_KEY / AI_MODEL).";
    }
    const today = state.me.today;
    state.date = today;
    const min = new Date(today + "T00:00:00"); min.setDate(min.getDate() - state.me.max_backdate_days);
    $("inv-date").max = today;
    $("inv-date").min = min.getFullYear() + "-" + String(min.getMonth() + 1).padStart(2, "0") + "-" + String(min.getDate()).padStart(2, "0");
    $("inv-date").value = today;
    $("date-hint").textContent = "Bugün ya da en fazla " + state.me.max_backdate_days + " gün geriye.";
    $("app").hidden = false;
    renderCardMode();
    const restored = restoreDraft();   // yarım kalan fatura (varsa) geri yüklenir
    renderAll();
    if (restored && state.step === 4) loadPreview();
    if (moduleOn("fatura")) loadRecent();
    if (moduleOn("periyodik")) refreshRecurringBadge();   // zamanı gelen periyodik fatura sayısı (üst çubuk rozeti + ana sayfa bandı)
    // Uzaktan Destek: yalnız panel bağlantısı olan şirkette görünür (eski sunucu uzd göndermez)
    $("nav-uzd").hidden = $("f-uzd").hidden = !state.me.uzd;
    if (state.me.uzd && moduleOn("uzaktan-destek")) refreshUzdBadge();
    // Satış kapısı: yalnız satış kapısı açık şirkette görünür (eski sunucu sales göndermez)
    $("nav-sales").hidden = !state.me.sales;
    if (state.me.sales && moduleOn("satis-kapisi")) window.__kfSales?.refreshBadge();
    route();
  }

  // ---------- devam eden fatura taslağı (tarayıcıda, şirket başına) ----------
  // Cari ekle / Stok ekle'ye gidip dönünce, sayfa yenilenince ya da şirket değiştirip geri gelinince fatura kaldığı yerden devam eder.
  // sessionStorage: yalnızca bu sekmede (sekme kapanınca silinir; paylaşılan bilgisayarda kalmaz) ve sunucuya gitmez.
  const DRAFT_PREFIX = "kf-draft:", DRAFT_MAX_AGE_MS = 12 * 3600 * 1000;
  const draftKey = () => DRAFT_PREFIX + (companyCode || "default");
  const hasDraftContent = () => !!(state.customer || state.lines.length || (state.note && state.note.trim()));
  let draftTimer = null;

  function draftSnapshot() {
    return {
      v: 1, at: Date.now(), clientId: state.clientId, step: state.step, customer: state.customer,
      lines: state.lines.map((l) => ({ stock: l.stock, description: l.description, quantity: l.quantity, price: l.price, includesVat: l.includesVat, vatRate: l.vatRate })),
      date: state.date, note: state.note, closed: state.closed, priceCurrency: state.priceCurrency, docCurrency: state.docCurrency,
      rate: state.rate, sendToEdm: state.sendToEdm, recurring: state.recurring, sourceDoc: state.sourceDoc, despatches: state.despatches,
      savedDraftId: state.savedDraftId,   // kayıtlı taslaktan devam ediliyorsa: sayfa yenilense de aynı taslak güncellenir
    };
  }

  function saveDraft() {
    try {
      if (!state.me || state.submitted || !hasDraftContent()) { sessionStorage.removeItem(draftKey()); return; }
      sessionStorage.setItem(draftKey(), JSON.stringify(draftSnapshot()));
    } catch { /* gizli pencere / depolama dolu: taslak yalnızca bellekte kalır */ }
  }
  function saveDraftSoon() { clearTimeout(draftTimer); draftTimer = setTimeout(saveDraft, 300); }
  function clearDraft() { clearTimeout(draftTimer); try { sessionStorage.removeItem(draftKey()); } catch { /* yoksay */ } }

  // ---------- kalıcı fatura taslakları (Fatura ekranından kaydet -> Faturalar ekranından düzenle/kes) ----------
  // Taslaklar SUNUCUDA (PHP sitesi, şirket başına) saklanır: her cihaz ve tarayıcıdan aynı liste. Sunucu uçu yoksa (.NET arayüzü) ya da
  // ulaşılamıyorsa taslak bu tarayıcının localStorage'ında kalır ve Faturalar ekranı açılınca sunucuya taşınır.
  const SAVED_DRAFTS_PREFIX = "kf-saved-drafts:";
  const savedDraftsKey = () => SAVED_DRAFTS_PREFIX + (companyCode || "default");
  const DRAFT_ID_RE = /^[0-9a-f]{32}$/;
  let shownDrafts = [];   // Faturalar ekranında listelenenler (Düzenle / Kes bunlardan okur)
  let draftsSeq = 0;
  function localDrafts() {
    try { const a = JSON.parse(localStorage.getItem(savedDraftsKey()) || "[]"); return Array.isArray(a) ? a : []; }
    catch { return []; }
  }
  /** Bu tarayıcıdaki kopyayı yazar; yazılamadıysa (depolama dolu / gizli pencere) false. */
  function storeLocalDrafts(list) {
    try { localStorage.setItem(savedDraftsKey(), JSON.stringify(list)); return true; } catch { return false; }
  }

  async function fetchServerDrafts() {
    try { const j = await api("/drafts"); return Array.isArray(j.items) ? j.items : null; } catch { return null; }
  }
  /** Taslağı sunucuya yazar: "stored" | "stale" (sunucuda silinmiş ya da daha yeni sürüm var) | "failed" (+ message). */
  async function pushDraft(entry) {
    if (!DRAFT_ID_RE.test(entry.id || "")) return { state: "failed" };
    try {
      const j = await api("/drafts", { method: "POST", body: { draft: entry } });
      if (j.ok === true) return { state: j.stored ? "stored" : "stale" };
      return { state: "failed", message: j.error_code === "DRAFT_LIMIT" ? (j.errors || [])[0] : null };
    } catch { return { state: "failed" }; }
  }

  /** Taslak listesi: sunucudakiler + (taşınamayan) bu cihazdakiler. Bu cihazdakiler önce sunucuya taşınır. */
  async function loadSavedDrafts() {
    const server = await fetchServerDrafts();
    const local = localDrafts();
    if (server === null) return { list: local.map((d) => ({ ...d, local: true })), server: false };
    let left = [];
    if (local.length) {
      for (const d of local) { if ((await pushDraft(d)).state === "failed") left.push(d); }
      storeLocalDrafts(left);   // taşınanlar (ya da sunucuda silinmiş / daha yeni olanlar) cihazdan düşer
    }
    const list = (local.length ? await fetchServerDrafts() : server) || server;
    const ids = new Set(list.map((d) => d.id));
    return { list: list.concat(left.filter((d) => !ids.has(d.id)).map((d) => ({ ...d, local: true }))), server: true };
  }

  async function deleteSavedDraft(id) {
    storeLocalDrafts(localDrafts().filter((d) => d.id !== id));
    if (DRAFT_ID_RE.test(id || "")) { try { await api("/drafts/" + id + "/delete", { method: "POST", body: {} }); } catch { /* sunucu uçu yok / ulaşılamıyor */ } }
  }

  async function saveCurrentAsDraft() {
    const btn = $("save-draft-btn");
    if (!hasDraftContent()) { $("step-error").textContent = "Taslak kaydetmek için önce cari veya ürün ekleyin."; return; }
    if (btn.disabled) return;
    btn.disabled = true;
    const id = state.savedDraftId || newClientId();
    const estTotal = state.preview && !state.preview.error_code && state.preview.grand_total !== undefined
      ? state.preview.grand_total
      : round(state.lines.reduce((a, l) => a + (lineTotal(l) || 0), 0), 2);
    const entry = { ...draftSnapshot(), id, savedAt: Date.now(), estTotal };
    const r = await pushDraft(entry);
    btn.disabled = false;
    const box = clear($("result"));
    const toList = el("a", { class: "btn btn-soft btn-sm", href: "#faturalar", text: "Faturalara git" });
    if (r.state === "stored") {
      state.savedDraftId = id;
      storeLocalDrafts(localDrafts().filter((d) => d.id !== id));
      saveDraft();
      box.append(el("div", { class: "alert alert-ok" },
        el("div", {}, el("strong", { text: "Fatura taslak olarak kaydedildi." }), " Faturalar ekranından, her cihazdan düzenleyip kesebilirsiniz."), toList));
    } else if (r.state === "stale") {
      state.savedDraftId = null;
      saveDraft();
      alerts(box, ["Bu taslak başka bir cihazda silinmiş, kesilmiş ya da daha yeni kaydedilmiş; üzerine yazılmadı. Yeni taslak olarak saklamak için tekrar \"Taslak olarak kaydet\"e basın ya da Faturalar ekranından güncel halini açın."], "alert-warn");
    } else if (r.message) {
      alerts(box, [r.message], "alert-error");
    } else {
      const list = localDrafts(), idx = list.findIndex((x) => x.id === id);
      if (idx >= 0) list[idx] = entry; else list.unshift(entry);
      if (storeLocalDrafts(list.slice(0, 50))) {
        state.savedDraftId = id;
        saveDraft();
        box.append(el("div", { class: "alert alert-warn" },
          el("div", {}, el("strong", { text: "Sunucuya ulaşılamadı: taslak yalnızca bu cihazda saklandı." }),
            " Faturalar ekranı bağlantı varken açılınca sunucuya taşınır; o zamana kadar başka cihazdan görünmez."), toList));
      } else {
        alerts(box, ["Taslak kaydedilemedi (sunucuya ulaşılamadı, tarayıcı depolaması da kullanılamıyor). Sayfayı kapatmayın, bağlantıyı kontrol edip tekrar deneyin."], "alert-error");
      }
    }
  }

  function openSavedDraft(id) {
    const d = shownDrafts.find((x) => x.id === id);
    if (!d) return;
    reset();
    state.savedDraftId = d.id;
    // Taslağın kendi istemci kimliği: aynı taslak iki cihazdan kesilmeye kalkılsa ikinci kesim "zaten kesildi" döner, ikinci fatura oluşmaz
    state.clientId = DRAFT_ID_RE.test(d.clientId || "") ? d.clientId : newClientId();
    state.customer = d.customer || null;
    state.lines = (d.lines || []).map((l) => newLine(l.stock || null, {
      quantity: l.quantity, price: l.price, includesVat: !!l.includesVat, vatRate: Number(l.vatRate), description: l.description || null,
    }));
    const today = state.me?.today, minDate = $("inv-date").min;
    const dateOk = d.date && (!minDate || d.date >= minDate) && (!today || d.date <= today);
    state.date = dateOk ? d.date : (today || state.date);
    $("inv-date").value = state.date;
    state.note = d.note || ""; $("inv-note").value = state.note;
    state.closed = !!d.closed; $("inv-closed").checked = state.closed;
    state.priceCurrency = d.priceCurrency === "USD" ? "USD" : "TRY";
    state.docCurrency = d.docCurrency === "USD" || d.docCurrency === "TRY" ? d.docCurrency : null;
    state.rate = typeof d.rate === "number" && d.rate > 0 ? d.rate : null;
    state.sendToEdm = d.sendToEdm !== false;
    state.recurring = d.recurring && d.recurring.id ? d.recurring : null;
    state.sourceDoc = d.sourceDoc && d.sourceDoc.id ? d.sourceDoc : null;
    state.despatches = Array.isArray(d.despatches) && d.despatches.length ? d.despatches : null;
    state.preview = null;
    state.step = !state.customer ? 1 : (!state.lines.length || stepError(2) ? 2 : 4);
    renderAll();
    if (d.date && !dateOk) {
      $("draft-restored").hidden = false;
      $("draft-restored-text").textContent = "Taslaktaki fatura tarihi (" + d.date + ") artık kullanılamıyor; " + state.date + " seçildi. Kesmeden önce tarihi kontrol edin.";
    }
    location.hash = "";
    if (state.step === 4) loadPreview();
  }

  // Arama: Türkçe harf / büyük-küçük farkı gözetilmez (İ, ı, ş, ç, ğ, ö, ü); birden çok sözcükse hepsi geçmeli
  const fold = (s) => String(s || "").toLocaleLowerCase("tr").normalize("NFD").replace(/[̀-ͯ]/g, "").replace(/ı/g, "i");
  const searchWords = () => fold($("f-q").value).split(/\s+/).filter(Boolean);
  const wordsMatch = (hay, qw) => { const h = fold(hay); return qw.every((w) => h.includes(w)); };
  const DRAFTS_OPEN_KEY = "kf-drafts-open";
  const draftsOpen = () => { try { return localStorage.getItem(DRAFTS_OPEN_KEY) !== "0"; } catch { return true; } };
  const setDraftsOpen = (on) => { try { localStorage.setItem(DRAFTS_OPEN_KEY, on ? "1" : "0"); } catch { /* gizli pencere */ } };
  let draftsServer = true;

  async function renderSavedDrafts() {
    const seq = ++draftsSeq;
    const { list: drafts, server } = await loadSavedDrafts();
    if (seq !== draftsSeq) return;   // daha yeni bir çağrı var
    shownDrafts = drafts; draftsServer = server;
    drawSavedDrafts();
  }

  /** Taslak kartını çizer (arama kutusu ve Gizle / Göster burada uygulanır; sunucuya gitmez). */
  function drawSavedDrafts() {
    const all = shownDrafts, server = draftsServer, qw = searchWords();
    const drafts = qw.length
      ? all.filter((d) => wordsMatch([d.customer && d.customer.name, d.customer && d.customer.code, d.note, d.saved_by,
        ...(d.lines || []).map((l) => [l.stock && l.stock.name, l.stock && l.stock.code, l.description].join(" "))].join(" "), qw))
      : all;
    const card = clear($("inv-drafts-card"));
    const cnt = $("f-draft-count"); cnt.textContent = String(all.length); cnt.hidden = !all.length;
    const only = invView === "draft";   // "Taslak" seçiliyken kart tek içerik: her zaman açık, boşsa bilgi yazar
    const show = only || (invView === "kf" && all.length > 0);   // WOLVOX / Uzaktan Destek görünümünde taslak kartı yok
    card.hidden = !show;
    if (!show) return;
    if (!all.length) { card.append(el("div", { class: "list-empty", text: "Kayıtlı taslak fatura yok." })); return; }
    const open = only || draftsOpen();
    const localCount = all.filter((d) => d.local).length;
    card.append(
      el("div", { class: "list-head" },
        el("div", {}, el("h2", { text: `${qw.length ? drafts.length + " / " + all.length : all.length} taslak fatura` }),
          el("span", { class: "muted", text: !server ? "Bu cihazda saklanıyor (sunucuya ulaşılamıyor); düzenleyip faturayı kesebilirsiniz."
            : localCount ? `${localCount} taslak yalnızca bu cihazda; bağlantı düzelince sunucuya taşınır.` : "Henüz kesilmedi; her cihazdan düzenleyip faturayı kesebilirsiniz." })),
        only ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", "aria-expanded": String(open), text: open ? "Gizle" : "Göster",
          onclick: () => { setDraftsOpen(!open); drawSavedDrafts(); } })
      )
    );
    if (!open) return;
    if (!drafts.length) { card.append(el("div", { class: "list-empty", text: "Aramaya uyan taslak yok." })); return; }
    card.append(
      el("div", { class: "table-wrap" }, el("table", { class: "table inv-table" },
        el("thead", {}, el("tr", {},
          el("th", { text: "Kayıt" }), el("th", { text: "Cari" }), el("th", { text: "Kalem / Not" }),
          el("th", { class: "num", text: "Tahmini Tutar" }), el("th", { text: "Durum" }), el("th")
        )),
        el("tbody", {}, drafts.map((d) => el("tr", {},
          el("td", { class: "date" }, el("strong", { text: new Date(d.savedAt).toLocaleDateString("tr-TR") }), el("small", { text: new Date(d.savedAt).toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" }) + (d.saved_by ? " · " + d.saved_by : "") })),
          el("td", { class: "cust" }, el("strong", { text: d.customer ? d.customer.name : "Cari seçilmedi" }), d.customer?.code ? el("small", { text: d.customer.code }) : null),
          el("td", {}, el("strong", { text: `${(d.lines || []).length} kalem` }), d.note ? el("small", { text: d.note }) : null),
          el("td", { class: "num amount" }, el("strong", { text: TL(d.estTotal || 0) })),
          el("td", { class: "status" }, badge("Taslak", "badge-warn"), d.local && server ? el("small", { text: "yalnız bu cihazda" }) : null),
          el("td", { class: "actions" },
            el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Düzenle / Kes", onclick: () => openSavedDraft(d.id) }),
            el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sil", onclick: async (ev) => {
              ev.currentTarget.disabled = true; await deleteSavedDraft(d.id); renderSavedDrafts().catch(() => {}); } })
          )
        )))
      ))
    );
  }

  /** Kayıtlı taslak varsa sihirbaza yükler (init'te, alanlar hazırken). Geri yüklendiyse true. */
  function restoreDraft() {
    let d = null;
    try { d = JSON.parse(sessionStorage.getItem(draftKey()) || "null"); } catch { d = null; }
    if (!d || d.v !== 1 || Date.now() - d.at > DRAFT_MAX_AGE_MS || !Array.isArray(d.lines)) { if (d) clearDraft(); return false; }
    state.clientId = /^[0-9a-f]{32}$/.test(d.clientId || "") ? d.clientId : newClientId();
    state.customer = d.customer || null;
    state.lines = d.lines.map((l) => newLine(l.stock || null, { quantity: l.quantity, price: l.price, includesVat: !!l.includesVat,
      vatRate: Number(l.vatRate), description: l.description || null }));
    const today = state.me.today, minDate = $("inv-date").min;
    state.date = d.date && d.date <= today && (!minDate || d.date >= minDate) ? d.date : today;
    $("inv-date").value = state.date;
    state.note = d.note || ""; $("inv-note").value = state.note;
    state.closed = !!d.closed; $("inv-closed").checked = state.closed;
    state.priceCurrency = d.priceCurrency === "USD" ? "USD" : "TRY";
    state.docCurrency = d.docCurrency === "USD" || d.docCurrency === "TRY" ? d.docCurrency : null;
    state.rate = d.rate > 0 ? d.rate : null;
    state.sendToEdm = d.sendToEdm !== false;
    state.recurring = d.recurring && d.recurring.id ? d.recurring : null;
    state.sourceDoc = d.sourceDoc && d.sourceDoc.id ? d.sourceDoc : null;
    state.despatches = Array.isArray(d.despatches) && d.despatches.length ? d.despatches : null;
    state.savedDraftId = DRAFT_ID_RE.test(d.savedDraftId || "") ? d.savedDraftId : null;
    state.preview = null; state.submitted = false;
    state.step = d.step >= 1 && d.step <= 4 ? d.step : 1;
    if (!state.customer) state.step = 1;
    if (tracksUsd() || usesUsd()) ensureRate();
    if (!hasDraftContent()) return false;
    $("draft-restored").hidden = false;
    $("draft-restored-text").textContent = "Yarım kalan fatura geri yüklendi: " + (state.customer ? state.customer.name : "cari seçilmedi") +
      " · " + state.lines.length + " kalem. Kaldığınız adımdan devam edebilirsiniz.";
    return true;
  }

  /** Cari ekle / Stok ekle sayfalarının üstünde: devam eden fatura varsa "Faturaya dön". */
  function renderCardDraftBanners() {
    for (const kind of ["cc", "sc"]) {
      const box = clear($(kind + "-draft"));
      box.hidden = !hasDraftContent() || state.submitted || !moduleOn("fatura");   // Fatura modülü pasifse "Faturaya dön" gösterilmez
      if (box.hidden) continue;
      box.append(
        el("div", {}, el("strong", { text: "Devam eden bir fatura var" }),
          el("span", { text: (state.customer ? state.customer.name : "cari henüz seçilmedi") + " · " + state.lines.length + " kalem. Kartı ekleyip ya da eklemeden faturaya dönebilirsiniz; girdiğiniz bilgiler korunur." })),
        el("button", { class: "btn btn-primary btn-sm", type: "button", onclick: returnToInvoice }, icon("arrow-left"), el("span", { text: "Faturaya dön" })));
    }
  }
  function returnToInvoice() { location.hash = ""; }

  /** Stok ekle sayfasının üstünde: açık bir sayım varsa "Sayıma devam" (sayım oturumu ve bekleyen okutma korunur). */
  function countOpen() { return !!(ct.session && ct.session.status === "OPEN"); }
  function renderCountBanner() {
    const box = clear($("sc-count"));
    box.hidden = !countOpen() || !moduleOn("sayim");
    if (box.hidden) return;
    box.append(
      el("div", {}, el("strong", { text: "Devam eden bir sayım var" }),
        el("span", { text: ct.session.title + (ct.pending ? " · okuttuğunuz barkod sayıma dönünce otomatik eklenir." : " · kartı ekleyip ya da eklemeden sayıma dönebilirsiniz; okutulanlar korunur.") })),
      el("button", { class: "btn btn-primary btn-sm", type: "button", onclick: returnToCount }, icon("arrow-left"), el("span", { text: "Sayıma devam" })));
  }
  function returnToCount() { location.hash = "#sayim"; }

  // ---------- adımlar ----------
  function stepError(step) {
    if (step >= 1 && !state.customer) return "Önce cari seçin.";
    if (step >= 2) {
      if (state.lines.length === 0) return "En az bir ürün ekleyin.";
      for (const [i, l] of state.lines.entries()) {
        if (!l.stock) return (i + 1) + ". satırda ürün seçin.";
        if (!(l.quantity > 0)) return (i + 1) + ". satırda adet girin.";
        if (l.price === null || l.price < 0) return (i + 1) + ". satırda fiyat girin.";
      }
      if (state.priceCurrency === "USD" && !(state.rate > 0)) return "Dolar kurunu girin.";
    }
    if (step >= 3 && !state.date) return "Fatura tarihi seçin.";
    if (step >= 3 && needsRate() && !(state.rate > 0)) return "Dolar kurunu girin (3. adım).";
    return null;
  }

  function goto(step) {
    $("step-error").textContent = "";
    if (step > state.step) {
      for (let s = 1; s < step; s++) { const e = stepError(s); if (e) { $("step-error").textContent = e; return; } }
    }
    state.step = step;
    renderSteps();
    if (step === 4) loadPreview();
    // Telefonda en üstte başlık ve yapay zekâ kutusu ekranı dolduruyor: adımın kendisi görünsün diye adım çubuğuna kaydır
    if (window.matchMedia("(max-width: 820px)").matches) $("stepper").scrollIntoView({ behavior: "smooth", block: "start" });
    else window.scrollTo({ top: 0, behavior: "smooth" });
  }

  function renderSteps() {
    for (const p of document.querySelectorAll("[data-panel]")) p.hidden = Number(p.dataset.panel) !== state.step;
    for (const b of document.querySelectorAll("#stepper button")) {
      const s = Number(b.dataset.step);
      b.classList.toggle("active", s === state.step);
      b.classList.toggle("done", s !== state.step && s < 4 && !stepError(s));
    }
    $("sub-1").textContent = state.customer ? state.customer.name : "Seçilmedi";
    $("sub-2").textContent = state.lines.length ? state.lines.length + " kalem" : "Kalem yok";
    $("sub-3").textContent = state.date === (state.me && state.me.today) ? "Bugün" : trDate(state.date);
    $("sub-4").textContent = state.submitted ? "Kesildi" : "Önizleme";
    $("prev-btn").disabled = state.step === 1;
    $("next-btn").hidden = state.step === 4;
    $("save-draft-btn").hidden = state.submitted || !hasDraftContent();
    $("submit-btn").hidden = state.step !== 4 || state.submitted;
    renderSummary();
    renderOptions();
    saveDraftSoon();   // devam eden fatura tarayıcıda saklanır (kart ekleme / yenileme sonrası kaldığı yerden devam)
  }

  function renderSummary() {
    $("sum-customer").textContent = state.customer ? state.customer.name : "—";
    $("sum-doc").textContent = docType(state.customer);
    $("sum-date").textContent = trDate(state.date);
    $("sum-pay").textContent = state.closed ? "Peşin (kasa)" : "Açık hesap";
    $("sum-cur").textContent = (docCur() === "USD" ? "USD belge" : "TL belge") +
      (state.priceCurrency === "USD" ? " · fiyat $" : "") + (usesUsd() && state.rate > 0 ? " · 1 $ = " + rate4.format(state.rate) : "");
    $("sum-lines").textContent = String(state.lines.length);
    const p = state.preview;
    if (p && p.grand_total !== null && p.grand_total !== undefined && !p.error_code) {
      $("sum-total").textContent = docCur() === "USD" && p.usd ? AMT(p.usd.total, "USD") : TL(p.grand_total);
      $("sum-note").textContent = docCur() === "USD" && p.usd ? "≈ " + TL(p.grand_total) + " · WOLVOX kurallarıyla hesaplandı." : "WOLVOX kurallarıyla hesaplandı.";
    } else {
      let sum = 0;
      for (const l of state.lines) { const t = lineTotal(l); if (t !== null) sum += t; }
      $("sum-total").textContent = AMT(round(sum, 2), state.priceCurrency);
      $("sum-note").textContent = "Tahmini; kesin tutar 4. adımda hesaplanır." +
        (state.priceCurrency === "USD" && state.rate > 0 ? " ≈ " + TL(round(sum * state.rate, 2)) : "");
    }
  }

  function renderAll() { renderCustomer(); renderLines(); renderCurrency(); renderSteps(); renderRecurringBanner(); }

  // ---------- 1. cari ----------
  function customerBadges(c) {
    return [
      c.e_invoice ? badge(c.e_invoice, c.e_invoice === "e-Fatura" ? "badge-info" : "badge-ok") : badge("e-belge yok", "badge-warn"),
      c.public_institution ? badge("Kamu kurumu", "badge-warn") : null,
      c.currency === "$" ? badge(c.default_document_currency === "USD" ? "$ takipli · USD belge" : "$ takipli", "badge-info") : null,
    ];
  }
  function customerMeta(c) {
    return [c.code, c.tax_number ? "VKN " + c.tax_number : c.tc_number ? "TCKN " + c.tc_number : null, c.city].filter(Boolean).join(" · ");
  }

  function renderCustomer() {
    const sel = clear($("customer-selected"));
    $("customer-search-box").hidden = !!state.customer;
    if (state.customer) {
      const c = state.customer;
      sel.append(el("div", { class: "party" },
        el("span", { class: "avatar", text: initials(c.name) }),
        el("div", { class: "party-main" }, el("strong", { text: c.name }), el("small", { text: customerMeta(c) }),
          el("div", { class: "party-badges" }, customerBadges(c))),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Değiştir",
          onclick: () => { state.customer = null; state.preview = null; renderAll(); $("customer-q").focus(); } })));
    }
    const res = clear($("customer-results"));
    const hint = suggestHint(state.customerCandidates);
    if (hint) res.append(hint);
    for (const c of state.customerCandidates)
      res.append(el("button", { class: "result", type: "button", onclick: () => pickCustomer(c) },
        el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: customerMeta(c) })),
        el("div", { class: "result-badges" }, customerBadges(c))));
  }

  function pickCustomer(c) {
    state.customer = c; state.customerCandidates = []; state.preview = null; $("customer-q").value = "";
    state.docCurrency = null;   // cari kartındaki varsayılan
    if (tracksUsd()) ensureRate();
    renderAll();
  }

  const searchCustomers = debounce(async (q) => {
    if (q.trim().length < 2) { state.customerCandidates = []; renderCustomer(); return; }
    try { state.customerCandidates = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { $("step-error").textContent = e.message; }
    if (!state.customerCandidates.length) clear($("customer-results")).append(empty("Eşleşen cari bulunamadı."));
    else renderCustomer();
  }, 250);

  // ---------- 2. ürünler ----------
  function newLine(stock, extra = {}) {
    return {
      stock, query: null, candidates: [], flags: [],
      description: null,   // faturada görünecek ürün adı (boşsa stok kartı adı)
      quantity: 1, price: null, includesVat: false,
      vatRate: stock && stock.vat_rate !== null && stock.vat_rate !== undefined ? Number(stock.vat_rate) : 20,
      ...extra,
    };
  }

  function lineTotal(l) {
    if (!(l.quantity > 0) || l.price === null) return null;
    const gross = l.includesVat ? l.price : l.price * (1 + l.vatRate / 100);
    return round(l.quantity * gross, 2);
  }

  function changed() { state.preview = null; updateTotals(); }

  function vatSelect(l) {
    const rates = (state.me && state.me.vat_rates) || [0, 1, 10, 20];
    const s = el("select", { "aria-label": "KDV oranı", onchange: (e) => { l.vatRate = Number(e.target.value); changed(); } },
      rates.map((r) => el("option", { value: String(r), text: "%" + r })));
    s.value = String(l.vatRate);
    return s;
  }

  function stockResult(s, onPick) {
    return el("button", { class: "result", type: "button", onclick: onPick },
      el("div", { class: "result-main" }, el("strong", { text: s.name }),
        el("small", { text: [s.code, s.barcode, s.unit].filter(Boolean).join(" · ") })),
      el("div", { class: "result-badges" }, s.vat_rate !== null && s.vat_rate !== undefined ? badge("KDV %" + s.vat_rate) : null));
  }

  function renderLines() {
    const box = clear($("lines"));
    if (state.lines.length === 0) {
      box.append(el("div", { class: "lines" }, el("div", { class: "lines-empty", text: "Henüz ürün eklenmedi. Aşağıdaki aramadan ürün ekleyin." })));
      updateTotals();
      return;
    }
    const table = el("div", { class: "lines" },
      el("div", { class: "lines-head" }, ["Ürün", "Adet", state.priceCurrency === "USD" ? "Birim fiyat ($)" : "Birim fiyat (₺)", "KDV", "Tutar", ""]
        .map((h, i) => el("span", { class: i === 4 ? "num" : null, text: h }))));
    state.lines.forEach((l, i) => {
      const product = l.stock
        ? el("div", { class: "line-product" }, el("strong", { text: l.stock.name }),
            el("small", { text: [l.stock.code, l.stock.barcode, l.stock.unit].filter(Boolean).join(" · ") }),
            l.flags.length ? el("div", { class: "flags" }, l.flags.map((f) => badge(f, "badge-warn"))) : null,
            // Faturada görünecek ad (isteğe bağlı): stok kartı adı yer tutucu ise ("." gibi) gerçek adı buraya yazın; boş = stok kartı adı
            el("input", { class: "line-desc", type: "text", maxlength: "250", value: l.description || "", autocomplete: "off",
              placeholder: "Faturada görünecek ad (boşsa stok adı)", "aria-label": "Faturada görünecek ürün adı",
              oninput: (e) => { l.description = e.target.value.trim() || null; state.preview = null; } }),
            el("button", { class: "btn-link", type: "button", text: "Ürünü değiştir", onclick: () => { l.candidates = []; l.stock = null; l.description = null; renderLines(); renderSteps(); } }))
        : lineChooser(l);
      const qty = el("input", { inputmode: "decimal", value: l.quantity === null ? "" : num.format(l.quantity), "aria-label": "Adet",
        onchange: (e) => { l.quantity = parseTr(e.target.value); e.target.value = l.quantity === null ? "" : num.format(l.quantity); changed(); } });
      const price = el("input", { inputmode: "decimal", value: l.price === null ? "" : price4.format(l.price), placeholder: "0,00", "aria-label": "Birim fiyat",
        onchange: (e) => { l.price = parseTr(e.target.value); e.target.value = l.price === null ? "" : price4.format(l.price); changed(); } });
      const incl = el("label", { class: "switch" },
        el("input", { type: "checkbox", checked: l.includesVat, onchange: (e) => { l.includesVat = e.target.checked; changed(); } }),
        el("span", { text: "KDV dahil" }));
      table.append(el("div", { class: "line" },
        product,
        el("div", { "data-label": "Adet" }, qty),
        el("div", { class: "price-cell", "data-label": state.priceCurrency === "USD" ? "Birim fiyat ($)" : "Birim fiyat (₺)" }, price, incl),
        el("div", { "data-label": "KDV" }, vatSelect(l)),
        el("div", { class: "line-total", "data-label": "Tutar", "data-total": String(i), text: "—" }),
        el("button", { class: "btn btn-icon", type: "button", "aria-label": "Satırı sil", title: "Satırı sil", text: "✕",
          onclick: () => { state.lines.splice(i, 1); state.preview = null; renderLines(); renderSteps(); } })));
    });
    table.append(el("div", { class: "lines-foot" }, el("span", { class: "muted", text: "Toplam (KDV dahil, tahmini)" }), el("strong", { id: "lines-sum", text: "—" })));
    box.append(table);
    updateTotals();
  }

  function lineChooser(l) {
    const results = el("div", { class: "results" });
    const pick = (s) => {
      Object.assign(l, newLine(s, { quantity: l.quantity, price: l.price, includesVat: l.includesVat, flags: l.flags.filter((f) => !/ürün/i.test(f)) }));
      if (l.aiVat !== null && l.aiVat !== undefined) l.vatRate = Number(l.aiVat);
      state.preview = null; renderLines(); renderSteps();
    };
    const show = (list) => {
      clear(results);
      if (!list.length) { results.append(empty("Sonuç yok.")); return; }
      const hint = suggestHint(list);
      if (hint) results.append(hint);
      results.append(...list.map((s) => stockResult(s, () => pick(s))));
    };
    if (l.candidates.length) show(l.candidates);
    const input = el("input", { type: "search", placeholder: "Ürün ara", value: l.query || "", autocomplete: "off", "aria-label": "Ürün ara",
      oninput: debounce(async (e) => {
        if (e.target.value.trim().length < 2) return;
        l.candidates = await api("/stocks?q=" + encodeURIComponent(e.target.value)).catch(() => []);
        show(l.candidates);
      }, 250) });
    return el("div", { class: "line-product chooser" },
      el("strong", { class: "error-text", text: l.query ? "\"" + l.query + "\" için ürün seçin" : "Ürün seçin" }),
      l.flags.length ? el("div", { class: "flags" }, l.flags.map((f) => badge(f, "badge-warn"))) : null,
      input, results);
  }

  function updateTotals() {
    let sum = 0, ok = true;
    state.lines.forEach((l, i) => {
      const t = lineTotal(l);
      const cell = document.querySelector('[data-total="' + i + '"]');
      if (cell) cell.textContent = t === null ? "—" : AMT(t, state.priceCurrency);
      if (t === null) ok = false; else sum += t;
    });
    if ($("lines-sum")) $("lines-sum").textContent = ok
      ? AMT(round(sum, 2), state.priceCurrency) + (state.priceCurrency === "USD" && state.rate > 0 ? "  ≈ " + TL(round(sum * state.rate, 2)) : "")
      : "—";
    renderSteps();
  }

  const searchStocks = debounce(async (q) => {
    const box = clear($("stock-results"));
    if (q.trim().length < 2) return;
    let list = [];
    try { list = await api("/stocks?q=" + encodeURIComponent(q)); } catch (e) { $("step-error").textContent = e.message; }
    if (!list.length) { box.append(empty("Eşleşen ürün bulunamadı.")); return; }
    const hint = suggestHint(list);
    if (hint) box.append(hint);
    for (const s of list) box.append(stockResult(s, () => {
      state.lines.push(newLine(s)); state.preview = null;
      $("stock-q").value = ""; clear(box); renderLines(); renderSteps();
      const rows = document.querySelectorAll(".line");
      const inputs = rows.length ? rows[rows.length - 1].querySelectorAll("input[inputmode=decimal]") : [];
      if (inputs[1]) inputs[1].focus();
    }));
  }, 250);

  // ---------- 4. önizleme ve kesme ----------
  function draft(withSubmit) {
    return {
      client_id: withSubmit ? state.clientId : null,
      customer_code: state.customer ? state.customer.code : "",
      invoice_date: state.date,
      note: state.note || null,
      closed: state.closed,
      lines: state.lines.map((l) => ({
        stock_code: l.stock ? l.stock.code : "", description: l.description || null,
        quantity: l.quantity, price: l.price, price_includes_vat: l.includesVat, vat_rate: l.vatRate,
      })),
      expected_grand_total: withSubmit && state.preview ? state.preview.grand_total : null,
      price_currency: state.priceCurrency,
      document_currency: tracksUsd() ? docCur() : null,
      // Dolar fiyat / USD belge: kur zorunlu. Dolar takipli TL faturada: yalnızca WOLVOX kurundan farklı girildiyse (elle kur)
      exchange_rate: needsRate() && state.rate > 0 ? state.rate : null,   // TCMB ya da elle; WOLVOX kuru kullanılmaz
      send_to_edm: state.sendToEdm,
      // Periyodik plandan geldiyse kesimde plan/dönem gider: sunucu dönemi denetler ve fatura kesilince planı ilerletir
      recurring_plan_id: withSubmit && state.recurring ? state.recurring.id : null,
      recurring_due: withSubmit && state.recurring ? state.recurring.due : null,
      source_document_id: withSubmit && state.sourceDoc ? state.sourceDoc.id : null,   // sipariş / tekliften geldiyse: kesilince belge "Faturalandı" olur
      despatch_ids: withSubmit && state.despatches ? state.despatches.map((d) => d.id) : null,   // irsaliyeden geldiyse: kesilince faturaya bağlanır
    };
  }

  async function loadPreview() {
    const box = clear($("preview"));
    if (!state.submitted) clear($("result"));
    $("submit-btn").disabled = true;
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Tutarlar hesaplanıyor…"));
    let p;
    try { p = await api("/preview", { method: "POST", body: draft(false) }); }
    catch (e) { clear(box); alerts(box, [e.message], "alert-error"); return; }
    state.preview = p;
    clear(box);
    alerts(box, p.errors, "alert-error");

    // Uyarılar ve prova bilgisi toplamların solunda (görsel tasarım); toplam yoksa yukarıda
    const notes = el("div", { class: "doc-notes" });
    alerts(notes, p.warnings, "alert-warn");
    if (p.write && (p.write.dry_run || !p.write.allow_direct_db_write))
      alerts(notes, ["Prova modu: \"Faturayı kes\" kontrolleri çalıştırır ama WOLVOX'a yazmaz."], "alert-info");
    else if (p.write && p.write.e_belge)
      alerts(notes, [edmUpload()
        ? "Kesilince fatura WOLVOX'a yazılır ve EDM'ye numaralı taslak olarak yüklenir; GİB'e gönderimi EDM portalından yaparsınız."
        : "Kesilince fatura yalnızca WOLVOX'a e-belge olarak yazılır; EDM'ye yüklenmez. Gönderimi WOLVOX'un e-belge ekranından yaparsınız."], "alert-info");

    const chip = $("doc-chip");
    if (p.customer || p.lines) {
      const c = p.customer || state.customer;
      const names = Object.fromEntries(state.lines.filter((l) => l.stock).map((l) => [l.stock.code, l.description || l.stock.name]));
      const usdDoc = p.document_currency === "USD" && p.usd;
      const showUsd = !!p.usd && (usdDoc || p.price_currency === "USD");   // satırlarda $ fiyat
      chip.querySelector("span").textContent = docType(c) + (usdDoc ? " · USD" : "");
      chip.hidden = false;
      const doc = el("div", { class: "doc" },
        el("div", { class: "doc-top" },
          c ? el("div", { class: "doc-party" }, el("small", { text: "Sayın" }), el("strong", { text: c.name }), el("span", { class: "muted small", text: customerMeta(c) })) : el("div"),
          el("div", { class: "doc-meta" },
            el("span", { text: "Tarih" }), el("strong", { text: trDate(state.date) }),
            el("span", { text: "Ödeme" }), el("strong", { text: state.closed ? "Peşin (kasa)" : "Açık hesap" }),
            el("span", { text: "Para birimi" }), el("strong", { text: usdDoc ? "USD (dolar)" : "TL" }),
            p.usd ? el("span", { text: "Kur" }) : null, p.usd ? el("strong", { text: "1 $ = " + rate4.format(p.usd.rate) + " ₺" }) : null)));
      if (p.lines) {
        doc.append(el("table", { class: "table doc-lines" },   // telefonda kart satırlar (data-label)
          el("thead", {}, el("tr", {},
            el("th", { text: "Ürün" }), el("th", { class: "num", text: "Miktar" }), el("th", { class: "num", text: "Birim fiyat (KDV hariç)" }),
            el("th", { class: "num", text: "KDV" }), el("th", { class: "num", text: "Tutar" }))),
          el("tbody", {}, p.lines.map((l) => {
            const tl = round(l.quantity * l.unit_price_excl_vat, 2);
            const usdFirst = showUsd && l.usd_price !== null && l.usd_price !== undefined;
            return el("tr", {},
              el("td", { class: "prod" }, el("strong", { text: names[l.stock_code] || l.stock_code }), el("small", { text: l.stock_code })),
              el("td", { class: "num qty", "data-label": "Miktar", text: num.format(l.quantity) + " " + (l.unit || "") }),
              el("td", { class: "num price", "data-label": "Birim fiyat" }, usdFirst ? price4.format(l.usd_price) + " $" : price4.format(l.unit_price_excl_vat) + " ₺",
                usdFirst ? el("span", { class: "sub-amount", text: price4.format(l.unit_price_excl_vat) + " ₺" }) : null),
              el("td", { class: "num vat", "data-label": "KDV", text: "%" + l.vat_rate }),
              el("td", { class: "num total", "data-label": "Tutar" }, usdFirst ? AMT(l.usd_total, "USD") : TL(tl), usdFirst ? el("span", { class: "sub-amount", text: TL(tl) }) : null));
          }))));
      }
      if (p.totals) {
        const t = p.totals;
        const dl = el("dl", {});
        if (usdDoc) {
          // USD belge: e-belgeye giden dolar tutarlar; TL karşılığı WOLVOX'ta
          dl.append(el("dt", { text: "Ara toplam" }), el("dd", { text: AMT(p.usd.subtotal, "USD") }),
            el("dt", { text: "KDV" }), el("dd", { text: AMT(p.usd.vat, "USD") }),
            el("dt", { class: "grand", text: "Genel toplam" }), el("dd", { class: "grand", text: AMT(p.usd.total, "USD") }),
            el("dt", { text: "TL karşılığı" }), el("dd", { text: TL(p.grand_total) }));
        } else {
          if (t.discount_total) dl.append(el("dt", { text: "Brüt tutar" }), el("dd", { text: TL(t.subtotal) }), el("dt", { text: "İskonto" }), el("dd", { text: "−" + TL(t.discount_total) }));
          dl.append(el("dt", { text: "Ara toplam" }), el("dd", { text: TL(t.net_total) }));
          for (const g of t.vat_groups || []) dl.append(el("dt", { text: "KDV %" + g.rate }), el("dd", { text: TL(g.amount) }));
          dl.append(el("dt", { class: "grand", text: "Genel toplam" }), el("dd", { class: "grand", text: TL(p.grand_total) }));
          if (p.usd) dl.append(el("dt", { text: "Dolar karşılığı" }), el("dd", { text: AMT(p.usd.total, "USD") }));
        }
        doc.append(el("div", { class: "doc-bottom" }, notes, el("div", { class: "doc-totals" }, dl)));
      } else box.append(notes);
      box.append(doc);
    } else {
      chip.hidden = true;
      box.append(notes);
    }
    $("submit-btn").disabled = !!p.error_code || !p.totals || state.submitted;
    renderSummary();
  }

  async function submit() {
    if (!state.preview || state.preview.error_code) return;
    if (stepError(3)) { $("step-error").textContent = stepError(3); return; }
    const kur = needsRate() ? "\nDolar kuru: " + rate4.format(state.rate) + (state.rate === tcmbSell() ? " (TCMB)" : state.rateInfo && state.rateInfo.isbank && state.rate === state.rateInfo.isbank.sell ? " (İş Bankası satış)" : " (elle girildi)") : "";
    const edm = state.me.e_belge && typeof state.me.edm_upload === "boolean"
      ? "\nEDM: " + (edmUpload() ? "taslak olarak yüklenecek" : "YÜKLENMEYECEK (WOLVOX'tan göndereceksiniz)") : "";
    const tutar = docCur() === "USD" && state.preview.usd ? AMT(state.preview.usd.total, "USD") + " (≈ " + TL(state.preview.grand_total) + ")" : TL(state.preview.grand_total);
    if (!confirm(state.customer.name + " adına " + tutar + " tutarında fatura kesilecek." + kur + edm + "\nOnaylıyor musunuz?")) return;
    const btn = $("submit-btn");
    const label = btn.querySelector(".label");   // simgeler korunur, yalnızca yazı değişir
    btn.disabled = true;
    label.textContent = "Kesiliyor…";
    const box = clear($("result"));
    let r;
    try { r = await api("/invoices", { method: "POST", body: draft(true) }); }
    catch (e) { alerts(box, [e.message], "alert-error"); btn.disabled = false; label.textContent = "Faturayı kes"; return; }
    label.textContent = "Faturayı kes";
    alerts(box, r.errors, "alert-error");
    if (r.error_code) { btn.disabled = false; alerts(box, r.warnings, "alert-warn"); return; }
    if (r.dry_run) {
      alerts(box, ["Prova tamamlandı: kontroller geçti, WOLVOX'a yazılmadı (yazma kapalı). Kayıt onay bekliyor."], "alert-info");
      btn.disabled = false;
    } else {
      state.submitted = true;
      if (state.savedDraftId) { deleteSavedDraft(state.savedDraftId); state.savedDraftId = null; }
      const fromPlan = state.recurring;
      if (fromPlan) { state.recurring = null; refreshRecurringBadge(); }   // sunucu dönemi kapattı, plan ilerledi
      if (state.sourceDoc) { state.sourceDoc = null; renderRecurringBanner(); }   // sunucu belgeyi "Faturalandı" yaptı
      if (state.despatches) { state.despatches = null; renderRecurringBanner(); }
      const w = r.wolvox || {}, e = r.e_invoice || {};
      state.lastInvoice = e.uuid ? { externalId: r.external_id, name: e.invoice_no || w.invoice_no } : null;
      box.append(el("div", { class: "result-card" },
        el("span", { class: "check", text: "✓" }),
        el("div", { class: "grow" },
          el("strong", { text: "Fatura kesildi" }),
          el("div", { class: "nos" },
            el("span", {}, el("span", { class: "muted", text: "WOLVOX no: " }), el("strong", { text: w.invoice_no || "-" })),
            e.invoice_no ? el("span", {}, el("span", { class: "muted", text: "e-Belge no: " }), el("strong", { text: e.invoice_no }), el("span", { class: "muted", text: " (EDM taslak)" })) : null)),
        e.uuid ? el("button", { class: "btn btn-ghost", type: "button", text: "PDF önizle",
          onclick: (ev) => previewPdf(r.external_id, e.invoice_no || w.invoice_no, ev.currentTarget) }) : null,
        el("button", { class: "btn btn-primary", type: "button", text: "Yeni fatura", onclick: reset })));
      renderSteps();
      renderRecurringBanner();
      if (fromPlan && !(r.warnings || []).some((m) => m.includes("periyodik plan ilerletilemedi")))
        alerts(box, ["Periyodik plan bir sonraki döneme geçti: " + fromPlan.title + "."], "alert-info");
    }
    alerts(box, r.warnings, "alert-warn");
    loadRecent();
  }

  function reset() {
    stopDictation();
    Object.assign(state, { step: 1, clientId: newClientId(), customer: null, customerCandidates: [], lines: [], note: "", closed: false, preview: null, submitted: false, date: state.me.today,
      priceCurrency: "TRY", docCurrency: null, rate: null, rateInfo: null,   // yeni faturada TCMB kuru yeniden okunur
      sendToEdm: true, lastInvoice: null, recurring: null, sourceDoc: null, despatches: null,
      savedDraftId: null });   // yeni fatura önceki taslağın üstüne yazmasın (sonraki "taslak kaydet" yeni taslak olur)
    $("inv-date").value = state.date; $("inv-note").value = ""; $("inv-closed").checked = false; $("ai-message").value = "";
    $("customer-q").value = ""; $("stock-q").value = "";
    clear($("preview")); clear($("result")); clear($("ai-warnings")); clear($("stock-results")); $("ai-status").textContent = ""; $("step-error").textContent = "";
    $("ai-status").className = "ai-status"; $("doc-chip").hidden = true;
    $("draft-restored").hidden = true;
    clearDraft();
    renderAll();
    window.scrollTo({ top: 0, behavior: "smooth" });
  }

  // ---------- sesli dikte (Web Speech API) ----------
  let speechRecognition = null;
  let isDictating = false;
  let dictateBaseText = "";

  function stopDictation() {
    if (speechRecognition && isDictating) {
      try { speechRecognition.stop(); } catch { /* hata yok sayılır */ }
    }
  }

  async function toggleDictation() {
    const SpeechRec = window.SpeechRecognition || window.webkitSpeechRecognition;
    const btn = $("ai-dictate-btn");
    const status = $("ai-status");
    const textarea = $("ai-message");

    console.log("[Kolay Fatura - Dikte] Butona tıklandı. SpeechRec:", !!SpeechRec, "isSecureContext:", window.isSecureContext);

    if (window.isSecureContext === false && location.hostname !== "localhost" && location.hostname !== "127.0.0.1") {
      const msg = "Sesli dikte güvenli bağlantı (HTTPS) gerektirir. Lütfen siteyi https:// ile açın.";
      status.className = "ai-status";
      status.textContent = msg;
      alert(msg);
      return;
    }

    if (!SpeechRec) {
      const msg = "Tarayıcınız sesli dikte (Web Speech API) özelliğini desteklemiyor. Lütfen Google Chrome veya Microsoft Edge kullanın.";
      status.className = "ai-status";
      status.textContent = msg;
      alert(msg);
      return;
    }

    if (isDictating) {
      stopDictation();
      return;
    }

    // 1. Mikrofon donanımı ve erişim iznini tarayıcıdan kesin olarak iste
    if (navigator.mediaDevices && navigator.mediaDevices.getUserMedia) {
      status.className = "ai-status";
      status.textContent = "Mikrofon izni bekleniyor…";
      try {
        const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
        // İzin verildi; ses akışını serbest bırakıyoruz ki SpeechRecognition mikrofonu kullanabilsin
        stream.getTracks().forEach((track) => track.stop());
      } catch (err) {
        console.warn("[Kolay Fatura - Dikte] Mikrofon izni hatası:", err);
        let msg = "Mikrofon erişimi sağlanamadı (" + (err.name || err.message) + ").";
        if (err.name === "NotAllowedError" || err.name === "PermissionDeniedError") {
          msg = "Mikrofon izni engellenmiş. Lütfen adres çubuğunun solundaki kilit / site ayarları simgesine tıklayıp mikrofona İZİN VERİN.";
        } else if (err.name === "NotFoundError" || err.name === "DevicesNotFoundError") {
          msg = "Cihazınızda takılı bir mikrofon bulunamadı.";
        }
        status.className = "ai-status";
        status.textContent = msg;
        alert(msg);
        return;
      }
    }

    // 2. SpeechRecognition başlat
    try {
      if (speechRecognition) {
        try { speechRecognition.abort(); } catch {}
      }
      speechRecognition = new SpeechRec();
    } catch (e) {
      const msg = "Ses tanıma nesnesi oluşturulamadı: " + e.message;
      status.className = "ai-status";
      status.textContent = msg;
      alert(msg);
      return;
    }

    speechRecognition.lang = "tr-TR";
    speechRecognition.continuous = true;
    speechRecognition.interimResults = true;

    dictateBaseText = textarea.value.trim();

    speechRecognition.onstart = () => {
      console.log("[Kolay Fatura - Dikte] Dinleme başladı.");
      isDictating = true;
      btn.classList.add("listening");
      btn.setAttribute("aria-pressed", "true");
      const span = btn.querySelector("span");
      if (span) span.textContent = "Dinleniyor…";
      status.className = "ai-status";
      status.textContent = "Dinleniyor… Konuşabilirsiniz (Bitirmek için tekrar tıklayın).";
    };

    speechRecognition.onresult = (event) => {
      let finalTranscript = "";
      let interimTranscript = "";

      for (let i = 0; i < event.results.length; ++i) {
        const item = event.results[i];
        if (item.isFinal) {
          finalTranscript += item[0].transcript + " ";
        } else {
          interimTranscript += item[0].transcript;
        }
      }

      const speechText = (finalTranscript + interimTranscript).trim();
      let combined = dictateBaseText;
      if (combined && speechText) {
        combined += " " + speechText;
      } else if (speechText) {
        combined = speechText;
      }

      textarea.value = combined;
      textarea.scrollTop = textarea.scrollHeight;
    };

    speechRecognition.onerror = (event) => {
      console.warn("[Kolay Fatura - Dikte] recognition.onerror:", event.error);
      let msg = "Ses tanıma hatası: " + event.error;
      if (event.error === "not-allowed") {
        msg = "Mikrofon izni verilmedi. Adres çubuğundaki kilit simgesinden izin verin.";
      } else if (event.error === "no-speech") {
        msg = "Ses algılanamadı.";
      } else if (event.error === "network") {
        msg = "Ses tanıma sunucusuna bağlanılamadı. İnternet bağlantınızı kontrol edin.";
      } else if (event.error === "audio-capture") {
        msg = "Mikrofon ses yakalayamadı.";
      }
      status.className = "ai-status";
      status.textContent = msg;
    };

    speechRecognition.onend = () => {
      console.log("[Kolay Fatura - Dikte] Dinleme bitti.");
      isDictating = false;
      btn.classList.remove("listening");
      btn.setAttribute("aria-pressed", "false");
      const span = btn.querySelector("span");
      if (span) span.textContent = "Sesle yaz";
      if (status.textContent.startsWith("Dinleniyor") || status.textContent.startsWith("Mikrofon izni")) {
        status.textContent = "Dikte tamamlandı.";
      }
    };

    try {
      speechRecognition.start();
    } catch (e) {
      console.error("[Kolay Fatura - Dikte] start() hatası:", e);
      isDictating = false;
      btn.classList.remove("listening");
      const msg = "Ses tanıma başlatılamadı: " + e.message;
      status.className = "ai-status";
      status.textContent = msg;
      alert(msg);
    }
  }

  // ---------- mesajdan doldur ----------
  async function fillFromMessage() {
    stopDictation();
    const msg = $("ai-message").value.trim();
    if (!msg) return;
    const btn = $("ai-btn");
    btn.disabled = true;
    const status = clear($("ai-status"));
    status.className = "ai-status";
    status.append(el("span", { class: "spinner" }), "Mesaj çözümleniyor…");
    const warn = clear($("ai-warnings"));
    try {
      const r = await api("/parse", { method: "POST", body: { message: msg } });
      clear(status);
      if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
      state.customer = r.customer.selected || null;
      state.customerCandidates = r.customer.selected ? [] : r.customer.candidates || [];
      if (!state.customer && r.customer.query) $("customer-q").value = r.customer.query;
      state.lines = (r.items || []).map((it) => {
        const l = newLine(it.selected, {
          quantity: it.quantity ?? 1, price: it.price ?? null, includesVat: it.price_includes_vat === true,
          flags: it.flags || [], query: it.query, candidates: it.candidates || [], aiVat: it.vat_rate,
        });
        if (it.vat_rate !== null && it.vat_rate !== undefined) l.vatRate = Number(it.vat_rate);
        return l;
      });
      if (r.invoice_date) { state.date = r.invoice_date; $("inv-date").value = r.invoice_date; }
      if (r.note) { state.note = r.note; $("inv-note").value = r.note; }
      if (r.closed !== null && r.closed !== undefined) { state.closed = r.closed; $("inv-closed").checked = r.closed; }
      state.priceCurrency = r.price_currency === "USD" ? "USD" : "TRY";
      state.docCurrency = null;
        if (tracksUsd() || usesUsd()) await ensureRate();
      state.preview = null; state.submitted = false;
      alerts(warn, r.warnings, "alert-warn");
      status.textContent = "Dolduruldu. Adımları kontrol edin.";
      status.className = "ai-status ok";
      state.step = !state.customer ? 1 : stepError(2) ? 2 : 4;
      renderAll();
      if (state.step === 4) loadPreview();
    } catch (e) {
      clear(status);
      alerts(warn, [e.message], "alert-error");
    } finally {
      btn.disabled = !state.me.ai;
    }
  }

  // ---------- kesilen faturalar (yan panel + Faturalar sayfası) ----------
  /** Faturanın durumu: WOLVOX'taki güncel hal (silinmiş / WOLVOX'tan gönderilmiş) entegrasyon durumundan önce gelir. */
  // Uzaktan Destek kaynağı: rozet metin + simge taşır (renk tek gösterge değil)
  const uzdTag = (x) => x.source === "UZAKTAN_DESTEK" ? badge(x.source_label || "Uzaktan Destek", "badge-info src-uzd", "headset")
    : x.source === "SATIS_KAPISI" ? badge(x.source_label || "Satış kapısı", "badge-info src-uzd", "cart") : null;

  function invoiceStatus(x) {
    if (x.in_wolvox === false) return ["WOLVOX'ta silinmiş", "badge-danger"];
    if (x.cancelled) return ["WOLVOX'ta iptal", "badge-danger"];
    if (x.source === "WOLVOX_UNSENT") return ["EDM'ye gönderilmedi", "badge-warn"];
    switch (x.status) {
      case "COMPLETED": return ["EDM'ye yüklendi", "badge-ok"];
      case "E_INVOICE_PENDING": return ["e-Belge bekliyor", "badge-warn"];
      case "CREATED":
        return x.wolvox_e_invoice_status === 2 ? ["WOLVOX'tan gönderildi", "badge-ok"]
          : x.wolvox_e_invoice_status === 1 ? ["WOLVOX'tan gönderilecek", "badge-warn"]
          : ["WOLVOX'a yazıldı", "badge-ok"];
      default: return [x.status || "-", ""];
    }
  }
  const shortDate = (iso) => new Date(iso + "T00:00:00").toLocaleDateString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric" });
  const shortTime = (ts) => new Date(ts).toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" });
  const pdfButton = (x, cls) => x.has_pdf && x.in_wolvox !== false
    ? el("button", { class: "btn btn-ghost btn-sm " + (cls || ""), type: "button", "aria-label": "PDF", title: "EDM'deki PDF görüntüsü (önizle / indir)",
        onclick: (ev) => previewPdf(x.external_id, x.invoice_no, ev.currentTarget) }, icon("eye"), el("span", { text: "PDF" }))
    : null;

  /**
   * WOLVOX'ta kesilmiş, EDM'ye gönderilmemiş fatura: "EDM'ye taslak gönder". İlk tıklama sayfa içi onay ister (confirm() gömülü tarayıcıda
   * görünmez). Sunucu UBL'i üretip şirketin EDM'sine taslak yükler ve EDM numarasını WOLVOX'a yazar; GİB'e gönderim EDM portalından.
   */
  function sendDraftButton(x) {
    // İki durum: WOLVOX'ta kesilmiş gönderilmemiş fatura (taslak gönder) ya da Kolay Fatura'dan kesilip EDM adımı başarısız kalmış fatura
    // (e-Belge bekliyor: aynı UUID ile yeniden dene; EDM'de varsa yeniden yüklenmez)
    const unsent = x.source === "WOLVOX_UNSENT";
    const retry = !unsent && x.status === "E_INVOICE_PENDING" && x.source !== "WOLVOX" && /^WEB-|^API-/.test(x.external_id || "");
    if ((!unsent && !retry) || x.in_wolvox === false || x.cancelled) return null;
    const box = el("div", { class: "send-draft" });
    const idle = () => {
      clear(box).append(el("button", { class: "btn btn-soft btn-sm", type: "button",
        title: retry ? "Fatura WOLVOX'ta yazılı; e-belge aynı UUID ile EDM'ye yeniden yüklenir (EDM'de varsa yüklenmez), numara WOLVOX'a yazılır"
          : "UBL üretilir, şirketin EDM'sine taslak yüklenir, EDM numarası WOLVOX'a yazılır (GİB'e gönderim EDM portalından)",
        onclick: ask }, icon("arrow-right"), el("span", { text: retry ? "EDM'ye yeniden dene" : "EDM'ye taslak gönder" })));
    };
    const ask = () => {
      clear(box).append(
        el("small", { class: "muted", text: retry ? "Aynı UUID ile EDM'ye yeniden yüklenecek; EDM'de zaten varsa yüklenmez. Denensin mi?"
          : "EDM'de bu fatura zaten kesilmiş olabilir; taslak EDM'ye numara ayıracak. Yüklensin mi?" }),
        el("div", { class: "send-draft-actions" },
          el("button", { class: "btn btn-primary btn-sm", type: "button", onclick: go, text: retry ? "Evet, dene" : "Evet, yükle" }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: idle, text: "Vazgeç" })));
    };
    const go = async () => {
      clear(box).append(el("span", { class: "muted" }, el("span", { class: "spinner" }), " EDM'ye yükleniyor…"));
      let r;
      try { r = await api("/invoices/" + encodeURIComponent(x.external_id) + (retry ? "/edm-retry" : "/edm-draft"), { method: "POST", body: {} }); }
      catch (e) { clear(box); alerts(box, [e.message], "alert-error"); box.append(retryBtn()); return; }
      if (retry) {
        // Yeniden deneme yanıtı fatura yanıtıdır: hata kodu ya da (EDM adımı yine düşerse) e_invoice.written_back=false + uyarılar
        const e = r.e_invoice || {};
        const done = !r.error_code && (e.written_back === true || !!e.invoice_no);
        if (!done) {
          clear(box);
          alerts(box, r.errors && r.errors.length ? r.errors : ["EDM'ye gönderilemedi (EDM'ye ulaşılamıyor olabilir); biraz sonra yeniden deneyin."], "alert-error");
          alerts(box, r.warnings, "alert-warn");
          box.append(retryBtn());
          return;
        }
        clear(box);
        alerts(box, ["EDM'ye taslak yüklendi" + (e.invoice_no ? " · No " + e.invoice_no : "") + (e.written_back ? ", WOLVOX'a yazıldı." : ", WOLVOX'a yazılamadı.")], e.written_back ? "alert-ok" : "alert-warn");
        alerts(box, r.warnings, "alert-warn");
        setTimeout(loadInvoices, 1800);
        return;
      }
      if (!r.ok) { clear(box); alerts(box, r.errors && r.errors.length ? r.errors : ["EDM'ye gönderilemedi."], "alert-error"); box.append(retryBtn()); return; }
      clear(box);
      alerts(box, ["EDM'ye taslak yüklendi" + (r.edm_no ? " · No " + r.edm_no : "") + (r.written_back ? ", WOLVOX'a yazıldı." : ", WOLVOX'a yazılamadı.")], r.written_back ? "alert-ok" : "alert-warn");
      alerts(box, r.warnings, "alert-warn");
      setTimeout(loadInvoices, 1800);
    };
    const retryBtn = () => el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: idle, text: "Kapat" });
    idle();
    return box;
  }

  /**
   * Çöp kutusu: WOLVOX'ta (Akınsoft) silinmiş ya da iptal edilmiş faturanın Kolay Fatura kaydını listeden kaldırır. Sayfa içi "Emin misiniz?" onayı
   * (confirm() gömülü tarayıcıda görünmez). Sunucu WOLVOX'taki durumu yeniden doğrular; WOLVOX'taki faturaya ve EDM'ye dokunulmaz.
   */
  function trashButton(x) {
    const ours = x.source !== "WOLVOX" && x.source !== "WOLVOX_UNSENT" && /^WEB-|^API-/.test(x.external_id || "");
    if (!ours || !(x.in_wolvox === false || x.cancelled)) return null;
    const box = el("div", { class: "send-draft" });
    const idle = () => {
      clear(box).append(el("button", { class: "btn btn-ghost btn-sm btn-trash", type: "button", "aria-label": "Listeden kaldır",
        title: "WOLVOX'ta silinmiş/iptal edilmiş bu faturayı Kolay Fatura listesinden kaldır", onclick: ask }, icon("trash"), el("span", { text: "Kaldır" })));
    };
    const ask = () => {
      clear(box).append(
        el("small", { class: "muted", text: "Emin misiniz? Bu fatura Kolay Fatura listesinden kaldırılacak (WOLVOX'ta " + (x.cancelled ? "iptal" : "silinmiş") +
          "). EDM'ye yüklenmişse taslağın EDM'de de silinmiş olması gerekir; ikisi de doğrulanır. WOLVOX ve EDM'ye dokunulmaz." }),
        el("div", { class: "send-draft-actions" },
          el("button", { class: "btn btn-danger-solid btn-sm", type: "button", onclick: go, text: "Evet, kaldır" }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: idle, text: "Vazgeç" })));
    };
    const go = async () => {
      clear(box).append(el("span", { class: "muted" }, el("span", { class: "spinner" }), " Kaldırılıyor…"));
      let r;
      try { r = await api("/invoices/" + encodeURIComponent(x.external_id) + "/delete", { method: "POST", body: {} }); }
      catch (e) { clear(box); alerts(box, [e.message], "alert-error"); box.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: idle, text: "Kapat" })); return; }
      if (!r.ok) {
        clear(box);
        alerts(box, r.errors && r.errors.length ? r.errors : ["Kaldırılamadı."], "alert-error");
        box.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: idle, text: "Kapat" }));
        return;
      }
      clear(box);
      alerts(box, ["Kayıt Kolay Fatura listesinden kaldırıldı."], "alert-ok");
      setTimeout(() => { loadInvoices(); loadRecent(); }, 1500);
    };
    idle();
    return box;
  }

  async function loadRecent() {
    const box = clear($("recent"));
    let list = [];
    try { list = await api("/invoices/recent"); } catch { return; }
    if (!Array.isArray(list) || !list.length) { box.append($("tpl-recent-empty").content.cloneNode(true)); return; }
    box.append(el("ul", { class: "recent-list" }, list.slice(0, 5).map((x) => {
      const [label, cls] = invoiceStatus(x);
      return el("li", {},
        el("div", { class: "meta" },
          el("strong", { text: x.invoice_no || "Numarasız" }),
          el("small", { text: x.customer_name || x.customer_code || "-" }),
          uzdTag(x),
          el("div", { class: "recent-sub" }, badge(label, cls),
            el("small", { text: shortTime(x.cut_at) + (x.total !== null && x.total !== undefined ? " · " + TL(x.total) : "") }))),
        el("div", { class: "recent-actions" }, pdfButton(x)));
    })));
  }

  // ---------- Faturalar sayfası ----------
  const isoDate = (d) => d.getFullYear() + "-" + String(d.getMonth() + 1).padStart(2, "0") + "-" + String(d.getDate()).padStart(2, "0");
  const todayDate = () => new Date((state.me && state.me.today ? state.me.today : isoDate(new Date())) + "T00:00:00");

  /** Hazır aralıklar (yerel tarih): bugün, bu hafta (Pazartesi'den), bu ay, geçen ay, son 30 gün. */
  function presetRange(kind) {
    const t = todayDate();
    const y = t.getFullYear(), m = t.getMonth();
    switch (kind) {
      case "today": return [t, t];
      case "week": { const s = new Date(t); s.setDate(t.getDate() - ((t.getDay() + 6) % 7)); return [s, t]; }
      case "month": return [new Date(y, m, 1), t];
      case "last-month": return [new Date(y, m - 1, 1), new Date(y, m, 0)];
      case "year": return [new Date(y, 0, 1), t];
      case "90": { const s = new Date(t); s.setDate(t.getDate() - 89); return [s, t]; }
      default: { const s = new Date(t); s.setDate(t.getDate() - 29); return [s, t]; }
    }
  }

  function setRange(kind) {
    const [f, t] = presetRange(kind);
    $("f-from").value = isoDate(f); $("f-to").value = isoDate(t);
    markPreset();
    loadInvoices();
  }

  function markPreset() {
    for (const b of document.querySelectorAll("#f-presets button")) {
      const [f, t] = presetRange(b.dataset.range);
      b.classList.toggle("active", $("f-from").value === isoDate(f) && $("f-to").value === isoDate(t));
    }
  }

  // Liste türü (segmentli seçim): Kolay Fatura (kesilenler) / Taslak / WOLVOX'taki faturalar / Yalnız Uzaktan Destek.
  // Seçim bu tarayıcıda hatırlanır (yalnızca görünüm tercihi); eski "WOLVOX'taki faturalar" tercihi korunur.
  const WOLVOX_PREF = "kf-inv-wolvox", VIEW_PREF = "kf-inv-view", INV_VIEWS = ["kf", "draft", "wolvox", "uzd"];
  let invView = (() => {
    try { const v = localStorage.getItem(VIEW_PREF); return INV_VIEWS.includes(v) ? v : (localStorage.getItem(WOLVOX_PREF) === "1" ? "wolvox" : "kf"); }
    catch { return "kf"; }
  })();
  let onlyUzd = false;   // "Yalnız Uzaktan Destek" süzgeci (invView === "uzd")
  const includeWolvox = () => invView === "wolvox";
  function renderView() {
    if (invView === "uzd" && $("f-uzd").hidden) invView = "kf";   // modül kapalı ya da yetki yok
    onlyUzd = invView === "uzd";
    for (const b of document.querySelectorAll("#f-view button")) {
      const on = b.dataset.v === invView;
      b.classList.toggle("active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    }
    $("f-range").hidden = invView === "draft";   // taslaklar tarih aralığına bağlı değil
    $("inv-list-card").hidden = invView === "draft";   // taslak görünümünde boş fatura kartı da görünmez
  }
  function setView(v) {
    if (v === invView) return;
    invView = v;
    try { localStorage.setItem(VIEW_PREF, v); } catch { /* gizli pencere: yalnızca bu yüklemede */ }
    renderView();
    loadInvoices();
  }

  let listSeq = 0, listLoading = 0;
  /** Listede açık sayfa içi onay, süren işlem ya da okunmamış sonuç var: otomatik yenileme bunları silmesin. */
  const invListBusy = () => !!$("inv-list").querySelector(".send-draft-actions, .send-draft .spinner, .send-draft .alert");

  /** { silent: true }: otomatik yenileme (yükleniyor yazısı yok; hata ya da meşgulse eski liste kalır ve false döner). */
  async function loadInvoices(opts) {
    const silent = !!(opts && opts.silent === true);
    renderView();
    if (invView === "draft") {   // yalnız taslaklar: fatura listesi ve özeti gizli, sunucuya fatura isteği gitmez
      if (silent) return false;
      ++listSeq;   // uçuştaki fatura yanıtı taslak listesinin üzerine yazmasın
      clear($("inv-list")); clear($("inv-summary")); clear($("inv-warnings")); lastInvoices = null;
      $("f-error").textContent = "";
      renderSavedDrafts().catch(() => {});
      return true;
    }
    if (silent && (listLoading || invListBusy())) return false;
    if (!silent) { renderSavedDrafts().catch(() => {}); $("f-error").textContent = ""; }
    const from = $("f-from").value, to = $("f-to").value;
    if (!from || !to) { if (!silent) $("f-error").textContent = "Başlangıç ve bitiş tarihini seçin."; return true; }
    if (from > to) { if (!silent) $("f-error").textContent = "Başlangıç tarihi bitiş tarihinden sonra olamaz."; return true; }
    const seq = silent ? listSeq : ++listSeq;   // hızlı ardışık filtrede eski yanıt yenisinin üzerine yazmasın
    const list = $("inv-list"), head = $("inv-summary"), warn = $("inv-warnings");
    const url = "/invoices?from=" + encodeURIComponent(from) + "&to=" + encodeURIComponent(to) + (includeWolvox() ? "&include=wolvox" : "");
    let r;
    if (silent) {
      try { r = await apiAuto(url); } catch { return false; }
      if (r.error_code || seq !== listSeq || invListBusy()) return false;
    } else {
      clear(head); clear(warn); lastInvoices = null;
      clear(list).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Faturalar yükleniyor…"));
      listLoading++;
      try { r = await api(url); }
      catch (e) { if (seq === listSeq) { clear(list); alerts(warn, [e.message], "alert-error"); } return true; }
      finally { listLoading--; }
      if (seq !== listSeq) return true;
    }
    clear(list); clear(head); clear(warn);
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); return true; }
    alerts(warn, r.warnings, "alert-warn");
    if (onlyUzd) {
      r.items = r.items.filter((x) => x.source === "UZAKTAN_DESTEK");
      r.count = r.items.length;
      r.total_tl = r.items.filter((x) => x.in_wolvox !== false && !x.cancelled).reduce((t, x) => t + (x.total || 0), 0);
    }
    lastInvoices = r;
    drawInvoices(r);
    return true;
  }

  let lastInvoices = null;
  const invoiceHay = (x) => [x.invoice_no, x.edm_no, x.wolvox_no, x.customer_name, x.customer_code, x.username,
    x.source === "UZAKTAN_DESTEK" ? "uzaktan destek" : "", x.source === "WOLVOX" || x.source === "WOLVOX_UNSENT" ? "wolvox" : ""].join(" ");
  /** Fatura listesini çizer; arama kutusu (cari, fatura no, kesen) burada uygulanır, sunucuya gitmez. */
  function drawInvoices(r) {
    const list = clear($("inv-list")), head = clear($("inv-summary"));
    const qw = searchWords();
    const items = qw.length ? r.items.filter((x) => wordsMatch(invoiceHay(x), qw)) : r.items;
    const total = qw.length ? items.filter((x) => x.in_wolvox !== false && !x.cancelled).reduce((t, x) => t + (x.total || 0), 0) : (r.total_tl || 0);
    head.append(
      el("div", {}, el("h2", { text: (qw.length ? items.length + " / " + r.count : r.count) + " fatura" }),
        el("span", { class: "muted", text: shortDate(r.from) + " – " + shortDate(r.to) + " · fatura tarihine göre" +
          (onlyUzd ? " · yalnız Uzaktan Destek" : r.include_wolvox ? " · " + (r.wolvox_count || 0) + " tanesi WOLVOX'tan (gönderilen ve gönderilmemiş)" : "") })),
      el("div", { class: "list-total", title: "KDV dahil, TL (WOLVOX'ta silinenler hariç)", text: TL(total) }));
    if (qw.length && !items.length) { list.append(el("div", { class: "list-empty", text: "Aramaya uyan fatura yok." })); return; }
    if (!r.items.length && onlyUzd) { list.append(el("div", { class: "list-empty", text: "Bu aralıkta Uzaktan Destek faturası yok." })); return; }
    if (!r.items.length) { list.append(el("div", { class: "list-empty", text: r.include_wolvox ? "Bu aralıkta kesilen ya da WOLVOX'tan gönderilen fatura yok." : "Bu aralıkta Kolay Fatura'dan kesilen fatura yok." })); return; }
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table inv-table" },
      el("thead", {}, el("tr", {},
        el("th", { text: "Tarih" }), el("th", { text: "Fatura no" }), el("th", { text: "Cari" }),
        el("th", { class: "num", text: "Tutar (KDV dahil)" }), el("th", { text: "Durum" }), el("th"))),
      el("tbody", {}, items.map((x) => {
        const [label, cls] = invoiceStatus(x);
        const unsent = x.source === "WOLVOX_UNSENT";
        const fromWolvox = x.source === "WOLVOX" || unsent;
        return el("tr", { class: x.in_wolvox === false || x.cancelled ? "deleted" : null },
          el("td", { class: "date" }, el("strong", { text: shortDate(x.invoice_date) }),
            el("small", { text: (fromWolvox && !unsent ? "Gönderim " : "Kesim ") + shortTime(x.cut_at), title: fromWolvox && !unsent ? "WOLVOX'tan EDM'ye gönderim zamanı" : "Kesim zamanı" }),
            el("small", { text: (fromWolvox ? "WOLVOX: " : "Kesen ") + (x.username || "-") })),
          el("td", { class: "no" }, el("strong", { text: x.invoice_no || "Numarasız" }),
            fromWolvox ? el("span", { class: "src-tag", title: unsent ? "WOLVOX'ta kesildi, EDM'ye gönderilmedi" : "WOLVOX'tan kesilip EDM'ye gönderildi", text: "WOLVOX" }) : null,
            x.edm_no && x.wolvox_no && x.wolvox_no !== x.edm_no ? el("small", { text: "WOLVOX " + x.wolvox_no }) : null),
          el("td", { class: "cust" }, el("strong", { text: x.customer_name || x.customer_code || "-" }),
            x.customer_name && x.customer_code ? el("small", { text: x.customer_code }) : null, uzdTag(x)),
          el("td", { class: "num amount" }, el("strong", { text: x.total !== null && x.total !== undefined ? TL(x.total) : "-" }),
            x.document_currency === "USD" ? el("small", { text: x.total_usd !== null && x.total_usd !== undefined ? AMT(x.total_usd, "USD") + " · USD belge" : "USD belge" }) : null),
          el("td", { class: "status" }, badge(label, cls)),
          el("td", { class: "actions" }, pdfButton(x), sendDraftButton(x), trashButton(x)));
      })))));
  }

  // ---------- Uzaktan Destek (#uzaktan-destek): panelden gelen taslaklar ----------
  // Onay sayfa içi iki adımlıdır (confirm() gömülü tarayıcıda görünmez). Sunucu her şeyi yeniden doğrular; kullanıcı gördüğü içeriğin
  // özetini (content_hash) gönderir, içerik bu arada değiştiyse onay reddedilir.
  const uz = { filter: "pending", items: [], open: null, seq: 0, busy: false, sig: null, dirty: false };   // sig: çizilen ayrıntı; dirty: açık form
  const kurusTL = (k) => k === null || k === undefined ? "-" : TL(k / 100);
  const uzApi = (id, action) => "/uzd/invoices" + (id ? "/" + encodeURIComponent(id) : "") + (action ? "/" + action : "");

  const UZ_ALERT = {
    EDM_DRAFT_REMOVED_WOLVOX_PRESENT: "EDM'deki taslak silinmiş; fatura WOLVOX'ta duruyor.",
    WOLVOX_REMOVED_EDM_PRESENT: "Fatura WOLVOX'ta silinmiş / iptal edilmiş ama EDM'de belge duruyor. EDM portalından kontrol edin.",
    AMOUNT_CHANGED_IN_WOLVOX: "Tutar WOLVOX'ta değiştirilmiş; panelin gönderdiğinden farklı.",
    NUMBER_CHANGED: "Fatura numarası değişmiş.",
    EDM_UPLOAD_FAILED: "EDM'ye yükleme başarısız oldu.",
    EDM_REJECTED: "Alıcı faturayı reddetti.",
  };

  function uzState(x) {
    const removed = (x.alerts || []).includes("EDM_DRAFT_REMOVED_WOLVOX_PRESENT");
    switch (x.state) {
      case "pending_approval": return ["Onay bekliyor", "badge-warn", "clock"];
      case "processing": return ["İşleniyor", "badge-info", "clock"];
      case "rejected": return ["Reddedildi", "badge-danger", "x"];
      case "failed": return x.customer_pending ? ["Cari bekliyor", "badge-warn", "clock"]
        : [x.closed ? "Yerine yeni sürüm geldi" : x.failure_stage === "write" ? "Yazım başarısız" : "Alınamadı", x.closed ? "" : "badge-danger", "alert"];
      case "written_no_number": return ["WOLVOX'a yazıldı · numara yok", "badge-warn", "alert"];
      case "numbered_not_sent": return removed ? ["EDM taslağı silinmiş", "badge-danger", "alert"]
        : x.edm_state === "draft" ? ["EDM'de taslak · gönderilmedi", "badge-info", "doc"] : ["Gönderim doğrulanmadı", "badge-warn", "alert"];
      case "invoiced": return (x.alerts || []).includes("EDM_REJECTED") ? ["Alıcı reddetti", "badge-danger", "x"] : ["Faturalandı", "badge-ok", "check"];
      case "voided": return ["WOLVOX'ta silinmiş / iptal", "badge-danger", "trash"];
      default: return [x.state || "-", "", "doc"];
    }
  }
  const uzNeedsAttention = (x) => !x.closed && ((x.alerts || []).length > 0 || ["failed", "written_no_number", "voided", "processing"].includes(x.state));
  /** Personelin işlemini bekleyen: onay ya da cari açma. */
  const uzWaiting = (x) => x.state === "pending_approval" || !!x.customer_pending;

  function setUzdCount(n) {
    const b = $("nav-uzd-count");
    b.textContent = String(n);
    b.hidden = !n;
  }

  async function refreshUzdBadge() {
    let s;
    try { s = await api("/uzd/summary"); } catch { return; }
    if (s && !s.error_code) setUzdCount(s.pending || 0);
  }

  async function loadUzd() {
    if (!state.me || !state.me.uzd) {
      clear($("uz-summary")); clear($("uz-warnings")); $("uz-detail").hidden = true;
      clear($("uz-list")).append(el("div", { class: "list-empty", text: "Bu şirkette destek paneli bağlantısı açık değil." }));
      return;
    }
    const seq = ++uz.seq;
    clear($("uz-warnings"));
    clear($("uz-list")).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Taslaklar yükleniyor…"));
    let r;
    try { r = await api(uzApi()); }
    catch (e) { if (seq === uz.seq) { clear($("uz-list")); alerts($("uz-warnings"), [e.message], "alert-error"); } return; }
    if (seq !== uz.seq) return;
    if (r.error_code) { clear($("uz-list")); alerts($("uz-warnings"), r.errors, "alert-error"); return; }
    uz.items = r.items || [];
    setUzdCount(uz.items.filter(uzWaiting).length);
    renderUzdList();
  }

  function renderUzdList() {
    const list = clear($("uz-list")), head = clear($("uz-summary"));
    const items = uz.items.filter((x) => uz.filter === "all" ? true : uz.filter === "attention" ? uzNeedsAttention(x)
      : uz.filter === "customers" ? !!x.customer_pending : uzWaiting(x));
    head.append(el("div", {}, el("h2", { text: items.length + " kayıt" }),
      el("span", { class: "muted", text: uz.items.filter((x) => x.state === "pending_approval").length + " onay bekliyor · "
        + (uz.items.some((x) => x.customer_pending) ? uz.items.filter((x) => x.customer_pending).length + " cari bekliyor · " : "")
        + uz.items.filter(uzNeedsAttention).length + " dikkat gerektiriyor" })),
      el("div", { class: "list-total", title: "Listelenen kayıtların KDV dahil toplamı", text: kurusTL(items.reduce((t, x) => t + (x.gross_kurus || 0), 0)) }));
    if (!items.length) {
      list.append(el("div", { class: "list-empty", text: uz.filter === "pending" ? "Onay bekleyen taslak yok." : uz.filter === "customers" ? "Cari bekleyen yeni firma yok." : uz.filter === "attention" ? "Dikkat gerektiren kayıt yok." : "Panelden henüz taslak gelmedi." }));
      return;
    }
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table uz-table" },
      el("thead", {}, el("tr", {}, el("th", { text: "Kaynak / dönem" }), el("th", { text: "Cari" }), el("th", { class: "num", text: "Tutar (KDV dahil)" }), el("th", { text: "Durum" }), el("th"))),
      el("tbody", {}, items.map((x) => {
        const [label, cls, ic] = uzState(x);
        const act = x.can_approve || x.customer_pending;
        return el("tr", { class: uz.open === x.external_id ? "selected" : null },
          el("td", {}, badge(x.source_label, "badge-info src-uzd", "headset"), el("small", { text: (x.statement_no || "-") + " · " + (x.line_count || 0) + " kalem" + (x.adjusted ? " · düzenlendi" : "") }),
            el("small", { text: "Geldi " + shortTime(x.created_at) })),
          el("td", { class: "cust" }, el("strong", { text: x.customer_name || x.panel_customer_name || "-" }), el("small", { text: x.customer_code || (x.customer_pending ? "Yeni cari · " + (x.panel_tax_id || "") : "Cari eşleşmedi") })),
          el("td", { class: "num amount" }, el("strong", { text: kurusTL(x.gross_kurus) })),
          el("td", { class: "status" }, badge(label, cls, ic), x.official_no ? el("small", { text: x.official_no }) : x.wolvox_no ? el("small", { text: "WOLVOX " + x.wolvox_no }) : null),
          el("td", { class: "actions" }, el("button", { class: "btn btn-sm " + (act ? "btn-primary" : "btn-ghost"), type: "button",
            onclick: () => openUzd(x.external_id) }, icon("eye"), el("span", { text: act ? "İncele" : "Ayrıntı" }))));
      })))));
  }

  async function openUzd(id, notice) {
    uz.open = id;
    uz.sig = null; uz.dirty = false;
    renderUzdList();
    const box = clear($("uz-detail"));
    box.hidden = false;
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Ayrıntı yükleniyor…"));
    let d;
    try { d = await api(uzApi(id)); }
    catch (e) { clear(box); alerts(box, [e.message], "alert-error"); return; }
    if (uz.open !== id) return;
    if (d.error_code) { clear(box); alerts(box, d.errors, "alert-error"); return; }
    if (d.record.rate_required && d.record.can_approve) await ensureRate();
    if (uz.open !== id) return;
    renderUzdDetail(d, notice);
    box.scrollIntoView({ block: "start", behavior: "smooth" });
  }

  function closeUzd() {
    uz.open = null;
    uz.sig = null; uz.dirty = false;
    $("uz-detail").hidden = true;
    renderUzdList();
  }

  const uzTicketList = (nos) => nos.map((t) => "T-" + t).join(", ");
  /** Kalemin bağlı olduğu talep(ler): tek talepte tarih, birleştirilmiş kalemde talep sayısı (uzun listede ilk 4). */
  function uzTickets(nos, date) {
    if (nos.length === 1) return [el("strong", { text: "T-" + nos[0] }), el("small", { text: date ? shortDate(date) : "-" })];
    return [el("strong", { title: uzTicketList(nos), text: uzTicketList(nos.slice(0, 4)) + (nos.length > 4 ? " …" : "") }),
      el("small", { text: nos.length + " talep birleştirildi" })];
  }

  /** Çok şirketli kurulumda faturanın kesileceği şirket ("007 · Ad"); tek şirkette null. */
  const uzCompany = () => state.me && state.me.company && document.body.classList.contains("multi-company")
    ? state.me.company.code + " · " + state.me.company.name : null;

  function uzBanner(x, close) {
    return el("div", { class: "uz-banner" }, icon("headset"), el("div", {}, el("strong", { text: x.source_label + " faturası" }),
      uzCompany() ? el("span", { class: "uz-company", text: "Şirket: " + uzCompany() }) : null,
      el("span", { text: "Destek panelinden geldi · " + x.external_id })),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: close, "aria-label": "Ayrıntıyı kapat" }, icon("x"), el("span", { text: "Kapat" })));
  }

  function uzAdjustmentNote(x, a) {
    if (!a) return null;
    return el("div", { class: "alert alert-warn uz-adjusted" }, el("div", {},
      el("strong", { text: "Kalemler Mila'da düzenlendi (" + a.by + ", " + shortTime(a.at) + ")" }),
      el("div", { text: "Panelin gönderdiği: " + kurusTL(a.panel_net_kurus) + " · Faturada: " + kurusTL(x.net_kurus) + " (KDV hariç)" }),
      (a.removed_ticket_nos || []).length ? el("div", { text: "Faturadan çıkarılan talepler: " + uzTicketList(a.removed_ticket_nos) }) : null,
      a.reason ? el("div", { text: "Gerekçe: " + a.reason }) : null));
  }

  /** "2.500,50", "2500,5", "2500" ve "2.500" (binlik) → kuruş; geçersizse (sıfır, eksi, 2'den fazla ondalık) null. */
  function uzKurus(text) {
    let s = String(text || "").replace(/\s|₺|TL/gi, "");
    if (/^\d{1,3}(\.\d{3})+$/.test(s)) s = s.replace(/\./g, "");
    const n = parseTr(s);
    if (!(n > 0)) return null;
    const k = Math.round(n * 100);
    return Math.abs(n * 100 - k) > 1e-6 ? null : k;
  }

  /** Onaydan önce kalem düzenleme: açıklama, tutar, çıkarma, birleştirme. Kaydedilene kadar hiçbir şey değişmez. */
  function renderUzdEditor(d) {
    const x = d.record, box = clear($("uz-detail"));
    uz.dirty = true;
    const original = d.original_lines || [];
    const panelNet = original.reduce((t, l) => t + l.amount_kurus, 0);
    const dates = new Map(original.map((l) => [l.ticket_no, l.date]));
    const row = (nos, title, kurus) => ({ nos: nos.slice(), title, amount: money.format(kurus / 100), selected: false });
    let rows = (d.lines || []).map((l) => row(l.ticket_nos, l.title, l.amount_kurus));
    const tbody = el("tbody"), totals = el("dl", { class: "uz-totals" }), out = el("div", {});
    const reason = el("textarea", { rows: "2", maxlength: "500", placeholder: "Örn. anlaşılan indirim, mükerrer talep",
      value: d.adjustment && d.adjustment.reason ? d.adjustment.reason : "" });
    const reasonWrap = el("label", { class: "uz-reason" }, "Gerekçe (tutar değiştiği ya da talep çıkarıldığı için zorunlu; panel bu gerekçeyi görür)", reason);

    const removed = () => {
      const used = new Set(rows.flatMap((r) => r.nos));
      return original.map((l) => l.ticket_no).filter((t) => !used.has(t));
    };
    const sum = (list) => list.every((r) => uzKurus(r.amount) !== null) ? list.reduce((t, r) => t + uzKurus(r.amount), 0) : null;
    const needsReason = () => sum(rows) !== panelNet || removed().length > 0;

    const paintTotals = () => {
      const net = sum(rows), gone = removed();
      clear(totals).append(
        el("dt", { text: "Panelin gönderdiği (KDV hariç)" }), el("dd", { text: kurusTL(panelNet) }),
        el("dt", { class: "grand", text: "Faturada (KDV hariç)" }), el("dd", { class: "grand", text: net === null ? "Tutarları kontrol edin" : kurusTL(net) }));
      if (net !== null && net !== panelNet)
        totals.append(el("dt", { text: "Fark" }), el("dd", { class: "uz-diff", text: (net > panelNet ? "+" : "−") + kurusTL(Math.abs(net - panelNet)) }));
      if (gone.length) totals.append(el("dt", { text: "Çıkarılan talepler" }), el("dd", { class: "uz-diff", text: uzTicketList(gone) }));
      reasonWrap.hidden = !needsReason();
    };

    const paintRows = () => {
      clear(tbody).append(...rows.map((r, i) => {
        const check = el("input", { type: "checkbox", checked: r.selected, "aria-label": "Birleştirmek için seç" });
        check.addEventListener("change", () => { r.selected = check.checked; });
        const title = el("input", { type: "text", maxlength: "250", value: r.title, "aria-label": "Kalem açıklaması" });
        title.addEventListener("input", () => { r.title = title.value; });
        const amount = el("input", { type: "text", inputmode: "decimal", value: r.amount, "aria-label": "Tutar (KDV hariç)" });
        amount.addEventListener("input", () => { r.amount = amount.value; paintTotals(); });
        return el("tr", {}, el("td", { class: "uz-check" }, check),
          el("td", {}, uzTickets(r.nos, dates.get(r.nos[0]))), el("td", { class: "uz-title" }, title), el("td", { class: "uz-amount" }, amount),
          el("td", { class: "actions" }, el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Kalemi faturadan çıkar", "aria-label": "Kalemi faturadan çıkar",
            disabled: rows.length === 1 ? "disabled" : null, onclick: () => { rows.splice(i, 1); paintRows(); } }, icon("trash"))));
      }));
      paintTotals();
    };

    const merge = (list) => {
      clear(out);
      if (list.length < 2) { alerts(out, ["Birleştirmek için en az iki kalem seçin."], "alert-error"); return; }
      const total = sum(list);
      if (total === null) { alerts(out, ["Birleştirmeden önce tutarları düzeltin."], "alert-error"); return; }
      const merged = row(list.flatMap((r) => r.nos), x.source_label, total);
      const at = rows.indexOf(list[0]);
      rows = rows.filter((r) => !list.includes(r));
      rows.splice(at, 0, merged);
      paintRows();
    };

    const save = async () => {
      if (uz.busy) return;
      clear(out);
      const problems = [];
      rows.forEach((r, i) => {
        if (!r.title.trim()) problems.push((i + 1) + ". kalemin açıklaması boş.");
        if (uzKurus(r.amount) === null) problems.push((i + 1) + ". kalemin tutarı geçersiz.");
      });
      if (!problems.length && needsReason() && reason.value.trim().length < 3) problems.push("Gerekçe en az 3 karakter olmalı.");
      if (problems.length) { alerts(out, problems, "alert-error"); return; }
      const body = {
        content_hash: d.content_hash,
        reason: needsReason() ? reason.value.trim() : null,
        lines: rows.map((r) => ({ ticket_nos: r.nos, title: r.title.trim(), amount_kurus: uzKurus(r.amount) })),
      };
      uz.busy = true;
      for (const b of box.querySelectorAll("button, input, textarea")) b.disabled = true;
      clear(out).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Kaydediliyor…"));
      let r;
      try { r = await api(uzApi(x.external_id, "lines"), { method: "POST", body }); }
      catch (e) { r = { error_code: "NETWORK", errors: [e.message] }; }
      uz.busy = false;
      if (r.error_code) {
        for (const b of box.querySelectorAll("button, input, textarea")) b.disabled = false;
        paintRows();
        clear(out); alerts(out, r.errors && r.errors.length ? r.errors : ["Kaydedilemedi."], "alert-error");
        return;
      }
      await loadUzd();
      await openUzd(x.external_id, { ok: ["Kalemler kaydedildi. Onaylamadan önce toplamı kontrol edin."] });
    };

    box.append(uzBanner(x, closeUzd),
      el("h3", { text: "Kalemleri düzenle" }),
      el("div", { class: "uz-buttons uz-tools" },
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Seçilenleri birleştir", onclick: () => merge(rows.filter((r) => r.selected)) }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Tümünü tek kaleme birleştir", onclick: () => merge(rows.slice()) }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: () => {
          rows = original.map((l) => row([l.ticket_no], l.title, l.amount_kurus));
          clear(out); paintRows();
        } }, icon("refresh"), el("span", { text: "Panel kalemlerine dön" }))),
      el("div", { class: "table-wrap" }, el("table", { class: "table uz-edit" },
        el("thead", {}, el("tr", {}, el("th"), el("th", { text: "Talep" }), el("th", { text: "Faturada görünecek kalem" }), el("th", { class: "num", text: "Tutar (KDV hariç)" }), el("th"))),
        tbody)),
      totals,
      el("p", { class: "muted", text: "KDV ve genel toplam kaydedince hesaplanır." }),
      reasonWrap, out,
      el("div", { class: "uz-buttons uz-save" },
        el("button", { class: "btn btn-primary btn-lg", type: "button", onclick: save }, icon("check"), el("span", { text: "Kaydet" })),
        el("button", { class: "btn btn-ghost btn-lg", type: "button", text: "Vazgeç", onclick: () => openUzd(x.external_id) })));
    paintRows();
    box.scrollIntoView({ block: "start", behavior: "smooth" });
  }

  function renderUzdDetail(d, notice) {
    const x = d.record, box = clear($("uz-detail"));
    uz.sig = JSON.stringify(d); uz.dirty = false;
    const [label, cls, ic] = uzState(x);
    const fact = (name, value, sub) => el("div", { class: "uz-fact" }, el("small", { text: name }), el("strong", { text: value }), sub ? el("span", { class: "muted", text: sub }) : null);
    box.append(...[
      uzBanner(x, closeUzd),
      el("div", { class: "uz-facts" },
        fact("Cari (WOLVOX)", x.customer_name || "Eşleşmedi", x.customer_code),
        fact("Paneldeki firma adı", x.panel_customer_name || "-"),
        fact("Döküm no", x.statement_no || "-", "Sürüm " + x.revision),
        el("div", { class: "uz-fact" }, el("small", { text: "Durum" }), badge(label, cls, ic), x.official_no ? el("strong", { text: x.official_no }) : x.wolvox_no ? el("span", { class: "muted", text: "WOLVOX " + x.wolvox_no }) : null)),
      uzAdjustmentNote(x, d.adjustment),
      el("div", { class: "table-wrap" }, el("table", { class: "table uz-lines" },
        el("thead", {}, el("tr", {}, el("th", { text: "Talep" }), el("th", { text: "Faturada görünecek kalem" }), el("th", { class: "num", text: "Tutar (KDV hariç)" }))),
        el("tbody", {}, (d.lines || []).map((l) => el("tr", {},
          el("td", {}, uzTickets(l.ticket_nos, l.date)),
          el("td", { text: l.title }), el("td", { class: "num", text: kurusTL(l.amount_kurus) })))))),
      x.customer_pending
        ? el("dl", { class: "uz-totals" }, el("dt", { class: "grand", text: "Toplam (KDV hariç)" }),
          el("dd", { class: "grand", text: kurusTL((d.lines || []).reduce((t, l) => t + l.amount_kurus, 0)) }))
        : el("dl", { class: "uz-totals" },
          el("dt", { text: "Ara toplam (KDV hariç)" }), el("dd", { text: kurusTL(x.net_kurus) }),
          el("dt", { text: "KDV" + (x.vat_rate !== null && x.vat_rate !== undefined ? " %" + num.format(x.vat_rate) : "") }), el("dd", { text: kurusTL(x.vat_kurus) }),
          el("dt", { class: "grand", text: "Genel toplam" }), el("dd", { class: "grand", text: kurusTL(x.gross_kurus) })),
      uzCustomerForm(d),
      d.invoice_note ? el("p", { class: "muted uz-note", text: "Fatura notu: " + d.invoice_note }) : null,
    ].filter(Boolean));
    const msgs = el("div", { id: "uz-msgs" });
    box.append(msgs);
    if (notice) { alerts(msgs, notice.ok, "alert-ok"); alerts(msgs, notice.error, "alert-error"); alerts(msgs, notice.warn, "alert-warn"); }
    alerts(msgs, (x.alerts || []).map((a) => UZ_ALERT[a] || a), "alert-warn");
    if (x.error && x.state === "failed") alerts(msgs, x.error.errors, x.customer_pending ? "alert-warn" : "alert-error");
    if (x.rejection) alerts(msgs, ["Reddedildi (" + (x.rejection.by || "-") + ", " + shortTime(x.rejection.at) + "): " + x.rejection.reason], "alert-info");
    if (x.can_approve || x.state === "pending_approval") alerts(msgs, x.warnings, "alert-info");
    box.append(uzActions(d));
  }

  /**
   * "Yeni cariler": panelden gelen firmanın WOLVOX'ta kartı yok. Panelin gönderdiği ünvan ve numara hazır gelir; personel eksikleri
   * (vergi dairesi, adres, il, ilçe) tamamlayıp kaydeder → kart "Cari ekle" ile aynı kontrol ve izinlerle açılır → taslak onaya düşer.
   */
  function uzCustomerForm(d) {
    const f = d.customer_form;
    if (!f || !d.record.customer_pending) return null;
    const id = d.record.external_id;
    const field = (label, input, req, wide) => el("label", { class: wide ? "span2" : null },
      el("span", { class: "lbl" }, label, req ? el("span", { class: "req", "aria-hidden": "true", text: " *" }) : null), input);
    const inp = {
      name: el("input", { maxlength: "250", value: f.name || "", placeholder: "Şahısta ad soyad" }),
      tax: el("input", { value: f.tax_number }),
      office: el("input", { maxlength: "250" }),
      address: el("textarea", { rows: "2", maxlength: "250" }),
      city: el("input", { maxlength: "25" }),
      district: el("input", { maxlength: "25" }),
      phone: el("input", { type: "tel", inputmode: "tel", maxlength: "20", placeholder: "0262 123 45 67" }),
      email: el("input", { type: "email", inputmode: "email", maxlength: "60", placeholder: "ornek@firma.com" }),
    };
    inp.tax.disabled = true;   // numara panelden gelir; değiştirilemez
    const grid = el("div", { class: "form-grid" },
      field("Firma ünvanı", inp.name, true, true), field("Vergi / TC numarası", inp.tax, true),
      field("Vergi dairesi", inp.office, true), field("Adres", inp.address, true, true),
      field("İl", inp.city, true), field("İlçe", inp.district, true),
      field("Telefon", inp.phone), field("E-posta", inp.email));
    grid.addEventListener("input", () => { uz.dirty = true; });   // yazılanlar yoklamayla ezilmesin
    const out = el("div", {});
    const writes = !!state.me.card_write;
    const save = el("button", { class: "btn btn-success btn-lg", type: "button" }, icon("check"),
      el("span", { text: writes ? "Kaydet ve cariyi aç" : "Kaydet (prova)" }));
    let busy = false;
    save.addEventListener("click", async () => {
      if (busy) return;
      busy = true; save.disabled = true;
      clear(out).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Cari WOLVOX'ta açılıyor…"));
      let r;
      try {
        r = await api(uzApi(id, "customer"), { method: "POST", body: {
          name: inp.name.value.trim(), tax_office: inp.office.value.trim(), address: inp.address.value.trim(), city: inp.city.value.trim(),
          district: inp.district.value.trim(), phone: inp.phone.value.trim() || null, email: inp.email.value.trim() || null } });
      } catch (e) {
        // Yanıt alınamadı: kart açılmış olabilir → güncel durum yeniden okunur
        busy = false; uz.dirty = false;
        await loadUzd();
        await openUzd(id, { error: [e.message + " Cari açılmış olabilir; aşağıdaki durumdan kontrol edin."] });
        return;
      }
      busy = false;
      if (r.error_code && !r.ok) {
        save.disabled = false;
        clear(out); alerts(out, r.errors && r.errors.length ? r.errors : ["Cari açılamadı."], "alert-error"); alerts(out, r.warnings, "alert-warn");
        return;
      }
      uz.dirty = false;
      await loadUzd();
      const inv = r.invoice || {};
      const notice = r.dry_run ? { warn: ["Prova modu: cari WOLVOX'ta açılmadı. " + (r.warnings || []).join(" ")] }
        : inv.error_code ? { ok: ["Cari açıldı: " + r.card_code + "."], warn: ["Taslak henüz onaya düşmedi: " + (inv.errors || []).join(" ")] }
        : { ok: ["Cari açıldı: " + r.card_code + ". Taslak onay bekliyor."], warn: r.warnings || [] };
      await openUzd(id, notice);
    });
    return el("section", { class: "uz-new-customer" },
      el("strong", { text: "Yeni cari: bilgileri tamamlayın" }),
      el("p", { class: "muted", text: "Ünvan ve numara panelden geldi. Eksikleri tamamlayıp kaydedin: cari WOLVOX'ta açılır ve taslak onaya düşer. e-Fatura / e-Arşiv türü GİB'den otomatik belirlenir." }),
      grid, out, el("div", { class: "form-actions" }, save));
  }

  function uzActions(d) {
    const x = d.record;
    const wrap = el("div", { class: "uz-actions" });
    const area = el("div", { class: "uz-action-area" });
    const out = el("div", {});
    const writes = !(state.me.dry_run || !state.me.write_allowed);
    const effect = !writes ? "Prova modu: WOLVOX'a yazılmaz, yalnızca kontrol edilir."
      : state.me.e_belge && state.me.edm_upload ? "Onaylayınca fatura WOLVOX'a yazılır ve EDM'ye TASLAK yüklenir. Resmi gönderimi EDM portalından siz yaparsınız."
      : "Onaylayınca fatura WOLVOX'a yazılır. EDM yüklemesi kapalı: EDM'ye hiçbir şey gitmez.";
    let rateInput = null, checked = null;

    const idle = () => {
      clear(out);
      uz.dirty = false;
      if ($("uz-changed")) uzLive.uzStale = true;   // form kapandı: güncel hal bir sonraki yoklamada çizilir
      const buttons = el("div", { class: "uz-buttons" });
      if (x.can_approve) buttons.append(el("button", { class: "btn btn-success btn-lg", type: "button", onclick: askApprove }, icon("check"),
        el("span", { text: x.failure_stage === "write" ? "Yeniden dene" : "Onayla" })));
      // Cari WOLVOX'tan elle açıldıysa: taslağı yeniden değerlendir
      if (x.customer_pending) buttons.append(el("button", { class: "btn btn-ghost btn-lg", type: "button", onclick: recheck },
        icon("refresh"), el("span", { text: "Cari açıldı, yeniden kontrol et" })));
      if (d.can_edit) buttons.append(el("button", { class: "btn btn-ghost btn-lg", type: "button", onclick: () => renderUzdEditor(d) }, icon("doc"), el("span", { text: "Kalemleri düzenle" })));
      if (x.can_reject) buttons.append(el("button", { class: "btn btn-ghost btn-lg", type: "button", onclick: askReject }, icon("x"), el("span", { text: "Reddet" })));
      if (x.can_retry_edm) buttons.append(el("button", { class: "btn btn-primary", type: "button", onclick: retryEdm }, icon("refresh"), el("span", { text: "EDM'ye yeniden dene" })));
      if (x.official_no) buttons.append(el("button", { class: "btn btn-ghost", type: "button", onclick: (ev) => previewPdf(x.external_id, x.official_no, ev.currentTarget) }, icon("eye"), el("span", { text: "PDF" })));
      clear(area).append(buttons);
    };

    const askApprove = () => {
      clear(out);
      uz.dirty = true;
      let value = null;
      if (x.rate_required) {
        const suggested = state.rate > 0 ? state.rate : tcmbSell();
        const tc = state.rateInfo && state.rateInfo.tcmb;
        rateInput = el("input", { inputmode: "decimal", value: suggested ? rate4.format(suggested) : "", "aria-label": "Dolar kuru" });
        value = el("div", { class: "rate-box" },
          el("label", {}, "Dolar kuru (1 $ = ₺)", el("span", { class: "rate-input" }, rateInput, el("span", { class: "muted", text: "₺" }))),
          el("div", { class: "rate-meta" },
            el("span", { text: "Cari dolar takipli. Fatura TL kesilir; bu kur WOLVOX'a carinin dolar karşılığı için yazılır." }),
            tc && tc.sell > 0 ? el("span", {}, "TCMB döviz satış: ", el("strong", { text: rate4.format(tc.sell) }), " (" + shortDate(tc.date) + ")")
              : el("span", { class: "stale", text: "TCMB kuru alınamadı; güncel kuru elle girin." })));
      }
      let confirmBox = null;
      if (x.failure_stage === "write") {
        checked = el("input", { type: "checkbox" });
        confirmBox = el("label", { class: "check-line" }, checked, el("span", { text: "WOLVOX'ta bu faturanın oluşmadığını kontrol ettim." }));
      }
      clear(area).append(...[value, confirmBox,
        el("div", { class: "alert alert-info" }, el("div", { text: (uzCompany() ? "Fatura " + uzCompany() + " şirketine kesilecek. " : "") + effect })),
        el("div", { class: "uz-buttons" },
          el("button", { class: "btn btn-success btn-lg", type: "button", onclick: approve }, icon("check"), el("span", { text: writes ? "Evet, onayla" : "Evet, prova et" })),
          el("button", { class: "btn btn-ghost btn-lg", type: "button", onclick: idle, text: "Vazgeç" }))].filter(Boolean));
    };

    const approve = async () => {
      const body = { content_hash: d.content_hash };
      if (x.rate_required) {
        const rate = parseTr(rateInput.value);
        if (!(rate > 0)) { clear(out); alerts(out, ["Dolar kurunu girin."], "alert-error"); return; }
        body.exchange_rate = round(rate, 4);
      }
      if (x.failure_stage === "write") {
        if (!checked.checked) { clear(out); alerts(out, ["Önce WOLVOX'ta faturanın oluşmadığını kontrol edip kutuyu işaretleyin."], "alert-error"); return; }
        body.confirm_not_in_wolvox = true;
      }
      await run("Onaylanıyor… (WOLVOX ve EDM'ye bağlanılıyor)", uzApi(x.external_id, "approve"), body, (r) => ({
        ok: r.dry_run ? [] : r.ok ? [r.e_invoice && r.e_invoice.invoice_no ? "Onaylandı. EDM'ye taslak yüklendi: " + r.e_invoice.invoice_no : "Onaylandı. Fatura WOLVOX'a yazıldı."] : [],
        error: r.errors || [],
        warn: r.warnings || [],
      }));
    };

    const askReject = () => {
      clear(out);
      uz.dirty = true;
      const reason = el("textarea", { rows: "3", maxlength: "500", placeholder: "Neyin düzeltilmesi gerekiyor? Panel bu gerekçeyi görür." });
      clear(area).append(el("label", {}, "Ret gerekçesi", reason),
        el("div", { class: "uz-buttons" },
          el("button", { class: "btn btn-danger-solid", type: "button", text: "Evet, reddet", onclick: () => {
            if (reason.value.trim().length < 3) { clear(out); alerts(out, ["Gerekçe en az 3 karakter olmalı."], "alert-error"); return; }
            run("Reddediliyor…", uzApi(x.external_id, "reject"), { reason: reason.value.trim() }, () => ({ ok: ["Taslak reddedildi. Panel düzeltip yeni sürüm gönderebilir."] }));
          } }),
          el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: idle })));
    };

    const recheck = () => run("WOLVOX'ta cari aranıyor…", uzApi(x.external_id, "recheck"), {}, (r) => ({
      ok: r.error_code ? [] : ["Cari bulundu; taslak onay bekliyor."], error: r.errors || [], warn: r.warnings || [],
    }));

    const retryEdm = () => run("EDM'ye yükleniyor…", "/invoices/" + encodeURIComponent(x.external_id) + "/edm-retry", {}, (r) => ({
      ok: r.e_invoice && r.e_invoice.invoice_no ? ["EDM'ye taslak yüklendi: " + r.e_invoice.invoice_no] : [], error: r.errors || [], warn: r.warnings || [],
    }));

    async function run(text, path, body, toNotice) {
      if (uz.busy) return;
      uz.busy = true;
      for (const b of wrap.querySelectorAll("button, input, textarea")) b.disabled = true;
      clear(out).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), text));
      let r;
      try { r = await api(path, { method: "POST", body }); }
      catch (e) {
        // Yanıt alınamadı: işlem yapılmış olabilir → güncel durum yeniden okunur
        uz.busy = false;
        await loadUzd();
        await openUzd(x.external_id, { error: [e.message + " İşlemin sonucunu aşağıdaki durumdan kontrol edin."] });
        return;
      }
      uz.busy = false;
      if (r.error_code && !r.external_id) {
        for (const b of wrap.querySelectorAll("button, input, textarea")) b.disabled = false;
        clear(out); alerts(out, r.errors && r.errors.length ? r.errors : ["İşlem yapılamadı."], "alert-error");
        return;
      }
      await loadUzd();
      await openUzd(x.external_id, toNotice(r));
      if (moduleOn("fatura")) loadRecent();
    }

    wrap.append(area, out);
    idle();
    return wrap;
  }

  // ---------- Uzaktan Destek: ekranların sayfa yenilemeden güncellenmesi ----------
  // Görünür sekmede 8 sn'de bir ucuz "değişti mi" sorgusu; damga değişince açık ekran sessizce yeniden okunur. Yoklama oturumu uzatmaz,
  // girişe yönlendirmez; açık düzenleme / onay / ret formu ezilmez (uyarı gösterilir). Sekme arka plandayken durur.
  const UZ_POLL_MS = 8000, UZ_POLL_MAX_MS = 60000;
  const uzLive = { timer: null, stamp: null, delay: UZ_POLL_MS, running: false, uzStale: false, invStale: false };

  /** Otomatik GET: oturum süresini uzatmaz (X-KF-Auto); 401'de girişe yönlendirmez (yarım form kaybolmasın). */
  async function apiAuto(path) {
    const r = await fetch(apiUrl(path), { credentials: "same-origin", headers: withCompany({ "X-KF-Auto": "1" }) });
    if (r.status === 401) return { error_code: "UNAUTHORIZED" };
    const j = await r.json().catch(() => null);
    if (!j || (!r.ok && !j.error_code)) throw new Error("Sunucu hatası (" + r.status + ").");
    return j;
  }

  async function uzPoll() {
    clearTimeout(uzLive.timer);
    if (uzLive.running || document.hidden || !state.me || !state.me.uzd || !moduleOn("uzaktan-destek")) return;
    uzLive.running = true;
    let again = true;
    try {
      const r = await apiAuto("/uzd/changes");
      if (r.error_code === "UNAUTHORIZED") { again = false; return; }   // oturum kapanmış: sekmeye dönünce yeniden denenir
      if (r.error_code || !r.stamp) throw new Error("yoklama");
      setUzdCount(r.pending || 0);
      if (uzLive.stamp !== null && r.stamp !== uzLive.stamp) uzLive.uzStale = uzLive.invStale = true;
      uzLive.stamp = r.stamp;
      if (uzLive.uzStale && !$("uzd-view").hidden && await refreshUzdSilently()) uzLive.uzStale = false;
      if (uzLive.invStale && !$("invoices-view").hidden && await loadInvoices({ silent: true })) uzLive.invStale = false;
      uzLive.delay = UZ_POLL_MS;
    } catch { uzLive.delay = Math.min(uzLive.delay * 2, UZ_POLL_MAX_MS); }
    finally {
      uzLive.running = false;
      if (again) uzLive.timer = setTimeout(uzPoll, uzLive.delay);
    }
  }

  /** Listeyi ve açık ayrıntıyı yerinde günceller. false: şimdi uygun değil, sonraki yoklamada yeniden. */
  async function refreshUzdSilently() {
    if (uz.busy) return false;
    const seq = uz.seq;
    const r = await apiAuto(uzApi());
    if (r.error_code || seq !== uz.seq || uz.busy) return false;
    uz.items = r.items || [];
    setUzdCount(uz.items.filter(uzWaiting).length);
    renderUzdList();
    const id = uz.open;
    if (!id) return true;
    if (uz.sig === null) return true;   // ayrıntı açılıyor (güncel hali kendisi okur) ya da açılamadı
    const d = await apiAuto(uzApi(id));
    if (d.error_code || uz.open !== id || uz.busy) return false;
    if (JSON.stringify(d) === uz.sig) return true;
    if (uz.dirty) { showUzChanged(id); return true; }
    if (d.record.rate_required && d.record.can_approve) await ensureRate();
    if (uz.open !== id || uz.busy || uz.dirty) return false;
    renderUzdDetail(d, { warn: ["Bu kayıt güncellendi."] });
    return true;
  }

  function showUzChanged(id) {
    if ($("uz-changed")) return;
    $("uz-detail").append(el("div", { id: "uz-changed", class: "alert alert-warn uz-changed", role: "status" },
      el("div", {}, el("strong", { text: "Bu kayıt siz bakarken değişti." }),
        el("div", { text: "Yazdıklarınız duruyor. Güncel hali açarsanız yazdıklarınız silinir." })),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Güncel hali göster", onclick: () => openUzd(id) })));
  }

  // ---------- Gelen faturalar (#gelen-faturalar; EDM gelen kutusu, yalnızca okuma) ----------
  const PROFILE = { TEMELFATURA: "Temel", TICARIFATURA: "Ticari", KAMU: "Kamu", IHRACAT: "İhracat", EARSIVFATURA: "e-Arşiv", YOLCUBERABERFATURA: "Yolcu beraber" };
  const INV_TYPE = { SATIS: "Satış", IADE: "İade", TEVKIFAT: "Tevkifat", ISTISNA: "İstisna", OZELMATRAH: "Özel matrah", IHRACKAYITLI: "İhraç kayıtlı" };

  function incomingStatus(x) {
    if (x.response === "ACCEPT" || x.response === "KABUL") return ["Kabul edildi", "badge-ok"];
    if (x.response === "REJECT" || x.response === "RED") return ["Reddedildi", "badge-danger"];
    if (x.profile === "TICARIFATURA") return ["Yanıt bekliyor", "badge-warn"];
    return ["Alındı", "badge-ok"];
  }

  function setIncomingRange(kind) {
    const [f, t] = presetRange(kind);
    $("g-from").value = isoDate(f); $("g-to").value = isoDate(t);
    markIncomingPreset();
    loadIncoming();
  }

  function markIncomingPreset() {
    for (const b of document.querySelectorAll("#g-presets button")) {
      const [f, t] = presetRange(b.dataset.range);
      b.classList.toggle("active", $("g-from").value === isoDate(f) && $("g-to").value === isoDate(t));
    }
  }

  // Toplu PDF: listeden seçilen faturaların PDF'leri sunucudan 10'arlı parçalarla (tek EDM oturumu) alınır, tarayıcıda TEK PDF dosyasında
  // birleştirilip indirilir (liste sırasıyla; her fatura ardışık sayfalar). Birleştirme: js/lib/pdf-lib.min.js (yalnızca gerektiğinde yüklenir).
  const BULK_CHUNK = 10;
  const bulk = { items: new Map(), selected: new Set(), range: "", busy: false, cancel: false, progress: "", message: null };
  const bulkEls = { rows: new Map() };   // { count, all, pdf, clear, cancel, msg, rows } — liste yeniden çizilince yenilenir

  function refreshBulk() {
    if (!bulkEls.count || !bulkEls.count.isConnected) return;
    const total = bulk.items.size, n = bulk.selected.size;
    bulkEls.count.textContent = n ? n + " fatura seçili" : "Toplu PDF için fatura seçin";
    bulkEls.all.checked = total > 0 && n === total;
    bulkEls.all.indeterminate = n > 0 && n < total;
    bulkEls.all.disabled = bulk.busy;
    bulkEls.pdf.disabled = bulk.busy || !n;
    bulkEls.clear.hidden = !n || bulk.busy;
    bulkEls.cancel.hidden = !bulk.busy;
    bulkEls.cancel.disabled = bulk.cancel;
    bulkEls.pdfText.textContent = bulk.busy ? "Hazırlanıyor… " + bulk.progress : "Seçilenleri tek PDF indir";
    bulkEls.pdf.classList.toggle("busy", bulk.busy);
    for (const [uuid, tr] of bulkEls.rows) {
      const on = bulk.selected.has(uuid);
      tr.classList.toggle("selected", on);
      const cb = tr.querySelector("input.sel-box");
      if (cb) { cb.checked = on; cb.disabled = bulk.busy; }
    }
    clear(bulkEls.msg);
    if (bulk.message) bulkEls.msg.append(el("div", { class: "alert " + bulk.message.cls }, el("div", {}, bulk.message.text)));
  }

  function bulkSelectAll(on) {
    bulk.selected = on ? new Set(bulk.items.keys()) : new Set();
    refreshBulk();
  }

  function b64ToBytes(s) {
    const bin = atob(s), out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  // PDF birleştirme kütüphanesi (pdf-lib 1.17.1, MIT; kaynak/sürüm: js/lib/pdf-lib-SOURCE.txt). Yalnızca ilk kullanımda yüklenir, SRI ile doğrulanır.
  const PDFLIB_URL = "js/lib/pdf-lib.min.js";
  const PDFLIB_SRI = "sha384-weMABwrltA6jWR8DDe9Jp5blk+tZQh7ugpCsF3JwSA53WZM9/14PjS5LAJNHNjAI";
  function loadPdfLib() {
    if (window.PDFLib) return Promise.resolve();
    return new Promise((resolve, reject) => {
      const s = document.createElement("script");
      s.src = PDFLIB_URL; s.integrity = PDFLIB_SRI;
      s.onload = () => (window.PDFLib ? resolve() : reject(new Error("PDF birleştirme bileşeni başlatılamadı.")));
      s.onerror = () => reject(new Error("PDF birleştirme bileşeni yüklenemedi; sayfayı yenileyip tekrar deneyin."));
      document.head.append(s);
    });
  }

  /** files: [{ label, data: Uint8Array }] → { bytes, pages, bad: [label] }. Bozuk/okunamayan PDF atlanır, kalanı birleşir. */
  async function mergePdfs(files) {
    const { PDFDocument } = window.PDFLib;
    const out = await PDFDocument.create();
    const bad = [];
    let pages = 0;
    for (let i = 0; i < files.length; i++) {
      try {
        const src = await PDFDocument.load(files[i].data, { ignoreEncryption: true, updateMetadata: false });
        const copied = await out.copyPages(src, src.getPageIndices());
        copied.forEach((p) => out.addPage(p));
        pages += copied.length;
      } catch (e) { bad.push(files[i].label); }
      if (i % 5 === 4) { bulk.progress = "birleştiriliyor " + (i + 1) + "/" + files.length; refreshBulk(); await new Promise((r) => setTimeout(r, 0)); }
    }
    if (!pages) return { bytes: null, pages: 0, bad };
    out.setTitle("Gelen faturalar");
    return { bytes: await out.save(), pages, bad };
  }

  async function downloadIncomingPdf() {
    if (bulk.busy || !bulk.selected.size) return;
    const picked = [...bulk.items.values()].filter((x) => bulk.selected.has(x.uuid));   // liste sırasıyla
    const byUuid = new Map(picked.map((x) => [x.uuid.toUpperCase(), x]));
    const range = bulk.range;
    Object.assign(bulk, { busy: true, cancel: false, progress: "0/" + picked.length, message: null });
    refreshBulk();
    const files = [], failed = [];
    let streak = 0, stopped = null;
    const fail = (x, why) => failed.push((x.invoice_no || x.uuid) + (why ? " (" + why + ")" : ""));
    try {
      await loadPdfLib();   // önce bileşen: yüklenemezse faturalar boşuna çekilmez
      for (let i = 0; i < picked.length && !bulk.cancel && !stopped; i += BULK_CHUNK) {
        const part = picked.slice(i, i + BULK_CHUNK);
        bulk.progress = i + "/" + picked.length; refreshBulk();
        let r = null, err = null;
        try { r = await api("/incoming/pdfs", { method: "POST", body: { uuids: part.map((x) => x.uuid) } }); }
        catch (e) { err = e.message; }
        if (!err && (r.error_code || !Array.isArray(r.items))) err = (r.errors && r.errors[0]) || "PDF'ler alınamadı.";
        if (err) {   // parçanın tamamı alınamadı; üst üste iki parça başarısızsa dur (EDM kapalı / oturum bitti …)
          part.forEach((x) => fail(x, null));
          if (++streak >= 2) stopped = err;
          continue;
        }
        streak = 0;
        const got = new Set();
        const byId = new Map(r.items.map((it) => [String(it.uuid).toUpperCase(), it]));
        for (const x of part) {   // yanıt sırası değil LİSTE sırası: birleşik PDF'te faturalar listedeki sırayla gelir
          const it = byId.get(x.uuid.toUpperCase());
          if (!it) continue;
          got.add(x.uuid);
          if (it.pdf) files.push({ label: x.invoice_no || x.uuid, data: b64ToBytes(it.pdf) });
          else fail(x, it.error);
        }
        part.filter((x) => !got.has(x.uuid)).forEach((x) => fail(x, "yanıtta yok"));
      }
      if (bulk.cancel) bulk.message = { cls: "alert-warn", text: "İptal edildi; PDF oluşturulmadı." };
      else {
        let merged = { bytes: null, pages: 0, bad: [] };
        if (files.length) {
          bulk.progress = "birleştiriliyor"; refreshBulk();
          merged = await mergePdfs(files);
          if (merged.bytes) saveBlob(new Blob([merged.bytes], { type: "application/pdf" }), "gelen-faturalar_" + range + ".pdf");
        }
        const okCount = files.length - merged.bad.length;
        const left = picked.length - files.length - failed.length;   // durdurulunca hiç denenmeyenler
        const notes = [];
        if (failed.length) notes.push(failed.length + " fatura alınamadı: " + failed.slice(0, 15).join(", ") + (failed.length > 15 ? " …" : "") + ".");
        if (merged.bad.length) notes.push(merged.bad.length + " fatura PDF'i okunamadığı için birleştirilemedi: " + merged.bad.slice(0, 15).join(", ") + (merged.bad.length > 15 ? " …" : "") + ".");
        if (stopped) notes.push("Üst üste iki istek başarısız olduğu için durduruldu" + (left > 0 ? " (" + left + " fatura denenmedi)" : "") + ": " + stopped);
        bulk.message = merged.bytes
          ? { cls: notes.length ? "alert-warn" : "alert-ok", text: okCount + " fatura tek PDF olarak indirildi (" + merged.pages + " sayfa)." + (notes.length ? " " + notes.join(" ") : "") }
          : { cls: "alert-error", text: "PDF indirilemedi. " + notes.join(" ") };
      }
    } catch (e) {
      bulk.message = { cls: "alert-error", text: e.message || "PDF oluşturulamadı." };
    } finally {
      bulk.busy = false; bulk.cancel = false; bulk.progress = "";
      refreshBulk();
    }
  }

  function bulkBar() {
    bulkEls.count = el("span", { class: "bulk-count", "aria-live": "polite" });
    bulkEls.all = el("input", { type: "checkbox", "aria-label": "Tümünü seç", onchange: (ev) => bulkSelectAll(ev.currentTarget.checked) });
    bulkEls.pdfText = el("span");
    bulkEls.pdf = el("button", { class: "btn btn-primary btn-sm", type: "button", title: "Seçilen gelen faturaların EDM'deki PDF'lerini tek bir PDF dosyasında birleştirip indirir", onclick: downloadIncomingPdf },
      icon("download"), bulkEls.pdfText);
    bulkEls.clear = el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: () => bulkSelectAll(false) }, el("span", { text: "Seçimi temizle" }));
    bulkEls.cancel = el("button", { class: "btn btn-ghost btn-sm", type: "button", hidden: true, onclick: () => { bulk.cancel = true; bulkEls.cancel.disabled = true; } }, el("span", { text: "İptal" }));
    bulkEls.msg = el("div", { class: "bulk-msg", "aria-live": "polite" });
    return el("div", { class: "bulk" },
      el("div", { class: "bulk-bar" },
        el("label", { class: "check-line" }, bulkEls.all, el("span", { text: "Tümünü seç (" + bulk.items.size + ")" })),
        bulkEls.count, el("span", { class: "bulk-actions" }, bulkEls.clear, bulkEls.cancel, bulkEls.pdf)),
      bulkEls.msg);
  }

  // ---- Liste: tarih aralığı, liste türü ve arama ----
  // EDM sorgusu tek seferde en çok 93 gün okur; daha uzun aralık 62 günlük dilimlere bölünüp sırayla okunur (en çok 1 yıl) ve tek listede birleşir.
  // Liste türü (Tümü / Alışa işlenecek / İşlenmiş) ve arama okunmuş listeyi tarayıcıda süzer; sunucuya gitmez.
  const IN_SLICE_DAYS = 62, IN_MAX_DAYS = 366, IN_REUSE_MS = 120000;
  const inc = { all: [], view: "all", loaded: false, from: "", to: "", key: "", loadedAt: 0 };
  const incomingDone = (x) => !!(x.processed_wolvox_no || x.in_wolvox);
  const incomingAmount = (x) => x.amount !== null && x.amount !== undefined
    ? money.format(x.amount) + (x.currency && x.currency !== "TRY" ? " " + x.currency : " ₺") : "-";
  const incomingHaystack = (x) => fold([x.invoice_no, x.sender_name, x.sender_tax_id, PROFILE[x.profile], INV_TYPE[x.invoice_type], incomingStatus(x)[0], x.status,
    incomingAmount(x), x.issue_date ? shortDate(x.issue_date) : "", x.processed_wolvox_no].filter(Boolean).join(" "));

  /** [başlangıç, bitiş] (yyyy-aa-gg) → en yeni dilim önde, her biri en çok IN_SLICE_DAYS günlük ve birbiriyle çakışmayan aralıklar. */
  function incomingSlices(from, to) {
    const first = new Date(from + "T00:00:00"), out = [];
    let end = new Date(to + "T00:00:00");
    while (end >= first) {
      const start = new Date(end); start.setDate(start.getDate() - (IN_SLICE_DAYS - 1));
      const s = start < first ? first : start;
      out.push([isoDate(s), isoDate(end)]);
      end = new Date(s); end.setDate(end.getDate() - 1);
    }
    return out;
  }

  function renderIncomingView() {
    for (const b of document.querySelectorAll("#g-view button")) {
      const on = b.dataset.v === inc.view;
      b.classList.toggle("active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    }
  }

  function drawIncoming() {
    const list = clear($("g-list")), head = clear($("g-summary"));
    bulkEls.count = null; bulkEls.rows = new Map();
    for (const id of ["g-count-all", "g-count-todo", "g-count-done"]) $(id).hidden = !inc.loaded;
    if (!inc.loaded) return;
    const qw = fold($("g-q").value).split(/\s+/).filter(Boolean);
    const matched = qw.length ? inc.all.filter((x) => qw.every((w) => x._h.includes(w))) : inc.all;
    const todo = matched.filter((x) => !incomingDone(x)), done = matched.filter(incomingDone);
    $("g-count-all").textContent = matched.length; $("g-count-todo").textContent = todo.length; $("g-count-done").textContent = done.length;
    const shown = inc.view === "todo" ? todo : inc.view === "done" ? done : matched;
    const tl = round(shown.filter((x) => !x.currency || x.currency === "TRY").reduce((s, x) => s + (x.amount || 0), 0), 2);
    const other = shown.filter((x) => x.currency && x.currency !== "TRY").length;
    const filtered = shown.length !== inc.all.length;
    head.append(
      el("div", {}, el("h2", { text: (filtered ? shown.length + " / " + inc.all.length : shown.length) + " gelen fatura" }),
        el("span", { class: "muted", text: shortDate(inc.from) + " – " + shortDate(inc.to) + " · fatura tarihine göre" +
          (other ? " · " + other + " tanesi dövizli (toplama girmez)" : "") })),
      el("div", { class: "list-total", title: "TL faturaların ödenecek tutar toplamı", text: TL(tl) }));
    if (!shown.length) {
      list.append(el("div", { class: "list-empty", text: inc.all.length ? "Süzgece uyan gelen e-fatura yok." : "Bu aralıkta gelen e-fatura yok." }));
      bulk.items = new Map(); bulk.selected = new Set();
      return;
    }
    // Toplu PDF seçimi: yalnızca listede görünen ve PDF'i olan faturalar; süzgeç değişince görünmeyenler seçimden düşer
    bulk.items = new Map(shown.filter((x) => x.has_pdf).map((x) => [x.uuid, x]));
    bulk.selected = new Set([...bulk.selected].filter((u) => bulk.items.has(u)));
    if (bulk.items.size) list.append(bulkBar());
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table inv-table incoming-table" },
      el("thead", {}, el("tr", {},
        el("th", { class: "sel" }), el("th", { text: "Tarih" }), el("th", { text: "Fatura no" }), el("th", { text: "Gönderen" }),
        el("th", { class: "num", text: "Tutar" }), el("th", { text: "Durum" }), el("th"))),
      el("tbody", {}, shown.map((x) => {
        const [label, cls] = incomingStatus(x);
        const tags = [PROFILE[x.profile] || x.profile, INV_TYPE[x.invoice_type] || x.invoice_type].filter(Boolean).join(" · ");
        const tr = el("tr", {},
          el("td", { class: "sel" }, x.has_pdf
            ? el("input", { type: "checkbox", class: "sel-box", "aria-label": (x.invoice_no || "Fatura") + " seç",
                onchange: (ev) => { if (ev.currentTarget.checked) bulk.selected.add(x.uuid); else bulk.selected.delete(x.uuid); refreshBulk(); } })
            : null),
          el("td", { class: "date" }, el("strong", { text: x.issue_date ? shortDate(x.issue_date) : "-" }),
            x.received_at ? el("small", { text: "Alındı " + shortTime(x.received_at), title: "EDM'ye geliş zamanı" }) : null,
            x.processed_wolvox_no
              ? el("small", { class: "processed-tag", text: "✓ İşlendi" + (x.processed_at ? " " + shortTime(x.processed_at) : ""),
                  title: "Kolay Fatura'dan WOLVOX'a alış faturası olarak işlendi (" + x.processed_wolvox_no + ")" })
              : x.in_wolvox
              ? el("small", { class: "processed-tag", text: "✓ WOLVOX'ta var", title: "WOLVOX'ta bu tedarikçinin aynı numaralı alış faturası var (elle girilmiş)" })
              : null),
          el("td", { class: "no" }, el("strong", { text: x.invoice_no || "-" }), tags ? el("small", { text: tags }) : null),
          el("td", { class: "cust" }, el("strong", { text: x.sender_name || x.sender_tax_id || "-" }),
            x.sender_name && x.sender_tax_id ? el("small", { text: x.sender_tax_id }) : null),
          el("td", { class: "num amount" }, el("strong", { text: incomingAmount(x) })),
          el("td", { class: "status" }, badge(label, cls), x.status ? el("small", { class: "status-desc", text: x.status }) : null),
          el("td", { class: "actions" }, x.has_pdf
            ? el("button", { class: "btn btn-ghost btn-sm", type: "button", "aria-label": "PDF", title: "EDM'deki PDF görüntüsü (önizle / indir)",
                onclick: (ev) => previewPdf("/incoming/" + encodeURIComponent(x.uuid) + "/pdf", x.invoice_no, ev.currentTarget) },
                icon("eye"), el("span", { text: "PDF" }))
            : null,
            x.has_pdf
            ? el("button", { class: "btn btn-success btn-sm", type: "button", "aria-label": "Alışa işle", title: "WOLVOX'ta alış faturası olarak işleme önizlemesi",
                onclick: () => openPurchase(x) }, icon("check"), el("span", { text: "Alışa işle" }))
            : null));
        if (x.has_pdf) bulkEls.rows.set(x.uuid, tr);
        return tr;
      })))));
    refreshBulk();
  }

  let incomingSeq = 0;
  /** opts.reuse: uzun aralıkta (çok dilimli) az önce okunan aynı aralık yeniden okunmaz (Cari ekle gibi sayfalardan dönüşte EDM'yi yormamak için). */
  async function loadIncoming(opts) {
    const from = $("g-from").value, to = $("g-to").value;
    $("g-error").textContent = "";
    if (!from || !to) { $("g-error").textContent = "Başlangıç ve bitiş tarihini seçin."; return; }
    if (from > to) { $("g-error").textContent = "Başlangıç tarihi bitiş tarihinden sonra olamaz."; return; }
    const days = Math.round((new Date(to + "T00:00:00") - new Date(from + "T00:00:00")) / 86400000) + 1;
    if (days > IN_MAX_DAYS) { $("g-error").textContent = "En fazla 1 yıllık (" + IN_MAX_DAYS + " günlük) aralık okunabilir; aralığı daraltın."; return; }
    const key = from + "_" + to;
    if (opts && opts.reuse && days > IN_SLICE_DAYS && inc.loaded && inc.key === key && Date.now() - inc.loadedAt < IN_REUSE_MS) return;
    const slices = incomingSlices(from, to);
    const seq = ++incomingSeq;
    inc.loaded = false;
    Object.assign(bulk, { items: new Map(), selected: new Set(), range: key, message: null });
    const list = clear($("g-list")), head = clear($("g-summary")), warn = clear($("g-warnings"));
    bulkEls.count = null;
    for (const id of ["g-count-all", "g-count-todo", "g-count-done"]) $(id).hidden = true;
    const msg = el("span", { text: "Gelen faturalar EDM'den okunuyor…" });
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), msg));
    const found = new Map(), warnings = [], failed = [];
    let streak = 0;
    for (let i = 0; i < slices.length; i++) {
      const [f, t] = slices[i];
      if (slices.length > 1) msg.textContent = "Gelen faturalar EDM'den okunuyor… " + (i + 1) + "/" + slices.length + " (" + shortDate(f) + " – " + shortDate(t) + ")";
      let r = null, err = null;
      try { r = await api("/incoming?from=" + encodeURIComponent(f) + "&to=" + encodeURIComponent(t)); }
      catch (e) { err = e.message; }
      if (seq !== incomingSeq) return;   // başka bir aralık seçildi
      if (!err && (r.error_code || !Array.isArray(r.items))) err = (r.errors && r.errors[0]) || "Gelen faturalar okunamadı.";
      if (err) {
        failed.push({ from: f, to: t, err });
        if (++streak >= 2) { for (const [rf, rt] of slices.slice(i + 1)) failed.push({ from: rf, to: rt, err: null }); break; }   // üst üste iki dilim okunamadıysa dur (EDM kapalı, sınır …)
        continue;
      }
      streak = 0;
      for (const x of r.items) found.set(x.uuid || (x.invoice_no + "|" + x.sender_tax_id), x);
      for (const w of r.warnings || []) if (!warnings.includes(w)) warnings.push(w);
    }
    clear(list);
    if (failed.length === slices.length) { alerts(warn, [failed[0].err || "Gelen faturalar okunamadı."], "alert-error"); return; }
    inc.all = [...found.values()].sort((a, b) => (b.issue_date || "").localeCompare(a.issue_date || "") || (b.received_at || "").localeCompare(a.received_at || ""));
    for (const x of inc.all) x._h = incomingHaystack(x);
    Object.assign(inc, { loaded: true, from, to, key, loadedAt: Date.now() });
    alerts(warn, warnings, "alert-warn");
    if (failed.length) {
      const first = failed.find((x) => x.err);
      alerts(warn, ["Şu aralıklar okunamadı, listede eksik olabilir: " + failed.map((x) => shortDate(x.from) + " – " + shortDate(x.to)).join(", ") +
        (first ? " (" + first.err + ")" : "") + ". Aralığı yeniden seçerek tekrar deneyin."], "alert-warn");
      inc.loadedAt = 0;   // eksik liste "yeni okundu" sayılmasın
    }
    renderIncomingView();
    drawIncoming();
  }

  // ---------- Gelen e-fatura → alış faturası önizlemesi (yazım yok; "İşle" yazım kararına kadar kapalı) ----------
  // Tedarikçi VKN/TCKN ile, satırlar hatırlanan eşlemeyle (ya da alıcı kodu / barkod) otomatik; ad önerileri asla otomatik seçilmez.
  const purchase = { uuid: null, no: null, customerCode: null, rate: null, picks: {}, editing: {}, result: null, seq: 0,
    confirming: false, acceptDup: false, busy: false, outcome: null };
  const LINE_SOURCE = { HATIRLANAN: ["Hatırlanan", "badge-ok"], ALICI_KODU: ["Alıcı kodu", "badge-info"], BARKOD: ["Barkod", "badge-info"], KULLANICI: ["Seçiminiz", "badge-info"] };
  const RATE_SOURCE = { EFATURA: "e-faturadaki kur", TCMB: "TCMB döviz satış", ELLE: "elle girilen kur" };

  function openPurchase(x) {
    Object.assign(purchase, { uuid: x.uuid, no: x.invoice_no, customerCode: null, rate: null, picks: {}, editing: {}, result: null,
      confirming: false, acceptDup: false, busy: false, outcome: null });
    $("g-purchase").hidden = false;
    $("gp-title").textContent = "Alışa işle · " + (x.invoice_no || "");
    clear($("gp-body"));
    loadPurchase(false);
    $("g-purchase").scrollIntoView({ behavior: "smooth", block: "start" });
  }

  function closePurchase() {
    purchase.uuid = null; purchase.seq++;
    $("g-purchase").hidden = true;
    clear($("gp-body")); clear($("gp-status"));
  }

  async function loadPurchase(remember) {
    if (!purchase.uuid) return;
    const seq = ++purchase.seq;
    const status = clear($("gp-status"));
    status.append(el("span", { class: "spinner" }), purchase.result ? "Güncelleniyor…" : "e-Fatura EDM'den okunuyor, WOLVOX'la eşleştiriliyor…");
    let r;
    try {
      r = await api("/incoming/purchase-preview", { method: "POST", body: {
        uuid: purchase.uuid, customer_code: purchase.customerCode, exchange_rate: purchase.rate, remember,
        lines: Object.entries(purchase.picks).map(([no, code]) => ({ no: Number(no), stock_code: code })) } });
    } catch (e) {
      if (seq === purchase.seq) { clear(status); clear($("gp-body")); alerts($("gp-body"), [e.message], "alert-error"); }
      return;
    }
    if (seq !== purchase.seq) return;
    clear(status);
    purchase.result = r;
    purchase.confirming = false;
    renderPurchase(remember);
  }

  function pickStock(no, code) {
    purchase.picks[no] = code;
    purchase.editing[no] = false;
    loadPurchase(false);
  }

  /** Cari ekle / Stok ekle formunu e-faturadaki bilgiyle doldurup açar (kayıttan sonra Gelen Faturalar'a dönülünce önizleme yenilenir). */
  function prefillCard(hash, fields, after) {
    location.hash = hash;
    setTimeout(() => {
      for (const [id, v] of Object.entries(fields)) {
        const f = $(id);
        if (!f || v === null || v === undefined) continue;
        if (f.tagName === "SELECT" && ![...f.options].some((o) => o.value === String(v))) continue;
        f.value = String(v);
        f.dispatchEvent(new Event(f.tagName === "SELECT" ? "change" : "input", { bubbles: true }));
      }
      if (after) after();
    }, 0);
  }

  function renderPurchase(remembered) {
    const r = purchase.result, body = clear($("gp-body"));
    if (r.error_code) { alerts(body, r.errors, "alert-error"); return; }
    const inv = r.invoice, cur = inv.currency;
    const sign = cur === "TRY" ? " ₺" : cur === "USD" ? " $" : " " + cur;
    const C = (n) => n === null || n === undefined ? "—" : money.format(n) + sign;
    const tags = [PROFILE[inv.profile] || inv.profile, INV_TYPE[inv.type_code] || inv.type_code, cur].filter(Boolean).join(" · ");

    // Özet: e-fatura, satıcı, WOLVOX tedarikçi carisi, kur
    const sup = r.supplier;
    let supBox;
    if (sup.selected) {
      supBox = el("div", { class: "gp-box" }, el("small", { text: "WOLVOX tedarikçi carisi" }),
        el("strong", { text: sup.selected.name }),
        el("span", { class: "muted" }, sup.selected.code, sup.selected.currency ? " · " + sup.selected.currency + " takipli" : " · TL"),
        sup.candidates.length > 1 ? el("button", { class: "btn-link", type: "button", text: "Başka cari seç",
          onclick: () => { purchase.customerCode = null; purchase.result.supplier.selected = null; renderPurchase(false); } }) : null);
    } else if (sup.candidates.length) {
      supBox = el("div", { class: "gp-box gp-box-warn" }, el("small", { text: "Tedarikçi carisini seçin" }),
        el("div", { class: "results" }, sup.candidates.map((c) => el("button", { class: "result", type: "button",
          onclick: () => { purchase.customerCode = c.code; loadPurchase(false); } },
          el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.city, c.currency ? c.currency + " takipli" : null].filter(Boolean).join(" · ") }))))));
    } else {
      supBox = el("div", { class: "gp-box gp-box-warn" }, el("small", { text: "WOLVOX tedarikçi carisi" }),
        el("strong", { class: "error-text", text: "Bu VKN/TCKN ile cari yok" }),
        ...(!moduleOn("cari") ? [el("small", { class: "muted", text: "Cari ekleme (Cari modülü) pasif: yöneticiden açmasını isteyin ya da cariyi WOLVOX'ta açın." })] : [
        el("button", { class: "btn-link", type: "button", text: "Cari ekle ile aç (e-faturadaki bilgilerle)",
          title: "Ünvan, vergi no, vergi dairesi, adres, il, ilçe, telefon ve e-posta e-faturadan forma yazılır; kontrol edip kaydedin",
          onclick: () => prefillCard("#cari-ekle", {
            "cc-name": (inv.supplier_name || "").slice(0, 250), "cc-tax": inv.supplier_tax_id, "cc-office": inv.supplier_tax_office,
            "cc-address": inv.supplier_address, "cc-city": inv.supplier_city, "cc-district": inv.supplier_district,
            "cc-phone": inv.supplier_phone, "cc-email": inv.supplier_email,
          }, () => {
            // Gelen e-faturanın göndereni GİB e-Fatura mükellefidir (TİCARİ/TEMEL/KAMU profil): cari de e-Fatura açılsın
            if (["TICARIFATURA", "TEMELFATURA", "KAMU"].includes(inv.profile)) { segSet("cc-einv", "e-Fatura"); cardChanged("cc"); }
          }) }),
        el("small", { class: "muted", text: "Satıcının ünvanı, vergi dairesi, adresi, ili, ilçesi, telefonu ve e-postası e-faturadan alınır; kaydetmeden önce kontrol edin." })]));
    }
    const dollarSupplier = !!(sup.selected && sup.selected.currency === "$");
    let rateBoxEl = null;
    if (cur !== "TRY" || dollarSupplier) {
      const editable = cur === "TRY";
      rateBoxEl = el("div", { class: "gp-box" }, el("small", { text: "Kur (1 $ = ₺)" }),
        editable
          ? el("span", { class: "rate-input" }, el("input", { inputmode: "decimal", "aria-label": "Kur",
              value: r.rate ? rate4.format(r.rate.value) : "",
              onchange: (e) => { const v = parseTr(e.target.value); purchase.rate = v > 0 ? v : null; loadPurchase(false); } }),
              el("span", { class: "muted", text: "₺" }))
          : el("strong", { text: r.rate ? rate4.format(r.rate.value) : "—" }),
        el("span", { class: "muted" }, r.rate ? (RATE_SOURCE[r.rate.source] || r.rate.source) + (r.rate.date ? " (" + shortDate(r.rate.date) + ")" : "") : "Kur yok; elle girin",
          editable && purchase.rate ? [" · ", el("button", { class: "btn-link", type: "button", text: "TCMB kurunu kullan",
            onclick: () => { purchase.rate = null; loadPurchase(false); } })] : null));
    }
    body.append(el("div", { class: "gp-grid" },
      el("div", { class: "gp-box" }, el("small", { text: "e-Fatura" }), el("strong", { text: inv.invoice_no || "-" }),
        el("span", { class: "muted", text: (inv.issue_date ? shortDate(inv.issue_date) : "-") + (tags ? " · " + tags : "") })),
      el("div", { class: "gp-box" }, el("small", { text: "Satıcı (e-faturada)" }), el("strong", { text: inv.supplier_name || "-" }),
        el("span", { class: "muted", text: [inv.supplier_scheme, inv.supplier_tax_id].filter(Boolean).join(" ") })),
      supBox, rateBoxEl));

    // Uyarılar: hatalar (engel), onay gerektirenler, bilgi
    if (r.already) body.append(el("div", { class: "alert alert-ok" }, el("div", {}, "Bu e-fatura WOLVOX'a alış faturası olarak işlendi: " + (r.already.wolvox_invoice_no || ""))));
    alerts(body, r.errors.filter((e) => !(r.already && /işlendi/.test(e))), "alert-error");
    alerts(body, r.duplicates.confirm.map((m) => "Onay gerekir: " + m), "alert-warn");
    const warns = [...r.warnings, ...((r.preview && r.preview.warnings) || [])].filter((w, i, a) => a.indexOf(w) === i);
    alerts(body, warns, "alert-warn");
    alerts(body, r.duplicates.info, "alert-info");
    if (remembered && r.remembered_saved > 0)
      body.append(el("div", { class: "alert alert-ok" }, el("div", {}, r.remembered_saved + " ürün eşlemesi hatırlandı; bu tedarikçinin sonraki faturalarında otomatik seçilir.")));

    // Satırlar
    body.append(el("div", { class: "table-wrap gp-lines" }, el("table", { class: "table gp-table" },
      el("thead", {}, el("tr", {}, el("th", { text: "#" }), el("th", { text: "e-Fatura satırı" }), el("th", { class: "num", text: "Miktar" }),
        el("th", { class: "num", text: "Birim fiyat" }), el("th", { class: "num", text: "KDV" }), el("th", { class: "num", text: "Tutar" }),
        el("th", { text: "WOLVOX stok" }))),
      el("tbody", {}, r.lines.map((l) => el("tr", {},
        el("td", { class: "muted gp-no", text: String(l.no) }),
        el("td", { class: "gp-item" }, el("strong", { text: l.name || "-" }),
          el("small", { text: [l.seller_code ? "Satıcı kodu " + l.seller_code : null, l.buyer_code ? "Alıcı kodu " + l.buyer_code : null].filter(Boolean).join(" · ") || "Ürün kodu yok" }),
          // dar ekranda miktar/fiyat/KDV sütunları gizlenir, burada tek satır görünür
          el("small", { class: "gp-meta", text: num.format(l.quantity) + " " + (l.unit_name || "") + " × " + price4.format(l.price) + sign + " · KDV %" + num.format(l.vat_percent) })),
        el("td", { class: "num gp-qty", text: num.format(l.quantity) + " " + (l.unit_name || "") }),
        el("td", { class: "num gp-price", text: price4.format(l.price) + sign }),
        el("td", { class: "num gp-vat", text: "%" + num.format(l.vat_percent) }),
        el("td", { class: "num gp-amt" }, el("strong", { text: C(l.line_amount) })),
        el("td", { class: "gp-stock" }, stockCell(l))))))));

    // Toplam karşılaştırması
    if (r.totals) {
      const t = r.totals, w = t.wolvox;
      const row = (label, a, b) => el("tr", {}, el("td", { text: label }), el("td", { class: "num", text: C(a) }), el("td", { class: "num", text: w ? C(b) : "—" }));
      body.append(el("div", { class: "gp-totals" },
        el("table", { class: "table" },
          el("thead", {}, el("tr", {}, el("th"), el("th", { class: "num", text: "e-Fatura" }), el("th", { class: "num", text: "WOLVOX hesabı" }))),
          el("tbody", {},
            (t.e_invoice.discount > 0 || (w && w.discount > 0)) ? row("İskonto", t.e_invoice.discount || 0, w && (w.discount || 0)) : null,
            row("Ara toplam", t.e_invoice.net, w && w.net),
            row("KDV", t.e_invoice.vat, w && w.vat),
            (t.e_invoice.withholding > 0 || (w && w.withholding > 0)) ? row("Tevkifat" + (t.e_invoice.withholding_percent > 0 ? " (%" + num.format(t.e_invoice.withholding_percent) + ")" : ""), t.e_invoice.withholding || 0, w && (w.withholding || 0)) : null,
            row("Genel toplam", t.e_invoice.total, w && w.total))),
        el("div", { class: "gp-totals-side" },
          t.difference === 0 ? badge("Toplamlar tutuyor", "badge-ok", "check")
            : t.difference !== null && t.difference !== undefined ? badge("Fark " + C(t.difference), Math.abs(t.difference) >= 1 ? "badge-danger" : "badge-warn") : null,
          cur !== "TRY" && t.wolvox_tl ? el("small", { class: "muted", text: "WOLVOX TL karşılığı: " + TL(t.wolvox_tl.total) }) : null,
          r.preview && r.preview.plan ? el("small", { class: "muted", text: "Sayaç " + r.preview.plan.counter.type + " (" + r.preview.plan.counter.id + ")" +
            " · fatura no = tedarikçinin numarası · WOLVOX'a yazılmaz (önizleme)" }) : null)));
    }

    // Sonuç (İşle'den sonra)
    if (purchase.outcome) body.append(purchaseOutcome(purchase.outcome));

    // Alt çubuk: eşlemeleri hatırla + İşle
    const userPicked = r.lines.some((l) => l.source === "KULLANICI");
    const ready = !!r.preview && r.errors.length === 0;
    const needDup = r.duplicates.confirm.length > 0;
    const dupBox = r.can_process && needDup
      ? el("label", { class: "gp-dup" }, el("input", { type: "checkbox", checked: purchase.acceptDup,
          onchange: (e) => { purchase.acceptDup = e.target.checked; purchase.confirming = false; renderPurchase(false); } }),
          "WOLVOX'taki aynı gün ve tutardaki alış faturası bu e-fatura değil; yine de işle")
      : null;
    body.append(el("div", { class: "gp-foot" },
      el("span", { class: "muted small", text: r.process_note }),
      dupBox,
      el("button", { class: "btn btn-soft", type: "button", disabled: !(ready && userPicked) || purchase.busy,
        title: ready ? (userPicked ? "Seçtiğiniz stokları bu tedarikçi için hatırla" : "Değiştirilen eşleme yok") : "Önce tüm satırları eşleyin, hataları giderin",
        onclick: () => loadPurchase(true) }, icon("check"), el("span", { text: "Eşlemeleri hatırla" })),
      el("button", { class: "btn btn-success", type: "button", disabled: !r.can_process || (needDup && !purchase.acceptDup) || purchase.busy || purchase.confirming,
        title: r.process_note, onclick: () => { purchase.confirming = true; renderPurchase(false); } }, icon("check"), el("span", { text: "İşle" }))));

    // Sayfa içi onay (gömülü tarayıcıda confirm() görünmez)
    if (purchase.confirming && r.can_process) {
      const total = r.totals ? r.totals.wolvox_tl.total : null;
      body.append(el("div", { class: "gp-confirm", role: "alertdialog", "aria-label": "Alış faturası onayı" },
        el("div", {},
          el("strong", { text: r.writes_for_real ? "WOLVOX'a alış faturası yazılacak" : "Prova: plan kurulacak, WOLVOX'a yazılmayacak" }),
          el("span", { text: [sup.selected && sup.selected.name, inv.invoice_no, inv.issue_date ? shortDate(inv.issue_date) : null,
            total !== null ? TL(total) + " (KDV dahil)" : null].filter(Boolean).join(" · ") }),
          el("small", { class: "muted", text: "Fatura no tedarikçinin numarası olur; stok girişi ve cari alacak kaydı oluşur. EDM'ye bir şey gönderilmez." })),
        el("div", { class: "gp-confirm-actions" },
          el("button", { class: "btn btn-ghost", type: "button", disabled: purchase.busy, text: "Vazgeç",
            onclick: () => { purchase.confirming = false; renderPurchase(false); } }),
          el("button", { class: "btn btn-success", type: "button", disabled: purchase.busy, onclick: processPurchase },
            purchase.busy ? el("span", { class: "spinner" }) : icon("check"),
            el("span", { text: purchase.busy ? "İşleniyor…" : r.writes_for_real ? "Evet, WOLVOX'a yaz" : "Provayı çalıştır" })))));
    }
  }

  async function processPurchase() {
    const r = purchase.result;
    if (!r || purchase.busy) return;
    purchase.busy = true; renderPurchase(false);
    const body = {
      uuid: purchase.uuid,
      customer_code: r.supplier.selected ? r.supplier.selected.code : null,
      // TL e-faturada dolar takipli tedarikçi: önizlemede görülen kur kilitlenir (TCMB arada değişmesin)
      exchange_rate: r.invoice.currency === "TRY" && r.rate ? r.rate.value : null,
      lines: r.lines.filter((l) => l.selected).map((l) => ({ no: l.no, stock_code: l.selected.code })),
      accept_duplicate: purchase.acceptDup,
      expected_total: r.expected_total,
    };
    let res;
    try { res = await api("/incoming/purchase", { method: "POST", body }); }
    catch (e) { res = { error_code: "NETWORK", errors: [e.message + " — işlenip işlenmediğini görmek için önizlemeyi yenileyin."] }; }
    purchase.busy = false; purchase.confirming = false;
    purchase.outcome = res;
    if (res.wolvox && !res.error_code) loadIncoming();   // listede "Alışa işlendi" görünsün
    await loadPurchase(false);
  }

  function purchaseOutcome(res) {
    const box = el("div", { class: "gp-outcome" });
    if (res.error_code) {
      alerts(box, res.errors && res.errors.length ? res.errors : ["İşlenemedi (" + res.error_code + ")."], "alert-error");
      return box;
    }
    if (res.dry_run) { alerts(box, ["DRY_RUN: WOLVOX'a yazılmadı (sunucu prova modunda)."], "alert-warn"); return box; }
    const w = res.wolvox || {};
    const v = res.verification;
    box.append(el("div", { class: "alert alert-ok" }, el("div", {},
      el("strong", { text: (res.replayed ? "Bu e-fatura daha önce işlendi: " : "WOLVOX'a yazıldı: ") + "alış faturası " + (w.invoice_no || "") }),
      w.invoice_id ? el("span", { text: "WOLVOX kayıt no " + w.invoice_id + (v ? (v.clean ? " · yazılanlar planla birebir" : " · doğrulama farkı var, kontrol edin") : "") }) : null)));
    alerts(box, (res.warnings || []).filter((x) => !/zaten alış/.test(x)), "alert-warn");
    if (v && v.error) alerts(box, ["Yazım sonrası doğrulama okunamadı: " + v.error], "alert-warn");
    return box;
  }

  function stockCell(l) {
    const flags = l.flags.filter((f) => f !== "Stok seçilmedi");
    const flagBox = flags.length ? el("div", { class: "flags" }, flags.map((f) => badge(f, "badge-warn"))) : null;
    if (l.selected && !purchase.editing[l.no]) {
      const [label, cls] = LINE_SOURCE[l.source] || [l.source, "badge-info"];
      return [el("strong", { text: l.selected.name }), el("small", { text: [l.selected.code, l.selected.unit].filter(Boolean).join(" · ") }),
        el("div", { class: "flags" }, badge(label, cls), el("button", { class: "btn-link", type: "button", text: "Değiştir",
          onclick: () => { purchase.editing[l.no] = true; renderPurchase(false); } })),
        flagBox];
    }
    const results = el("div", { class: "results" });
    const show = (list) => {
      clear(results);
      if (!list.length) { results.append(empty("Sonuç yok.")); return; }
      const hint = suggestHint(list);
      if (hint) results.append(hint);
      results.append(...list.map((s) => stockResult(s, () => pickStock(l.no, s.code))));
    };
    if (l.candidates.length) show(l.candidates);
    const input = el("input", { type: "search", placeholder: "WOLVOX'ta ürün ara", autocomplete: "off", "aria-label": "Ürün ara",
      oninput: debounce(async (e) => {
        if (e.target.value.trim().length < 2) return;
        show(await api("/stocks?q=" + encodeURIComponent(e.target.value)).catch(() => []));
      }, 250) });
    return el("div", { class: "chooser" },
      el("strong", { class: "error-text", text: l.selected ? "Başka stok seçin" : "Stok seçin" }), flagBox, input, results,
      el("div", { class: "flags" },
        moduleOn("stok") ? el("button", { class: "btn-link", type: "button", text: "Yeni stok kartı aç",
          onclick: () => prefillCard("#stok-ekle", { "sc-name": l.name, "sc-vat": l.vat_percent }) }) : null,
        l.selected ? el("button", { class: "btn-link", type: "button", text: "Vazgeç",
          onclick: () => { purchase.editing[l.no] = false; renderPurchase(false); } }) : null));
  }

  // ---------- Rapor (#rapor): satış/alış faturaları + Zirve Excel dökümü (salt okunur) ----------
  const reportKind = () => { const b = document.querySelector("#r-kind button.active"); return b ? b.dataset.v : ""; };
  const reportQuery = () => "from=" + encodeURIComponent($("r-from").value) + "&to=" + encodeURIComponent($("r-to").value) +
    (reportKind() ? "&kind=" + reportKind() : "");

  function setReportRange(kind) {
    const [f, t] = presetRange(kind);
    $("r-from").value = isoDate(f); $("r-to").value = isoDate(t);
    markReportPreset();
    loadReport();
  }

  function markReportPreset() {
    for (const b of document.querySelectorAll("#r-presets button")) {
      const [f, t] = presetRange(b.dataset.range);
      b.classList.toggle("active", $("r-from").value === isoDate(f) && $("r-to").value === isoDate(t));
    }
  }

  function reportRangeError() {
    const from = $("r-from").value, to = $("r-to").value;
    if (!from || !to) return "Başlangıç ve bitiş tarihini seçin.";
    if (from > to) return "Başlangıç tarihi bitiş tarihinden sonra olamaz.";
    return null;
  }

  let reportSeq = 0;
  async function loadReport() {
    $("r-error").textContent = "";
    const err = reportRangeError();
    if (err) { $("r-error").textContent = err; return; }
    const seq = ++reportSeq;
    const list = clear($("r-list")), head = clear($("r-summary")), warn = clear($("r-warnings")), cards = clear($("r-cards")), vat = clear($("r-vat"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Faturalar WOLVOX'tan okunuyor…"));
    let r;
    try { r = await api("/reports/invoices?" + reportQuery()); }
    catch (e) { if (seq === reportSeq) { clear(list); alerts(warn, [e.message], "alert-error"); } return; }
    if (seq !== reportSeq) return;
    clear(list);
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
    alerts(warn, r.warnings, "alert-warn");
    head.append(el("div", {},
      el("h2", { text: r.count + " fatura" }),
      el("span", { class: "muted", text: shortDate(r.from) + " – " + shortDate(r.to) + " · fatura tarihine göre · tutarlar TL" +
        (r.cancelled ? " · " + r.cancelled + " iptal (toplama ve Excel'e girmez)" : "") })));

    // Özet kartları: giden (satış, alıştan iade) / gelen (alış, satıştan iade)
    for (const s of r.summary) cards.append(el("div", { class: "r-card " + (s.direction === "GIDEN" ? "out" : "in") },
      el("small", { text: (s.direction === "GIDEN" ? "Giden · " : "Gelen · ") + s.label }),
      el("strong", { text: TL(s.total) }),
      el("span", { class: "muted", text: s.count + " fatura · Matrah " + TL(s.net) + " · KDV " + TL(s.vat) +
        (s.withholding ? " · Tevkifat " + TL(s.withholding) : "") })));
    if (!r.summary.length) cards.append(el("div", { class: "list-empty", text: "Bu aralıkta fatura yok." }));

    // KDV oranı dökümü (beyanname kontrolü)
    if (r.summary.length) {
      const cols = [["%0 matrah", "base0"], ["%1 matrah", "base1"], ["%1 KDV", "vat1"], ["%10 matrah", "base10"], ["%10 KDV", "vat10"],
        ["%20 matrah", "base20"], ["%20 KDV", "vat20"], ["Diğer matrah", "base_other"], ["Diğer KDV", "vat_other"]]
        .filter(([, k]) => r.summary.some((s) => s.vat_by_rate[k]));
      vat.append(el("div", { class: "table-wrap r-vat" }, el("table", { class: "table" },
        el("thead", {}, el("tr", {}, el("th", { text: "KDV dökümü" }), cols.map(([t]) => el("th", { class: "num", text: t })))),
        el("tbody", {}, r.summary.map((s) => el("tr", {},
          el("td", { text: (s.direction === "GIDEN" ? "Giden · " : "Gelen · ") + s.label }),
          cols.map(([, k]) => el("td", { class: "num", text: money.format(s.vat_by_rate[k]) }))))))));
    }

    if (!r.rows.length) return;
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table inv-table r-table" },
      el("thead", {}, el("tr", {},
        el("th", { text: "Tarih" }), el("th", { text: "Fatura no" }), el("th", { text: "Cari" }),
        el("th", { class: "num", text: "Tutar" }), el("th", { text: "Kaynak" }))),
      el("tbody", {}, r.rows.map((x) => el("tr", { class: x.cancelled ? "deleted" : null },
        el("td", { class: "date" }, el("strong", { text: shortDate(x.date) }), el("small", { text: x.type_label })),
        el("td", { class: "no" }, el("strong", { text: x.invoice_no || "-" }),
          el("small", { text: [x.document_kind, x.e_invoice_state].filter(Boolean).join(" · ") })),
        el("td", { class: "cust" }, el("strong", { text: x.customer_name || x.customer_code || "-" }),
          el("small", { text: [x.tax_id, x.customer_code].filter(Boolean).join(" · ") }),
          x.note ? el("small", { class: "r-note", text: x.note }) : null),
        el("td", { class: "num amount" }, el("strong", { text: TL(x.total) }),
          el("small", { text: "Matrah " + money.format(x.net) + " · KDV " + money.format(x.vat) }),
          x.total_fx ? el("small", { text: money.format(x.total_fx) + " " + x.currency + (x.rate ? " · kur " + rate4.format(x.rate) : "") }) : null),
        el("td", { class: "status" },
          badge(x.source, x.source === "WOLVOX" ? "" : "badge-info"),
          x.cancelled ? el("div", { class: "processed" }, badge("İptal", "badge-danger")) : null)))))));
  }

  async function downloadZirve(btn) {
    $("r-error").textContent = "";
    const err = reportRangeError();
    if (err) { $("r-error").textContent = err; return; }
    const text = btn.querySelector("span"), old = text.textContent;
    btn.disabled = true; text.textContent = "Hazırlanıyor…";
    try {
      const r = await fetch(apiUrl("/reports/invoices/zirve?" + reportQuery()), { credentials: "same-origin", headers: withCompany({}) });
      if (r.status === 401) { location.replace(CFG.login); return; }
      if (!r.ok || !(r.headers.get("content-type") || "").includes("spreadsheet")) {
        const j = await r.json().catch(() => ({}));
        throw new Error((j.errors && j.errors[0]) || "Excel alınamadı (" + r.status + ").");
      }
      const m = /filename="?([^";]+)"?/i.exec(r.headers.get("content-disposition") || "");
      saveBlob(new Blob([await r.arrayBuffer()], { type: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" }),
        m ? m[1] : "zirve-fatura.xlsx");
    } catch (e) { $("r-error").textContent = e.message; }
    finally { btn.disabled = false; text.textContent = old; }
  }

  // ---------- Cari ekle / Stok ekle (#cari-ekle, #stok-ekle) ----------
  // Önce "Kontrol et" (salt okunur: doğrulama, mükerrer VKN/barkod/ad, e-belge türü, sıradaki kod), sonra "Kaydet".
  // Kaydet yalnızca kontrol edilen form değişmeden durduğunda açıktır.
  const cardState = { cc: { key: null, ok: false, busy: false }, sc: { key: null, ok: false, busy: false } };
  const segValue = (id) => { const b = document.querySelector("#" + id + " button.active"); return b ? b.dataset.v : null; };
  function segSet(id, v) { for (const b of document.querySelectorAll("#" + id + " button")) b.classList.toggle("active", b.dataset.v === v); }
  const priceDigits = (cur) => cur === "USD" ? 3 : 4;   // WOLVOX fiyat hassasiyeti ($ 3, TL 4)
  const curSign = (cur) => cur === "USD" ? " $" : " ₺";

  function customerCardBody() {
    const v = (id) => $(id).value.trim();
    return {
      name: v("cc-name"), tax_number: v("cc-tax"), tax_office: v("cc-office"), address: v("cc-address"),
      city: v("cc-city"), district: v("cc-district"), phone: v("cc-phone") || null, email: v("cc-email") || null,
      e_invoice: segValue("cc-einv") || null,
    };
  }

  function stockCardBody() {
    const raw = $("sc-price").value.trim();
    return {
      name: $("sc-name").value.trim(), barcode: $("sc-barcode").value.trim() || null, vat_rate: Number($("sc-vat").value),
      price: raw === "" ? null : parseTr(raw), price_currency: segValue("sc-cur"), price_includes_vat: segValue("sc-vatmode") === "incl",
      allow_duplicate_name: !!($("sc-dup") && $("sc-dup").checked),
      web_visible: $("sc-web").checked, image_base64: scImage.b64,
    };
  }

  // ---- stok resmi: seçilen dosya tarayıcıda küçültülür (en çok 1200 px, JPEG) ve base64 olarak gönderilir; sunucu resim klasörüne kaydedip yolunu WOLVOX'a yazar ----
  const scImage = { b64: null };
  const SC_IMAGE_HINT = $("sc-image-hint").textContent;
  function scClearImage() {
    scImage.b64 = null;
    $("sc-image").value = "";
    $("sc-image-thumb").hidden = true; $("sc-image-thumb").removeAttribute("src");
    $("sc-image-clear").hidden = true;
    $("sc-image-hint").classList.remove("ct-neg");
  }
  function scLoadImage(file) {
    const hint = $("sc-image-hint");
    hint.classList.remove("ct-neg");
    if (!file) { scClearImage(); cardChanged("sc"); return; }
    if (!/^image\//.test(file.type)) { scClearImage(); hint.textContent = "Lütfen bir resim dosyası seçin."; hint.classList.add("ct-neg"); return; }
    const fail = (msg) => { scClearImage(); hint.textContent = msg; hint.classList.add("ct-neg"); cardChanged("sc"); };
    const reader = new FileReader();
    reader.onerror = () => fail("Resim okunamadı.");
    reader.onload = () => {
      const img = new Image();
      img.onerror = () => fail("Resim açılamadı (desteklenmeyen biçim olabilir).");
      img.onload = () => {
        const scale = Math.min(1, 1200 / Math.max(img.naturalWidth, img.naturalHeight));
        const canvas = document.createElement("canvas");
        canvas.width = Math.max(1, Math.round(img.naturalWidth * scale)); canvas.height = Math.max(1, Math.round(img.naturalHeight * scale));
        const g = canvas.getContext("2d");
        g.fillStyle = "#fff"; g.fillRect(0, 0, canvas.width, canvas.height);   // saydam PNG beyaz zemine
        g.drawImage(img, 0, 0, canvas.width, canvas.height);
        const url = canvas.toDataURL("image/jpeg", 0.88);
        scImage.b64 = url.slice(url.indexOf(",") + 1);
        $("sc-image-thumb").src = url; $("sc-image-thumb").hidden = false; $("sc-image-clear").hidden = false;
        hint.textContent = "Resim hazır (" + canvas.width + "×" + canvas.height + ", " + Math.round(scImage.b64.length * 0.75 / 1024) + " KB).";
        cardChanged("sc");
      };
      img.src = reader.result;
    };
    reader.readAsDataURL(file);
  }

  const cardBody = (kind) => kind === "cc" ? customerCardBody() : stockCardBody();
  /** Kontrol edilen içerik (onay kutusu hariç): değişince Kaydet kapanır. */
  const cardKey = (kind) => { const b = cardBody(kind); delete b.allow_duplicate_name; return JSON.stringify(b); };

  function renderCardMode() {
    const me = state.me || {};
    const text = me.card_write ? null
      : me.dry_run || !me.write_allowed ? "Prova modu: kontroller çalışır, kart WOLVOX'a yazılmaz."
      : "WOLVOX'a kart yazımı sunucuda kapalı (WOLVOX_ALLOW_CARD_WRITE). Kontrol edebilirsiniz; kayıt için sunucu yöneticisine başvurun.";
    for (const id of ["cc-mode", "sc-mode"]) {
      clear($(id));
      if (text) $(id).append(el("div", { class: "alert alert-info" }, el("div", {}, text)));
    }
    $("cc-save").querySelector("span").textContent = me.card_write ? "Cariyi kaydet" : "Kaydet (prova)";
    $("sc-save").querySelector("span").textContent = me.card_write ? "Stoku kaydet" : "Kaydet (prova)";
    const sel = clear($("sc-vat"));
    for (const r of me.vat_rates || [0, 1, 10, 20]) sel.append(el("option", { value: String(r), text: "%" + r }));
    sel.value = (me.vat_rates || []).includes(20) ? "20" : sel.options[0] && sel.options[0].value;
    updatePriceHint();
    renderScRate();
  }

  function updateSave(kind) {
    const s = cardState[kind];
    const fresh = s.ok && s.key === cardKey(kind);
    const dupOk = kind !== "sc" || !$("sc-dup") || $("sc-dup").checked;
    $(kind + "-save").disabled = s.busy || !fresh || !dupOk;
  }

  /** Form değişti: önceki kontrol geçersiz. */
  function cardChanged(kind) {
    const s = cardState[kind];
    if (s.key !== null && s.key !== cardKey(kind)) {
      s.ok = false; s.key = null;
      const box = clear($(kind + "-check"));
      box.append(el("div", { class: "muted small-note", text: "Form değişti; kaydetmeden önce yeniden kontrol edin." }));
    }
    if (kind === "sc") updatePriceHint();
    updateSave(kind);
  }


  // ---- Stok ekle → "Etiketten oku": etiket fotoğrafından ürün adı + barkod (barkod önce tarayıcıda çözülür, ad yapay zekâ ile okunur). WOLVOX'a yazmaz, yalnızca formu doldurur ----
  async function scDetectBarcode(canvas) {
    try {
      const view = Object.assign(canvas, { videoWidth: canvas.width, videoHeight: canvas.height });   // makeZxingDetector video biçimini bekler
      if ("BarcodeDetector" in window) {
        const supported = await window.BarcodeDetector.getSupportedFormats();
        const want = ["ean_13", "ean_8", "upc_a", "upc_e", "code_128", "code_39", "itf"].filter((f) => supported.includes(f));
        const found = await new window.BarcodeDetector(want.length ? { formats: want } : undefined).detect(canvas);
        if (found && found[0] && found[0].rawValue) return found[0].rawValue;
      }
      await loadZxing();
      const found = await makeZxingDetector().detect(view);
      return found && found[0] && found[0].rawValue ? found[0].rawValue : null;
    } catch { return null; }
  }

  function scFileToCanvas(file, maxSide) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onerror = () => reject(new Error("Fotoğraf okunamadı."));
      reader.onload = () => {
        const img = new Image();
        img.onerror = () => reject(new Error("Fotoğraf açılamadı (desteklenmeyen biçim olabilir)."));
        img.onload = () => {
          const scale = Math.min(1, maxSide / Math.max(img.naturalWidth, img.naturalHeight));
          const c = document.createElement("canvas");
          c.width = Math.max(1, Math.round(img.naturalWidth * scale)); c.height = Math.max(1, Math.round(img.naturalHeight * scale));
          const g = c.getContext("2d");
          g.fillStyle = "#fff"; g.fillRect(0, 0, c.width, c.height);
          g.drawImage(img, 0, 0, c.width, c.height);
          resolve(c);
        };
        img.src = reader.result;
      };
      reader.readAsDataURL(file);
    });
  }

  function scApplyField(id, value, label, box) {
    const input = $(id);
    const set = () => { input.value = value; input.dispatchEvent(new Event("input", { bubbles: true })); input.dispatchEvent(new Event("change", { bubbles: true })); };
    if (!input.value.trim()) { set(); box.append(el("div", { class: "muted small-note", text: label + " forma yazıldı: " + value })); return; }
    if (input.value.trim() === value) return;
    box.append(el("div", { class: "sc-label-sug" }, el("span", { text: label + " önerisi: " + value }),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Bununla değiştir", onclick: (e) => { set(); e.currentTarget.closest(".sc-label-sug").remove(); } })));
  }

  async function scReadLabel(file) {
    const box = clear($("sc-label-result"));
    if (!file) return;
    if (!/^image\//.test(file.type)) { alerts(box, ["Lütfen bir fotoğraf seçin."], "alert-error"); return; }
    try { await scReadLabelCanvas(await scFileToCanvas(file, 1280)); }
    catch (e) { clear(box); alerts(box, [e.message || "Etiket okunamadı."], "alert-error"); }
    finally { $("sc-label-file").value = ""; }
  }

  async function scReadLabelCanvas(canvas) {
    const box = clear($("sc-label-result")), btn = $("sc-label-btn");
    btn.disabled = true; $("sc-label-cam").disabled = true;
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Etiket okunuyor…"));
    try {
      const local = await scDetectBarcode(canvas);   // barkod çizgilerinden çözülen değer yapay zekâ metninden daha güvenilir
      const url = canvas.toDataURL("image/jpeg", 0.82);
      let r;
      try { r = await api("/cards/stocks/label", { method: "POST", body: { image_base64: url.slice(url.indexOf(",") + 1) } }); }
      catch (e) { clear(box); alerts(box, [e.message], "alert-error"); if (local) scApplyField("sc-barcode", local, "Barkod", box); return; }
      clear(box);
      if (r.error_code) {
        alerts(box, r.errors, "alert-error");
        if (local) scApplyField("sc-barcode", local, "Barkod", box);   // yapay zekâ olmasa da çözülen barkod kullanılır
        return;
      }
      const barcode = local || r.barcode || null;
      if (!r.product_name && !barcode) { alerts(box, ["Etiketten okunabilen bir bilgi bulunamadı. Daha net ve yakından çekmeyi deneyin."], "alert-warn"); return; }
      if (r.product_name) scApplyField("sc-name", r.product_name, "Ürün adı", box);
      if (barcode) scApplyField("sc-barcode", barcode, "Barkod" + (local ? " (barkod çizgilerinden)" : " (etiket yazısından)"), box);
      if (r.brand || r.model) box.append(el("div", { class: "muted small-note", text: [r.brand, r.model].filter(Boolean).join(" · ") }));
      box.append(el("div", { class: "muted small-note", text: "Yapay zekâ okuması hata yapabilir: ad ve barkodu kontrol edin." }));
    } catch (e) { clear(box); alerts(box, [e.message || "Etiket okunamadı."], "alert-error"); }
    finally { btn.disabled = false; $("sc-label-cam").disabled = false; }
  }

  // ---- "Kameradan oku": kamerayı aç, etiketi çerçevele, fotoğraf çek → aynı okuma hattı ----
  const scCam = { stream: null };
  function scCamMsg(text, isError) { const m = $("sc-cam-msg"); m.textContent = text; m.className = isError ? "ct-neg" : "muted"; }
  function scCamStop() {
    if (scCam.stream) for (const t of scCam.stream.getTracks()) t.stop();
    scCam.stream = null;
    const v = $("sc-cam-video"); if (v) v.srcObject = null;
    $("sc-cam-box").hidden = true;
  }
  async function scCamStart() {
    const msg = clear($("sc-label-result"));
    $("sc-cam-box").hidden = false;
    scCamMsg("Kamera açılıyor…", false);
    if (!window.isSecureContext || !navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) { scCamMsg("Kamera yalnızca güvenli bağlantıda (https) açılır.", true); return; }
    try { scCam.stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" }, width: { ideal: 1920 } }, audio: false }); }
    catch (e) {
      scCamStop();
      alerts(msg, [e && e.name === "NotAllowedError" ? "Kamera izni verilmedi. Tarayıcı ayarlarından bu site için kamerayı açın." : "Kamera açılamadı: " + (e && e.message ? e.message : "bilinmeyen hata")], "alert-error");
      return;
    }
    const v = $("sc-cam-video");
    v.srcObject = scCam.stream;
    try { await v.play(); } catch { /* kullanıcı hareketi gerekebilir */ }
    scCamMsg("Etiketi çerçeveye alıp “Fotoğraf çek ve oku”ya basın.", false);
  }
  async function scCamShot() {
    const v = $("sc-cam-video");
    if (!scCam.stream || !v.videoWidth) { scCamMsg("Kamera henüz hazır değil.", true); return; }
    const scale = Math.min(1, 1280 / Math.max(v.videoWidth, v.videoHeight));
    const c = document.createElement("canvas");
    c.width = Math.round(v.videoWidth * scale); c.height = Math.round(v.videoHeight * scale);
    c.getContext("2d").drawImage(v, 0, 0, c.width, c.height);
    scCamStop();
    await scReadLabelCanvas(c);
  }
  // ---- "Sanal pazar fiyatı": pazar yerinden kopyalanan sayfa metninden fiyat okur (Trendyol / Hepsiburada / n11 / İdefix). Seçilen fiyat forma (KDV dahil ₺) yazılır ----
  const MP_ICON = { trendyol: "T", hepsiburada: "H", n11: "n11", idefix: "i" };
  // Pazar yerlerinin kendi arama sayfaları (tarayıcıda doğrulandı: trendyol /sr?q=, n11 /arama?q=, idefix /arama?q=; hepsiburada /ara?q=)
  const MP_SITES = [
    { key: "trendyol", name: "Trendyol", url: "https://www.trendyol.com/sr?q=" },
    { key: "hepsiburada", name: "Hepsiburada", url: "https://www.hepsiburada.com/ara?q=" },
    { key: "n11", name: "n11", url: "https://www.n11.com/arama?q=" },
    { key: "idefix", name: "İdefix", url: "https://www.idefix.com/arama?q=" },
  ];

  /** Pazar fiyatı girişi: "27.999" ya da "27.999,90" binlik ayraçlı Türk biçimidir (parseTr tek noktayı ondalık sayar: 27.999 → 27,999); gerisi parseTr. */
  function parseMarketPrice(s) {
    const x = String(s || "").trim().replace(/\s|₺|TL/gi, "");
    if (/^\d{1,3}(\.\d{3})+(,\d+)?$/.test(x)) return parseTr(x.replace(/\./g, ""));
    return parseTr(x);
  }

  /**
   * Sanal pazar fiyatı. İki yol: (1) "Otomatik ara": sunucu pazar yerinin arama sayfasını okur (sayfadaki JSON-LD fiyat verisi; yalnızca erişilebilen pazar yerlerinde,
   * örn. n11) — erişim engeli açık hata olarak gösterilir. (2) Engelli pazar yerlerinde: "Pazar yerinde ara" → sayfada Ctrl+A, Ctrl+C → yapıştır → "Fiyatları bul".
   * İki yolda da aranan ürünle teknik çelişkisi (model kodu, RAM/depolama/işlemci/ekran kartı…) olanlar elenir ve nedenleri gösterilir.
   */
  function scMarket() {
    const box = clear($("sc-market-result"));
    const name = $("sc-name").value.trim();
    if (name.length < 3) { alerts(box, ["Önce ürün adını yazın (ya da etiketten okutun); pazar yerlerinde bu adla aranır."], "alert-warn"); return; }
    const q = el("input", { id: "mp-query", value: name, maxlength: "200", "aria-label": "Pazar yerlerinde aranacak ifade" });
    const rows = MP_SITES.map((s) => {
      const price = el("input", { class: "mp-input", inputmode: "decimal", placeholder: "Fiyat (₺, KDV dahil)", "aria-label": s.name + " fiyatı" });
      const use = el("button", { class: "btn btn-primary btn-sm", type: "button", disabled: true, onclick: () => { const v = parseMarketPrice(price.value); if (v > 0) scUseMarketPrice(v, s.name); } }, el("span", { text: "Bu fiyatı kullan" }));
      price.addEventListener("input", () => { use.disabled = !(parseMarketPrice(price.value) > 0); });
      const link = el("a", { class: "btn btn-ghost btn-sm", target: "_blank", rel: "noopener", href: s.url + encodeURIComponent(name) }, el("span", { text: "Pazar yerinde ara" }));
      q.addEventListener("input", () => { link.href = s.url + encodeURIComponent(q.value.trim() || name); });
      const paste = el("textarea", { class: "mp-paste", rows: "2", maxlength: "300000", placeholder: "Otomatik arama engellenirse: pazar yeri sayfasında Ctrl+A, Ctrl+C yapıp buraya yapıştırın…", "aria-label": s.name + " sayfa metni" });
      const found = el("div", { class: "mp-found" });
      const auto = el("button", { class: "btn btn-soft btn-sm", type: "button", onclick: () => scMarketAuto(s, q.value.trim() || name, auto, found, price) }, el("span", { text: "Otomatik ara" }));
      const read = el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: () => scMarketRead(s, q.value.trim() || name, paste, found, price) }, el("span", { text: "Fiyatları bul" }));
      const pbtn = el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: async () => {
        try { paste.value = await navigator.clipboard.readText(); paste.dispatchEvent(new Event("input", { bubbles: true })); if (paste.value.trim()) read.click(); }
        catch { paste.focus(); clear(found).append(el("small", { class: "muted", text: "Pano okunamadı; metni kutuya elle yapıştırın (Ctrl+V)." })); }
      } }, el("span", { text: "Panodan yapıştır" }));
      // Fiyatı okunamayan pazar yeri komple kapanır (başlık satırındaki okla açılır); fiyat okunanlar açık kalır
      const status = el("small", { class: "muted mp-status" });
      const fold = el("details", { class: "mp-fold" },
        el("summary", { class: "mp-sum" }, el("span", { class: "mp-ico mp-" + s.key, "aria-hidden": "true", text: MP_ICON[s.key] }), el("strong", { text: s.name }), status),
        el("div", { class: "mp-row mp-row-manual" },
          el("div", { class: "mp-main" }, found, paste),
          el("div", { class: "mp-actions mp-actions-manual" }, auto, link, pbtn, read, price, use)));
      fold.open = true;
      found._fold = { fold, status };
      return { s, auto, row: fold };
    });
    const all = el("button", { class: "btn btn-primary btn-sm", type: "button", onclick: () => { for (const r of rows) r.auto.click(); } }, el("span", { text: "Dördünde otomatik ara" }));
    box.append(
      el("div", { class: "muted small-note", text: "“Otomatik ara” pazar yerinin arama sayfasını sunucudan okur; erişime izin vermeyen pazar yerlerinde hata görürsünüz (ürün yok demek değildir). O zaman “Pazar yerinde ara” ile sayfayı açıp Ctrl+A, Ctrl+C yapın, kutuya yapıştırıp “Fiyatları bul”a basın. Model/özellik çelişkisi olan ürünler elenir, nedenleri gösterilir. Seçtiğiniz fiyat KDV dahil ₺ olarak forma yazılır; WOLVOX'a KDV hariç çevrilip yazılır." }),
      el("label", { class: "mp-q" }, el("span", { class: "lbl", text: "Aranacak ifade" }), q),
      el("div", { class: "mp-all" }, all),
      el("div", { class: "mp-list" }, rows.map((r) => r.row)));
  }

  /** Pazar yeri satırının açık/kapalı durumu ve başlıktaki durum yazısı; fiyatı okunamayan satır komple kapanır. */
  function scMarketFold(found, open, text) {
    const f = found._fold; if (!f) return;
    f.fold.open = open; f.status.textContent = text ? "— " + text : "";
  }

  function scMarketItems(found, res, price) {
    const items = (res.items || []).filter((o) => o.price_try !== null && o.price_try !== undefined);
    scMarketFold(found, items.length > 0, items.length ? items.length + " sonuç" : "fiyat bulunamadı");
    if (!items.length) found.append(el("small", { class: "muted", text: "Aranan ürünle uyumlu, fiyatı okunabilen sonuç yok. Fiyatı elle de yazabilirsiniz." }));
    for (const o of items) {
      const exact = o.exact === true && !(o.notes || []).length;
      const cart = o.cart_price_try !== null && o.cart_price_try !== undefined;
      const hasPrice = o.price_try !== null && o.price_try !== undefined;
      found.append(el("div", { class: "mp-item" },
        el("small", { class: "mp-item-title", text: o.title }),
        hasPrice ? el("small", { class: exact ? "mp-exact" : (o.exact === false ? "ct-neg" : "muted"), text: money.format(o.price_try) + " ₺" + (cart ? " (sepette " + money.format(o.cart_price_try) + " ₺)" : "") + (o.stock ? " · " + o.stock : "") + (o.exact === true ? " — model kodu eşleşti" : o.exact === false ? " — model kodu eşleşmedi" : "") })
          : el("small", { class: "muted", text: "Fiyat okunamadı" }),
        ...(o.notes || []).map((t) => el("small", { class: "muted", text: t })),
        el("span", { class: "mp-est-actions" },
          o.url ? el("a", { href: o.url, target: "_blank", rel: "noopener", text: "Ürün sayfası" }) : null,
          hasPrice ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Liste fiyatını yaz", onclick: () => { price.value = String(o.price_try).replace(".", ","); price.dispatchEvent(new Event("input", { bubbles: true })); } }) : null,
          cart ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sepet fiyatını yaz", onclick: () => { price.value = String(o.cart_price_try).replace(".", ","); price.dispatchEvent(new Event("input", { bubbles: true })); } }) : null)));
    }
  }

  async function scMarketAuto(site, name, btn, found, price) {
    clear(found);
    btn.disabled = true;
    found.append(el("small", { class: "muted", text: "Aranıyor…" }));
    let res;
    try { res = await api("/cards/stocks/market-search", { method: "POST", body: { name, market: site.key } }); }
    catch (e) { clear(found).append(el("small", { class: "ct-neg", text: e.message })); btn.disabled = false; scMarketFold(found, false, "hata"); return; }
    btn.disabled = false;
    clear(found);
    if (res.error_code) { found.append(el("small", { class: "ct-neg", text: (res.errors || []).join(" ") })); return; }
    if (res.error) { found.append(el("small", { class: "muted", text: res.error })); scMarketFold(found, false, "okunamadı"); return; }
    scMarketItems(found, res, price);
  }

  async function scMarketRead(site, name, paste, found, price) {
    clear(found);
    if (paste.value.trim().length < 20) { found.append(el("small", { class: "muted", text: "Önce pazar yeri sayfasından kopyaladığınız metni yapıştırın." })); return; }
    found.append(el("small", { class: "muted", text: "Okunuyor…" }));
    let res;
    try { res = await api("/cards/stocks/market-paste", { method: "POST", body: { name, text: paste.value } }); }
    catch (e) { clear(found).append(el("small", { class: "ct-neg", text: e.message })); return; }
    clear(found);
    if (res.error_code) { found.append(el("small", { class: "ct-neg", text: (res.errors || []).join(" ") })); return; }
    if (!(res.items || []).length && !res.total) { found.append(el("small", { class: "muted", text: "Metinde ürün + fiyat bulunamadı. Arama sonuç sayfasını (ürün kartlarının göründüğü) kopyaladığınızdan emin olun; fiyatı elle de yazabilirsiniz." })); return; }
    scMarketItems(found, res, price);
  }

  function scUseMarketPrice(value, market) {
    segSet("sc-cur", "TRY"); segSet("sc-vatmode", "incl");
    const input = $("sc-price");
    input.value = String(value).replace(".", ",");
    input.dispatchEvent(new Event("input", { bubbles: true })); input.dispatchEvent(new Event("change", { bubbles: true }));
    scConv.last = null;
    const box = $("sc-market-result");
    for (const n of box.querySelectorAll(".mp-used")) n.remove();
    box.append(el("div", { class: "alert alert-ok mp-used" }, el("div", { text: market + " fiyatı forma yazıldı: " + money.format(value) + " ₺ (KDV dahil). Satış fiyatı alanını kontrol edin." })));
  }
  $("sc-market-btn").addEventListener("click", scMarket);  $("sc-label-cam").addEventListener("click", () => (scCam.stream ? scCamStop() : scCamStart()));
  $("sc-cam-shot").addEventListener("click", scCamShot);
  $("sc-cam-close").addEventListener("click", scCamStop);
  document.addEventListener("visibilitychange", () => { if (document.hidden) scCamStop(); });
  $("sc-label-btn").addEventListener("click", () => $("sc-label-file").click());
  $("sc-label-file").addEventListener("change", (e) => scReadLabel(e.target.files && e.target.files[0]));
  // ---- stok fiyatı TL ↔ $ (TCMB döviz satış; kullanıcı kararı 2026-10-06) ----
  const scConv = { rate: null, info: null, last: null };   // last: {tl, usd} son çevirme (kur değişince yeniden hesaplanır)

  async function scLoadRate() {
    if (scConv.rate > 0) return scConv.rate;
    try {
      const r = await api("/rate");
      scConv.info = r;
      scConv.rate = (r.tcmb && r.tcmb.sell > 0) ? r.tcmb.sell : null;   // WOLVOX kuru önerilmez (2026-10-07)
    } catch { scConv.rate = null; }
    renderScRate();
    return scConv.rate;
  }

  function renderScRate() {
    const usd = segValue("sc-cur") === "USD";
    $("sc-rate-box").hidden = !usd;
    if (!usd) return;
    const input = $("sc-rate");
    if (document.activeElement !== input) input.value = scConv.rate > 0 ? rate4.format(scConv.rate) : "";
    const r = scConv.info, tc = r && r.tcmb && r.tcmb.sell > 0 ? r.tcmb : null, ib = r && r.isbank && r.isbank.sell > 0 ? r.isbank : null;
    $("sc-rate-meta").textContent = tc
      ? (scConv.rate === tc.sell ? "TCMB döviz satış, " + shortDate(tc.date) + "."
        : (ib && scConv.rate === ib.sell ? "İş Bankası satış kuru" : "Elle girildi") + " · TCMB döviz satış " + rate4.format(tc.sell) + " (" + shortDate(tc.date) + ").")
        + " TL fiyatı $'a çevirirken kullanılır; karta $ fiyat yazılır."
      : !r ? "Kur yükleniyor…"
      : "TCMB kuru alınamadı; güncel kuru elle girin.";
    const box = clear($("sc-rate-ib"));
    if (ib) box.append("İş Bankası satış: ", el("strong", { text: rate4.format(ib.sell) }),
      " (" + new Date(ib.at).toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" }) + " itibarıyla)",
      ...(scConv.rate === ib.sell ? [" · kullanılıyor"] : [" · ", el("button", { class: "btn-link", type: "button", text: "İş Bankası kurunu kullan",
        onclick: () => { $("sc-rate").value = rate4.format(ib.sell); scRateChanged(); } })]));
    if (tc && scConv.rate !== tc.sell) box.append(" · ", el("button", { class: "btn-link", type: "button", text: "TCMB kurunu kullan",
      onclick: () => { $("sc-rate").value = rate4.format(tc.sell); scRateChanged(); } }));
  }

  /** Para birimi değişti: kutudaki fiyat kurla çevrilir (TL → $ 3 hane, $ → TL 2 hane). */
  async function scSetCurrency(cur) {
    const prev = segValue("sc-cur");
    segSet("sc-cur", cur);
    renderScRate();
    if (prev === cur) return;
    const p = parseTr($("sc-price").value);
    if (cur === "USD") {
      const rate = await scLoadRate();
      if (p !== null && p > 0 && rate > 0) {
        const usd = round(p / rate, 3);
        scConv.last = { tl: p, usd };
        $("sc-price").value = num.format(usd);
      }
    } else if (p !== null && p > 0 && scConv.rate > 0) {
      // $'dan TL'ye: az önce TL'den çevrildiyse asıl TL tutara dön
      $("sc-price").value = num.format(scConv.last && scConv.last.usd === p ? scConv.last.tl : round(p * scConv.rate, 2));
      scConv.last = null;
    }
    cardChanged("sc");
  }

  function scRateChanged() {
    const v = parseTr($("sc-rate").value);
    scConv.rate = v > 0 ? v : null;
    // Son çevirmeden sonra fiyat elle değişmediyse yeni kurla yeniden çevir
    const p = parseTr($("sc-price").value);
    if (scConv.last && scConv.rate > 0 && p === scConv.last.usd) {
      scConv.last.usd = round(scConv.last.tl / scConv.rate, 3);
      $("sc-price").value = num.format(scConv.last.usd);
    }
    renderScRate();
    cardChanged("sc");
  }

  function updatePriceHint() {
    const raw = $("sc-price").value.trim();
    const cur = segValue("sc-cur"), incl = segValue("sc-vatmode") === "incl";
    const hint = $("sc-price-hint");
    hint.classList.remove("error-text");
    if (raw === "") { hint.textContent = "Boş bırakılırsa fiyat yazılmaz (fiyat faturada girilir)."; return; }
    const p = parseTr(raw);
    if (p === null || p < 0) { hint.textContent = "Fiyat sayı olmalı (ör. 1.250,50)."; hint.classList.add("error-text"); return; }
    const vat = Number($("sc-vat").value) || 0;
    const excl = incl ? round(p / (1 + vat / 100), priceDigits(cur)) : p;
    hint.textContent = (incl ? "WOLVOX'a KDV hariç " : "WOLVOX'a ") + num.format(excl) + curSign(cur) + " yazılır" +
      (incl ? "" : " · KDV dahil " + num.format(round(p * (1 + vat / 100), 2)) + curSign(cur)) +
      (cur === "USD" && scConv.rate > 0 ? " · ≈ " + TL(round(p * scConv.rate, 2)) + (incl ? " (KDV dahil)" : " (KDV hariç)") : "") + ".";
  }

  function cardSummary(kind, r) {
    const rows = [];
    const c = r.card || {};
    if (r.code) rows.push(["Kod", r.written ? r.code : r.code + " (sıradaki; kesin kodu kayıtta WOLVOX verir)"]);
    if (kind === "cc") {
      if (r.e_invoice) rows.push(["e-Belge", r.e_invoice + (r.gib_listed ? " · GİB e-Fatura listesinde" : "")
        + (r.gib_source === "GIB" ? " · GİB'den canlı doğrulandı" : r.gib_source === "YEREL" ? " · yalnızca WOLVOX listesine göre (GİB'den doğrulanamadı)" : "")]);
      if (c.tax_office) rows.push(["Vergi dairesi", c.tax_office]);
      if (c.city) rows.push(["İl / ilçe", c.city + " / " + (c.district || "")]);
      if (c.phone) rows.push(["Telefon", c.phone]);
      rows.push(["Döviz takibi", c.currency === "$" ? "Dolar ($)" : "TL"]);
    } else {
      rows.push(["Birim", c.unit || "ADET"]);
      rows.push(["KDV", "%" + c.vat_rate]);
      rows.push(["Satış fiyatı 1", c.price_excl_vat === null || c.price_excl_vat === undefined ? "Yazılmaz"
        : num.format(c.price_excl_vat) + curSign(c.price_currency) + " (KDV hariç)"]);
      if (c.barcode) rows.push(["Barkod", c.barcode]);
      if (c.web_visible) rows.push(["Web", "Web'de görünür (WOLVOX kutusu işaretli)"]);
      if (c.image) rows.push(["Resim", c.image.path + " (" + Math.round(c.image.bytes / 1024) + " KB)"]);
    }
    return el("dl", { class: "card-summary" }, rows.flatMap(([k, v]) => [el("dt", { text: k }), el("dd", { text: v })]));
  }

  function renderCardCheck(kind, r) {
    const box = clear($(kind + "-check"));
    if (r.error_code) alerts(box, r.errors, "alert-error");
    else box.append(el("div", { class: "alert alert-ok" }, el("div", {},
      state.me.card_write ? "Kontrol tamam. Bilgileri gözden geçirip kaydedin." : "Kontrol tamam (prova: kayıt WOLVOX'a yazılmaz).")));
    box.append(cardSummary(kind, r));
    alerts(box, r.warnings, "alert-warn");
    // Aynı adda stok: kullanıcı görüp onaylamadan kaydedilmez
    const dup = kind === "sc" && ((r.warnings || []).some((w) => w.startsWith("Aynı adda stok")) || r.error_code === "DUPLICATE_NAME");
    if (dup) {
      const cb = el("input", { id: "sc-dup", type: "checkbox" });
      cb.addEventListener("change", () => updateSave("sc"));
      box.append(el("label", { class: "switch dup-confirm" }, cb, el("span", { text: "Aynı adda stok olduğunu gördüm, yine de ekle" })));
    }
  }

  async function checkCard(kind) {
    const s = cardState[kind];
    if (kind === "sc" && $("sc-price").value.trim() !== "" && parseTr($("sc-price").value) === null) {
      renderCardCheck(kind, { error_code: "VALIDATION_ERROR", errors: ["Fiyat sayı olmalı (ör. 1.250,50)."] });
      return;
    }
    const key = cardKey(kind);
    s.busy = true; updateSave(kind);
    const box = clear($(kind + "-check"));
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "WOLVOX'ta kontrol ediliyor…"));
    clear($(kind + "-result"));
    try {
      const r = await api(kind === "cc" ? "/cards/customers/preview" : "/cards/stocks/preview", { method: "POST", body: cardBody(kind) });
      renderCardCheck(kind, r);
      s.ok = !r.error_code; s.key = key;
    } catch (e) {
      clear(box); alerts(box, [e.message], "alert-error");
      s.ok = false;
    } finally { s.busy = false; updateSave(kind); }
  }

  /** Kayıt onayı sayfa içinde (tarayıcının confirm() penceresi gömülü tarayıcılarda görünmeyebilir ve "hayır" sayılır). */
  function saveCard(kind) {
    if ($(kind + "-save").disabled) return;
    if (!state.me.card_write) { doSaveCard(kind); return; }
    const b = cardBody(kind);
    const box = clear($(kind + "-result"));
    const yes = el("button", { class: "btn btn-success", type: "button" }, icon("check"), el("span", { text: "Evet, kaydet" }));
    const no = el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç" });
    yes.addEventListener("click", () => doSaveCard(kind));
    no.addEventListener("click", () => clear(box));
    box.append(el("section", { class: "card card-done confirm-card" },
      el("div", { class: "alert alert-warn" }, el("div", {},
        el("strong", { text: "\"" + b.name + "\" " + (kind === "cc" ? "cari" : "stok") + " kartı WOLVOX'a kaydedilsin mi?" }),
        "Kart WOLVOX'ta açılır; kodu WOLVOX verir.")),
      el("div", { class: "form-actions" }, no, yes)));
    box.scrollIntoView({ behavior: "smooth", block: "nearest" });
    yes.focus();
  }

  async function doSaveCard(kind) {
    const s = cardState[kind];
    updateSave(kind);
    if ($(kind + "-save").disabled) { clear($(kind + "-result")); return; }   // onay beklerken form değiştiyse kaydetme
    const b = cardBody(kind);
    s.busy = true; updateSave(kind);
    const out = clear($(kind + "-result"));
    try {
      const r = await api(kind === "cc" ? "/cards/customers" : "/cards/stocks", { method: "POST", body: b });
      if (r.error_code) { renderCardCheck(kind, r); s.ok = false; return; }
      clear($(kind + "-check"));
      const title = r.written ? (kind === "cc" ? "Cari kaydedildi: " : "Stok kaydedildi: ") + r.code
        : "Prova tamam: kart WOLVOX'a yazılmadı";
      const actions = el("div", { class: "form-actions" });
      if (r.written && moduleOn("fatura")) {
        actions.append(el("button", { class: "btn btn-primary", type: "button", onclick: () => useCard(kind, r.code) },
          icon("doc"), el("span", { text: kind === "cc" ? "Bu cariye fatura kes" : "Faturaya ekle" })));
      }
      if (r.written && purchase.uuid)   // Gelen Faturalar'dan "Cari ekle ile aç" ile gelindiyse alışa işleme ekranına dönülür (yeni kart eşlemeye girer)
        actions.append(el("button", { class: "btn btn-primary", type: "button", onclick: () => { location.hash = "#gelen-faturalar"; } },
          icon("arrow-left"), el("span", { text: "Alışa işlemeye dön" })));
      if (kind === "sc" && countOpen() && moduleOn("sayim"))   // stok kartı sayım sırasında açıldıysa sayıma kaldığı yerden dönülür (bekleyen okutma tekrarlanır)
        actions.append(el("button", { class: "btn btn-primary", type: "button", onclick: returnToCount }, icon("arrow-left"), el("span", { text: "Sayıma devam" })));
      if (hasDraftContent() && !state.submitted && moduleOn("fatura"))   // devam eden fatura varsa kartı kullanmadan da dönülebilir (bilgiler korunur)
        actions.append(el("button", { class: "btn btn-ghost", type: "button", onclick: returnToInvoice }, icon("arrow-left"), el("span", { text: "Faturaya dön" })));
      actions.append(el("button", { class: "btn btn-ghost", type: "button", onclick: () => resetCard(kind) },
        icon("plus"), el("span", { text: kind === "cc" ? "Yeni cari" : "Yeni stok" })));
      out.append(el("section", { class: "card card-done" },
        el("div", { class: "alert " + (r.written ? "alert-ok" : "alert-info") }, el("div", {}, el("strong", { text: title }), b.name)),
        cardSummary(kind, r), el("div", { id: kind + "-done-warn" }), actions));
      alerts($(kind + "-done-warn"), r.warnings, "alert-warn");
      if (r.verification && r.verification.issues && r.verification.issues.length)
        alerts($(kind + "-done-warn"), r.verification.issues.map((x) => "Geri okuma farkı: " + x), "alert-warn");
      if (r.written) { $(kind + "-form").hidden = true; s.ok = false; s.key = null; }
      out.scrollIntoView({ behavior: "smooth", block: "start" });
    } catch (e) {
      alerts(out, [e.message], "alert-error");
    } finally { s.busy = false; updateSave(kind); }
  }

  /** Yeni açılan kartı sihirbazda kullan: cari seçilir / ürün satırı eklenir. */
  async function useCard(kind, code) {
    try {
      const list = await api((kind === "cc" ? "/customers?q=" : "/stocks?q=") + encodeURIComponent(code));
      const hit = (list || []).find((x) => x.code === code);
      if (!hit) throw new Error("Yeni kart aramada henüz görünmüyor; birazdan tekrar deneyin.");
      if (kind === "cc") pickCustomer(hit);
      else {
        // Yapay zekâ ya da elle eklenmiş ürünü henüz seçilmemiş bir satır varsa yeni kart o satıra yerleşir (adet/fiyat korunur); yoksa yeni satır
        const open = state.lines.find((l) => !l.stock);
        if (open) { open.stock = hit; open.candidates = []; open.flags = []; if (hit.vat_rate !== null && hit.vat_rate !== undefined) open.vatRate = Number(hit.vat_rate); }
        else state.lines.push(newLine(hit));
        state.preview = null; renderAll();
      }
      resetCard(kind);
      location.hash = "";
      if (kind === "cc" || state.customer) goto(2);   // stok eklendi ama cari seçilmemişse 1. adımda kalır
    } catch (e) { alerts($(kind + "-result"), [e.message], "alert-error"); }
  }

  function resetCard(kind) {
    const form = $(kind + "-form");
    form.reset();
    form.hidden = false;
    if (kind === "cc") segSet("cc-einv", "");
    else { segSet("sc-cur", "USD"); segSet("sc-vatmode", "excl"); scConv.last = null; scClearImage(); $("sc-image-hint").textContent = SC_IMAGE_HINT; clear($("sc-label-result")); renderCardMode(); }
    Object.assign(cardState[kind], { key: null, ok: false, busy: false });
    clear($(kind + "-check")); clear($(kind + "-result"));
    updateSave(kind);
    $(kind === "cc" ? "cc-name" : "sc-name").focus();
  }

  // ---------- Periyodik faturalar (aylık bakım, yıllık hosting, VDS kirası) ----------
  // Plan entegrasyonun kendi deposunda durur (WOLVOX'a yazılmaz). Sayfa dönemi gelen planı hatırlatır; "Fatura hazırla" sihirbazı
  // doldurur, faturayı kullanıcı onaylayıp keser. Fatura kesilince sunucu dönemi kapatır ve planı sıradaki döneme ilerletir.
  const REC_CAT = { MAINTENANCE: "Bakım anlaşması", HOSTING: "Hosting", VDS: "VDS sunucu", OTHER: "Diğer" };
  const REC_PRESET = {
    MAINTENANCE: { title: "Aylık bakım anlaşması", months: 1, note: "{donem} dönemi bakım bedeli" },
    HOSTING: { title: "Yıllık hosting", months: 12, note: "{donem} dönemi hosting bedeli", basis: "END" },   // yıl sonunda kesilir: 2027 tarihli fatura 2026-2027 dönemi
    VDS: { title: "Aylık VDS sunucu kirası", months: 1, note: "{donem} dönemi VDS sunucu kirası" },
  };
  const REC_STATE = { overdue: ["Gecikmiş", "badge-danger"], due: ["Zamanı geldi", "badge-warn"], upcoming: ["Planlı", "badge-info"], paused: ["Duraklatıldı", ""] };
  const REC_NAV_TITLE = $("nav-recurring").title;
  const rc = { plans: [], dueCount: 0, filter: "all", editing: null, customer: null, lines: [], confirm: null, seq: 0, titleTouched: false, noteTouched: false };
  const recPeriod = (m) => m === 1 ? "Aylık" : m === 12 ? "Yıllık" : m === 3 ? "3 aylık" : m === 6 ? "6 aylık" : "Her " + m + " ayda bir";
  const fmtIn = (n) => n === null || n === undefined ? "" : String(n).replace(".", ",");

  function setRecurringCount(n) {
    rc.dueCount = n;
    const b = $("nav-recurring-count");
    b.hidden = !(n > 0);
    b.textContent = String(n);
    $("nav-recurring").title = n > 0 ? n + " periyodik fatura zamanı geldi. " + REC_NAV_TITLE : REC_NAV_TITLE;
    $("recurring-banner").hidden = !(n > 0);
    $("recurring-banner-text").textContent = n + " periyodik fatura zamanı geldi ya da gecikti. Periyodik sayfasında inceleyin.";
  }

  async function refreshRecurringBadge() {
    let s;
    try { s = await api("/recurring/summary"); } catch { return; }
    if (s && !s.error_code) setRecurringCount(s.due_count || 0);
  }

  function renderRecurringBanner() {
    const sd = $("source-doc-active");
    sd.hidden = !state.sourceDoc;
    if (state.sourceDoc)
      $("source-doc-active-text").textContent = (state.sourceDoc.type === "order" ? "Sipariş " : "Teklif ") + state.sourceDoc.no + " faturalanıyor. Fatura kesilince belge “Faturalandı” olur." + (state.sourceDoc.discounted ? " Belgedeki iskontolar birim fiyata yansıtıldı." : "");
    $("despatch-active").hidden = !state.despatches;
    if (state.despatches)
      $("despatch-active-text").textContent = "İrsaliye " + state.despatches.map((d) => d.no).join(", ") + " faturalanıyor. Fatura kesilince irsaliye faturaya bağlanır.";
    const a = $("recurring-active");
    a.hidden = !state.recurring;
    if (state.recurring)
      $("recurring-active-text").textContent = "Periyodik plan: " + state.recurring.title + " · dönem " + shortDate(state.recurring.due) +
        ". Fatura kesilince plan bir sonraki döneme geçer.";
  }

  const RC_BACKUP_PREFIX = "kf-recurring-backup:";
  const rcBackupKey = () => RC_BACKUP_PREFIX + (companyCode || "default");
  function saveRcBackupLocal(items) { try { localStorage.setItem(rcBackupKey(), JSON.stringify(items || [])); } catch {} }
  function loadRcBackupLocal() { try { const a = JSON.parse(localStorage.getItem(rcBackupKey()) || "[]"); return Array.isArray(a) ? a : []; } catch { return []; } }
  async function syncRcBackup(items) {
    saveRcBackupLocal(items);
    try { await api("/recurring/backup", { method: "POST", body: { items: items || [] } }); } catch {}
  }

  async function loadRecurring() {
    const seq = ++rc.seq;
    const list = clear($("rc-list")), warn = clear($("rc-warnings"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Planlar okunuyor…"));
    let r;
    try { r = await api("/recurring"); }
    catch (e) { if (seq === rc.seq) { clear(list); alerts(warn, [e.message], "alert-error"); } return; }
    if (seq !== rc.seq) return;
    if (r.error_code) { clear(list); alerts(warn, r.errors, "alert-error"); return; }
    let items = r.items || [];
    if (items.length > 0) {
      syncRcBackup(items);
    } else if (!rc.restoredOnce) {
      rc.restoredOnce = true;
      let bak = [];
      try { const br = await api("/recurring/backup"); if (br && Array.isArray(br.items) && br.items.length) bak = br.items; } catch {}
      if (!bak.length) bak = loadRcBackupLocal();
      if (bak.length > 0) {
        let restored = 0;
        for (const p of bak) {
          try {
            const cr = await api("/recurring", { method: "POST", body: {
              title: p.title, category: p.category, customer_code: p.customer_code, period_months: p.period_months,
              period_basis: p.period_basis || "START", next_due: p.next_due, remind_days: p.remind_days,
              price_currency: p.price_currency, note: p.note || null, active: p.active !== false,
              lines: (p.lines || []).map((l) => ({ stock_code: l.stock_code, description: l.description || null, quantity: l.quantity, price: l.price, price_includes_vat: !!l.price_includes_vat, vat_rate: l.vat_rate })),
            } });
            if (cr && !cr.error_code) restored++;
          } catch {}
        }
        if (restored > 0) {
          try {
            const r2 = await api("/recurring");
            if (r2 && !r2.error_code) { r = r2; items = r2.items || []; syncRcBackup(items); }
          } catch {}
        }
      }
    }
    rc.plans = items;
    setRecurringCount(r.due_count || 0);
    renderRecurring();
  }

  const recDays = (p) => p.days_until < 0 ? Math.abs(p.days_until) + " gün gecikti" : p.days_until === 0 ? "Bugün" : p.days_until + " gün kaldı";

  function renderRecurring() {
    const list = clear($("rc-list")), head = clear($("rc-summary"));
    const f = rc.filter;
    const shown = rc.plans.filter((p) => f === "all"
      || (f === "due" && p.active && (p.state === "overdue" || p.state === "due"))
      || (f === "upcoming" && p.active && p.state === "upcoming")
      || (f === "paused" && !p.active));
    head.append(el("div", {}, el("h2", { text: rc.plans.length + " plan" }),
      el("span", { class: "muted", text: rc.dueCount > 0 ? rc.dueCount + " tanesinin dönemi geldi" : "Zamanı gelen plan yok" })));
    if (!shown.length) {
      list.append(el("div", { class: "list-empty", text: rc.plans.length ? "Bu filtrede plan yok."
        : "Henüz plan yok. “Yeni plan” ile aylık bakım, yıllık hosting ya da VDS kirası ekleyin." }));
      return;
    }
    list.append(el("div", { class: "rc-items" }, shown.map(recItem)));
  }

  function recItem(p) {
    const [stLabel, stCls] = REC_STATE[p.state] || ["", ""];
    const confirming = rc.confirm && rc.confirm.id === p.id ? rc.confirm.action : null;
    const first = p.lines[0];
    const what = first ? (first.description || first.stock_code) + (p.lines.length > 1 ? " +" + (p.lines.length - 1) + " kalem" : "") : "";
    const actions = confirming
      ? [el("span", { class: "rc-confirm-text", text: confirming === "delete" ? "Plan silinsin mi?" : shortDate(p.next_due) + " dönemi faturalanmadan atlansın mı?" }),
        el("button", { class: "btn btn-sm " + (confirming === "delete" ? "btn-danger-solid" : "btn-primary"), type: "button", text: "Evet", onclick: () => recAct(p, confirming) }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Vazgeç", onclick: () => { rc.confirm = null; renderRecurring(); } })]
      : [el("button", { class: "btn btn-success btn-sm", type: "button", disabled: !p.active, title: p.active ? "Sihirbazı bu plana göre doldurur; faturayı siz onaylarsınız" : "Plan duraklatılmış",
          onclick: (ev) => prepareRecurringInvoice(p, ev.currentTarget) }, icon("doc"), el("span", { text: "Fatura hazırla" })),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Düzenle", onclick: () => openRecurringForm(p) }),
        p.active ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Atla", title: "Bu dönemi faturalamadan sonrakine geç",
          onclick: () => { rc.confirm = { id: p.id, action: "skip" }; renderRecurring(); } }) : null,
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sil", onclick: () => { rc.confirm = { id: p.id, action: "delete" }; renderRecurring(); } })];
    return el("div", { class: "rc-item rc-" + p.state },
      el("div", { class: "rc-main" },
        el("div", { class: "rc-title" }, el("strong", { text: p.title }), badge(REC_CAT[p.category] || p.category), badge(stLabel, stCls)),
        el("small", { text: p.customer_name + " · " + p.customer_code }),
        what ? el("small", { class: "muted", text: what }) : null),
      el("div", { class: "rc-due" },
        el("strong", { text: shortDate(p.next_due) }),
        p.active ? el("small", { class: p.state === "overdue" ? "rc-late" : "", text: recDays(p) }) : el("small", { text: "duraklatıldı" }),
        el("small", { class: "muted", text: "Dönem: " + p.period_label })),
      el("div", { class: "rc-amount" },
        el("strong", { text: AMT(p.gross_total, p.price_currency) }),
        el("small", { class: "muted", text: recPeriod(p.period_months) + " · KDV dahil" }),
        el("small", { class: "muted", text: p.last_invoice_no ? "Son fatura: " + p.last_invoice_no + (p.last_due ? " (" + shortDate(p.last_due) + " dönemi)" : "") : "Henüz fatura kesilmedi" })),
      el("div", { class: "rc-actions" }, actions));
  }

  async function recAct(p, action) {
    rc.confirm = null;
    const warn = clear($("rc-warnings"));
    try {
      const r = await api("/recurring/" + p.id + (action === "delete" ? "/delete" : "/skip"), { method: "POST", body: {} });
      if (r.error_code) alerts(warn, r.errors, "alert-error");
      else if (action === "delete") await syncRcBackup(rc.plans.filter((x) => x.id !== p.id));
    } catch (e) { alerts(warn, [e.message], "alert-error"); }
    loadRecurring();
  }

  // ---- plan formu ----
  function renderRcCustomer() {
    const box = clear($("rc-customer"));
    $("rc-customer-q").hidden = !!rc.customer;
    clear($("rc-customer-results"));
    if (!rc.customer) return;
    box.append(badge(rc.customer.name + " · " + rc.customer.code, "badge-info", "user"),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Değiştir", onclick: () => { rc.customer = null; renderRcCustomer(); $("rc-customer-q").focus(); } }));
  }

  const searchRcCustomers = debounce(async (q) => {
    const box = clear($("rc-customer-results"));
    if (q.trim().length < 2) return;
    let list;
    try { list = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { box.append(empty(e.message)); return; }
    if (!Array.isArray(list) || !list.length) { box.append(empty("Eşleşen cari bulunamadı.")); return; }
    box.append(...[suggestHint(list), ...list.map((c) => el("button", { class: "result", type: "button",
      onclick: () => { rc.customer = { code: c.code, name: c.name }; $("rc-customer-q").value = ""; renderRcCustomer(); } },
      el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.tax_number || c.tc_number, c.city].filter(Boolean).join(" · ") }))))].filter(Boolean));
  }, 250);

  function renderRcLines() {
    const box = clear($("rc-lines"));
    if (!rc.lines.length) { box.append(el("div", { class: "lines-empty", text: "Henüz kalem yok. Aşağıdaki aramadan ürün ekleyin." })); return; }
    const rates = (state.me && state.me.vat_rates) || [0, 1, 10, 20];
    rc.lines.forEach((l, i) => {
      const total = el("span", { class: "rc-line-total num" });
      const upd = () => {
        const gross = l.price === null || !(l.quantity > 0) ? null : round(l.quantity * (l.includesVat ? l.price : l.price * (1 + l.vatRate / 100)), 2);
        total.textContent = gross === null ? "—" : AMT(gross, segValue("rc-cur"));
      };
      const vat = el("select", { "aria-label": "KDV oranı", onchange: (e) => { l.vatRate = Number(e.target.value); upd(); } }, rates.map((r) => el("option", { value: String(r), text: "%" + r })));
      vat.value = String(l.vatRate);
      box.append(el("div", { class: "rc-line" },
        el("div", { class: "rc-line-name" },
          el("strong", { text: l.stockName || l.stock_code }), el("small", { class: "muted", text: l.stock_code }),
          el("input", { value: l.description || "", maxlength: "250", placeholder: "Faturada görünen ad (boşsa stok adı)", "aria-label": "Faturada görünen ad",
            oninput: (e) => { l.description = e.target.value; } })),
        el("label", { class: "rc-line-f" }, el("span", { text: "Adet" }),
          el("input", { inputmode: "decimal", value: fmtIn(l.quantity), "aria-label": "Adet", oninput: (e) => { l.quantity = parseTr(e.target.value); upd(); } })),
        el("label", { class: "rc-line-f" }, el("span", { text: "Birim fiyat" }),
          el("input", { inputmode: "decimal", value: fmtIn(l.price), "aria-label": "Birim fiyat", oninput: (e) => { l.price = parseTr(e.target.value); upd(); } })),
        el("label", { class: "rc-line-f rc-line-chk" }, el("input", { type: "checkbox", checked: l.includesVat, onchange: (e) => { l.includesVat = e.target.checked; upd(); } }), el("span", { text: "KDV dahil" })),
        el("label", { class: "rc-line-f" }, el("span", { text: "KDV" }), vat),
        total,
        el("button", { class: "btn btn-ghost btn-sm", type: "button", "aria-label": "Kalemi sil", title: "Kalemi sil", onclick: () => { rc.lines.splice(i, 1); renderRcLines(); } }, icon("x"))));
      upd();
    });
  }

  const searchRcStocks = debounce(async (q) => {
    const box = clear($("rc-stock-results"));
    if (q.trim().length < 2) return;
    let list;
    try { list = await api("/stocks?q=" + encodeURIComponent(q)); } catch (e) { box.append(empty(e.message)); return; }
    if (!Array.isArray(list) || !list.length) { box.append(empty("Eşleşen ürün bulunamadı.")); return; }
    box.append(...[suggestHint(list), ...list.map((s) => stockResult(s, () => {
      rc.lines.push({ stock_code: s.code, stockName: s.name, description: "", quantity: 1, price: null, includesVat: false,
        vatRate: s.vat_rate !== null && s.vat_rate !== undefined ? Number(s.vat_rate) : 20 });
      $("rc-stock-q").value = ""; clear(box); renderRcLines();
    }))].filter(Boolean));
  }, 250);

  function setMonthsOption(m) {
    const sel = $("rc-months");
    if (![...sel.options].some((o) => o.value === String(m))) sel.append(el("option", { value: String(m), text: recPeriod(m) }));
    sel.value = String(m);
  }

  /** Sunucudaki RecurrenceSchedule.PeriodLabel ile aynı: START dönem fatura tarihinde başlar, END fatura tarihinde biter. */
  function recPeriodLabel(dueIso, months, basis) {
    if (!dueIso) return "";
    const [y, m, d] = dueIso.split("-").map(Number);
    const addMonths = (yy, mm, dd, n) => {
      const first = new Date(yy, mm - 1 + n, 1);
      return new Date(first.getFullYear(), first.getMonth(), Math.min(dd, new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate()));
    };
    const start = basis === "END" ? addMonths(y, m, d, -months) : new Date(y, m - 1, d);
    if (months === 1) return start.toLocaleDateString("tr-TR", { month: "long", year: "numeric" });
    const end = addMonths(start.getFullYear(), start.getMonth() + 1, start.getDate(), months);
    end.setDate(end.getDate() - 1);
    const f = (x) => x.toLocaleDateString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric" });
    return f(start) + " – " + f(end);
  }

  function updateRcPeriodHint() {
    const due = $("rc-due").value, months = Number($("rc-months").value), basis = segValue("rc-basis");
    $("rc-period-hint").textContent = due
      ? "Bu faturanın dönemi: " + recPeriodLabel(due, months, basis) + (basis === "END" ? " (fatura dönem bittikten sonra kesilir)" : " (fatura dönem başlarken kesilir)")
      : "";
  }

  function applyRcPreset(cat) {
    const p = REC_PRESET[cat];
    if (!p || rc.editing !== "new") return;
    if (!rc.titleTouched) $("rc-title").value = p.title;
    if (!rc.noteTouched) $("rc-note").value = p.note;
    setMonthsOption(p.months);
    segSet("rc-basis", p.basis || "START");
    updateRcPeriodHint();
  }

  function openRecurringForm(p) {
    rc.editing = p ? p.id : "new";
    rc.titleTouched = rc.noteTouched = !!p;
    rc.customer = p ? { code: p.customer_code, name: p.customer_name } : null;
    rc.lines = p ? p.lines.map((l) => ({ stock_code: l.stock_code, stockName: null, description: l.description || "", quantity: l.quantity, price: l.price,
      includesVat: l.price_includes_vat, vatRate: l.vat_rate })) : [];
    $("rc-form-title").textContent = p ? "Planı düzenle" : "Yeni plan";
    segSet("rc-cat", p ? p.category : "MAINTENANCE");
    segSet("rc-cur", p ? p.price_currency : "TRY");
    segSet("rc-basis", p ? p.period_basis || "START" : "START");
    $("rc-title").value = p ? p.title : "";
    $("rc-due").value = p ? p.next_due : state.me.today;
    $("rc-remind").value = p ? p.remind_days : 7;
    $("rc-note").value = p ? p.note || "" : "";
    $("rc-active").checked = p ? p.active : true;
    $("rc-active-box").hidden = !p;
    setMonthsOption(p ? p.period_months : 1);
    $("rc-customer-q").value = ""; $("rc-stock-q").value = ""; clear($("rc-stock-results")); $("rc-error").textContent = "";
    if (!p) applyRcPreset("MAINTENANCE");
    updateRcPeriodHint();
    renderRcCustomer(); renderRcLines();
    $("rc-form").hidden = false;
    $("rc-form").scrollIntoView({ behavior: "smooth", block: "start" });
  }

  function closeRecurringForm() { rc.editing = null; $("rc-form").hidden = true; }

  function recurringBody() {
    return {
      title: $("rc-title").value.trim(), category: segValue("rc-cat"), customer_code: rc.customer ? rc.customer.code : "",
      period_months: Number($("rc-months").value), period_basis: segValue("rc-basis"), next_due: $("rc-due").value || null,
      remind_days: $("rc-remind").value === "" ? 7 : Number($("rc-remind").value), price_currency: segValue("rc-cur"),
      note: $("rc-note").value.trim() || null, active: rc.editing === "new" ? true : $("rc-active").checked,
      lines: rc.lines.map((l) => ({ stock_code: l.stock_code, description: (l.description || "").trim() || null, quantity: l.quantity, price: l.price,
        price_includes_vat: l.includesVat, vat_rate: l.vatRate })),
    };
  }

  async function saveRecurring(ev) {
    ev.preventDefault();
    const err = $("rc-error");
    err.textContent = "";
    const body = recurringBody();
    const problem = !body.title ? "Plan adı girin." : !rc.customer ? "Cari seçin." : !body.next_due ? "Sıradaki fatura tarihini girin."
      : !body.lines.length ? "En az bir kalem ekleyin." : body.lines.some((l) => !(l.quantity > 0)) ? "Her kalemde adet sıfırdan büyük olmalı."
      : body.lines.some((l) => l.price === null || l.price < 0) ? "Her kalemde birim fiyat girin." : null;
    if (problem) { err.textContent = problem; return; }
    const btn = $("rc-save");
    btn.disabled = true;
    try {
      const r = await api(rc.editing === "new" ? "/recurring" : "/recurring/" + rc.editing, { method: "POST", body });
      if (r.error_code) { err.textContent = (r.errors || []).join(" "); return; }
      closeRecurringForm();
      loadRecurring();
    } catch (e) { err.textContent = e.message; }
    finally { btn.disabled = false; }
  }

  /** Planı sihirbaza yükler: cari ve ürünler WOLVOX'ta aranır (kod tam eşleşmesi), fiyat/not plandan; 4. adımda önizleme açılır. Fatura kesilmez. */
  async function prepareRecurringInvoice(p, btn) {
    btn.disabled = true;
    const warn = clear($("rc-warnings"));
    try {
      const cs = await api("/customers?q=" + encodeURIComponent(p.customer_code));
      const customer = Array.isArray(cs) ? cs.find((c) => c.code === p.customer_code) : null;
      if (!customer) { alerts(warn, ["Cari WOLVOX'ta bulunamadı ya da pasif: " + p.customer_code + ". Planı düzenleyip cariyi seçin."], "alert-error"); return; }
      const stocks = {};
      for (const code of new Set(p.lines.map((l) => l.stock_code))) {
        const ss = await api("/stocks?q=" + encodeURIComponent(code));
        const s = Array.isArray(ss) ? ss.find((x) => x.code === code) : null;
        if (!s) { alerts(warn, ["Stok WOLVOX'ta bulunamadı ya da pasif: " + code + ". Planı düzenleyip ürünü değiştirin."], "alert-error"); return; }
        stocks[code] = s;
      }
      reset();   // yeni sihirbaz oturumu (yeni client_id)
      state.customer = customer; state.docCurrency = null;
      state.lines = p.lines.map((l) => newLine(stocks[l.stock_code], { quantity: l.quantity, price: l.price, includesVat: l.price_includes_vat,
        vatRate: l.vat_rate, description: l.description || null }));
      state.priceCurrency = p.price_currency === "USD" ? "USD" : "TRY";
      state.note = p.note_resolved || ""; $("inv-note").value = state.note;
      state.recurring = { id: p.id, due: p.next_due, title: p.title };
      if (tracksUsd() || usesUsd()) await ensureRate();
      state.preview = null;
      state.step = stepError(2) ? 2 : 4;
      renderAll();
      location.hash = "";
      if (state.step === 4) loadPreview();
    } catch (e) {
      alerts(warn, [e.message], "alert-error");
    } finally {
      btn.disabled = false;
    }
  }

  // ---------- Ayarlar (PHP sürümü): hesabım, posta sunucusu (e-posta ile giriş kodu), kullanıcılar ----------
  // Değiştiren her işlem yöneticinin şifresini yeniden ister (sunucu doğrular); SMTP şifresi hiçbir yanıtta dönmez.
  const st = { data: null, seq: 0, transport: "smtp" };
  const stPassword = () => $("st-admin-pw").value;

  // ---------- tema (Ayarlar → Görünüm): seçim anında önizlenir, "Kaydet" ile bu tarayıcıda kalıcı olur (localStorage "kf-theme") ----------
  const THEME_KEY = "kf-theme";
  const THEME_NAMES = { mila: "Mila", soft: "Soft", classic: "Klasik" };
  const savedTheme = () => {
    try {
      const v = localStorage.getItem(THEME_KEY);
      return v === "classic" || v === "soft" ? v : "mila";
    } catch { return "mila"; }
  };
  let themeShown = savedTheme();   // ekranda uygulanan (kaydedilmemiş olabilir)
  function applyTheme(t) {
    themeShown = t === "classic" || t === "soft" ? t : "mila";
    if (themeShown === "classic") document.documentElement.removeAttribute("data-theme");
    else document.documentElement.setAttribute("data-theme", themeShown);
  }
  function renderThemeChoices() {
    for (const b of document.querySelectorAll("#theme-choices .theme-choice")) b.setAttribute("aria-checked", b.dataset.themeId === themeShown ? "true" : "false");
    const dirty = themeShown !== savedTheme();
    $("theme-save").disabled = !dirty;
    $("theme-status").textContent = dirty ? "Önizleme: " + THEME_NAMES[themeShown] + " (kaydedilmedi)" : "Kayıtlı tema: " + THEME_NAMES[savedTheme()];
  }
  function revertThemePreview() { if (themeShown !== savedTheme()) { applyTheme(savedTheme()); renderThemeChoices(); } }
  function saveTheme() {
    try { localStorage.setItem(THEME_KEY, themeShown); }
    catch { alerts(clear($("st-warnings")), ["Tarayıcı depolaması kapalı; tema kaydedilemedi (yalnızca bu oturumda görünür)."], "alert-warn"); return; }
    renderThemeChoices();
    $("theme-status").textContent = "Kaydedildi: " + THEME_NAMES[themeShown] + " (bu tarayıcıda)";
  }
  for (const b of document.querySelectorAll("#theme-choices .theme-choice")) b.addEventListener("click", () => { applyTheme(b.dataset.themeId); renderThemeChoices(); });
  $("theme-save").addEventListener("click", saveTheme);

  async function loadSettings() {
    const seq = ++st.seq;
    const warn = clear($("st-warnings"));
    renderThemeChoices();
    if (!(state.me && state.me.settings)) {   // .NET arayüzü: hesap/yönetim bölümleri yok, yalnızca Görünüm
      $("st-account").hidden = true; $("st-admin").hidden = true; $("st-tabs").hidden = true;
      setSettingsTab("general");
      return;
    }
    $("st-account").hidden = false;
    let r;
    try { r = await api("/settings"); }
    catch (e) { if (seq === st.seq) alerts(warn, [e.message], "alert-error"); return; }
    if (seq !== st.seq) return;
    if (r.error_code) { alerts(warn, r.errors || ["Ayarlar okunamadı."], "alert-error"); return; }
    st.data = r;
    renderAccount();
    $("st-admin").hidden = !r.me.is_admin;
    $("st-tabs").hidden = !r.me.is_admin;
    if (r.me.is_admin) { renderMailForm(); renderUsers(); } else st.tab = "general";
    setSettingsTab(st.tab || "general");
  }

  // ----- Sekmeler: Hesap ve yönetim | Mali müşavir | Şirket bilgileri | Modül Ayarları (son üçü şirket başına; yalnızca yönetici) -----
  function setSettingsTab(t) {
    st.tab = t;
    segSet("st-tabs", t);
    $("st-pane-general").hidden = t !== "general";
    $("st-pane-accountant").hidden = t !== "accountant";
    $("st-pane-company").hidden = t !== "company";
    $("st-pane-modules").hidden = t !== "modules";
    if (t === "accountant") loadAccountant();
    if (t === "company") loadCompany();
    if (t === "modules") loadModules();
  }

  const ACC_OPTS = [["st-acc-o1", "other_integrator"], ["st-acc-o2", "e_arsiv"], ["st-acc-o3", "e_smm"], ["st-acc-o4", "e_mm"], ["st-acc-o5", "e_okc"]];
  let accDeleteArmed = null;

  async function loadAccountant() {
    const box = clear($("st-acc-msg"));
    let r;
    try { r = await api("/settings/accountant"); }
    catch (e) { alerts(box, [e.message], "alert-error"); return; }
    if (r.error_code) { alerts(box, r.errors || ["Mali müşavir bilgisi okunamadı."], "alert-error"); return; }
    const co = state.me.company;
    $("st-acc-company").textContent = (co ? "Şirket: " + co.code + " · " + co.name + ". " : "")
      + "Bu bilgi yalnızca bu şirket için geçerlidir; diğer şirket için üstteki şirket seçiciden şirketi değiştirip ayrıca girin.";
    $("st-acc-vkn").value = r.vkn || ""; $("st-acc-name").value = r.full_name || "";
    $("st-acc-phone").value = r.phone || ""; $("st-acc-email").value = r.email || "";
    $("st-acc-user").value = r.gib_user || ""; $("st-acc-pw").value = "";
    $("st-acc-pw").placeholder = r.password_set ? "•••••••• (kayıtlı; değiştirmek için yazın)" : "";
    for (const [id, key] of ACC_OPTS) $(id).checked = r[key] !== false;
    $("st-acc-delete").hidden = !r.configured;
    $("st-acc-delete").querySelector("span").textContent = "Kaydı sil";
    accDeleteArmed = null;
  }

  async function saveAccountant(ev) {
    ev.preventDefault();
    const box = clear($("st-acc-msg")), btn = $("st-acc-save"), adminPw = $("st-acc-admin-pw").value;
    if (!adminPw) { alerts(box, ["Önce yönetici şifrenizi girin."], "alert-error"); $("st-acc-admin-pw").focus(); return; }
    const body = {
      vkn: $("st-acc-vkn").value.trim(), full_name: $("st-acc-name").value.trim(), phone: $("st-acc-phone").value.trim() || null,
      email: $("st-acc-email").value.trim() || null, gib_user: $("st-acc-user").value.trim(), gib_password: $("st-acc-pw").value || null,
      current_password: adminPw,
    };
    for (const [id, key] of ACC_OPTS) body[key] = $(id).checked;
    btn.disabled = true;
    let r;
    try { r = await api("/settings/accountant", { method: "POST", body }); }
    catch (e) { btn.disabled = false; alerts(box, [e.message], "alert-error"); return; }
    btn.disabled = false;
    if (r.error_code) {
      alerts(box, r.errors || ["Kaydedilemedi."], "alert-error");
      if (r.error_code === "BAD_PASSWORD") $("st-acc-admin-pw").value = "";
      return;
    }
    $("st-acc-admin-pw").value = "";
    await loadAccountant();
    alerts(clear($("st-acc-msg")), ["Mali müşavir bilgisi kaydedildi. GİB parolası şifrelenerek saklandı."], "alert-ok");
  }

  /** Silme: sayfa içi iki adımlı onay (gömülü tarayıcıda confirm() görünmez); ikinci tıklama 6 sn içinde yapılmalı. */
  async function deleteAccountant() {
    const box = clear($("st-acc-msg")), btn = $("st-acc-delete"), label = btn.querySelector("span");
    if (!accDeleteArmed) {
      accDeleteArmed = setTimeout(() => { accDeleteArmed = null; label.textContent = "Kaydı sil"; }, 6000);
      label.textContent = "Emin misiniz? Silmek için tekrar basın";
      return;
    }
    clearTimeout(accDeleteArmed); accDeleteArmed = null;
    const adminPw = $("st-acc-admin-pw").value;
    if (!adminPw) { label.textContent = "Kaydı sil"; alerts(box, ["Silmek için yönetici şifrenizi girin."], "alert-error"); $("st-acc-admin-pw").focus(); return; }
    btn.disabled = true;
    let r;
    try { r = await api("/settings/accountant/delete", { method: "POST", body: { current_password: adminPw } }); }
    catch (e) { btn.disabled = false; alerts(box, [e.message], "alert-error"); return; }
    btn.disabled = false;
    if (r.error_code) {
      alerts(box, r.errors || ["Silinemedi."], "alert-error");
      if (r.error_code === "BAD_PASSWORD") $("st-acc-admin-pw").value = "";
      label.textContent = "Kaydı sil";
      return;
    }
    $("st-acc-admin-pw").value = "";
    await loadAccountant();
    alerts(clear($("st-acc-msg")), ["Mali müşavir kaydı silindi."], "alert-ok");
  }


  // ----- Şirket bilgileri (teklif / sipariş çıktısı): şirket başına; yönetici + şifre. Logo seçilince önizlenir, "Kaydet" ile yüklenir. -----
  const CO_FIELDS = [["st-co-trade", "trade_name"], ["st-co-address", "address"], ["st-co-phone", "phone"], ["st-co-email", "email"], ["st-co-web", "website"],
    ["st-co-taxoffice", "tax_office"], ["st-co-taxno", "tax_number"], ["st-co-mersis", "mersis"], ["st-co-bank", "bank_info"],
    ["st-co-payment", "payment_terms"], ["st-co-delivery", "delivery_terms"], ["st-co-validity", "validity_terms"]];
  const coLogo = { has: false, url: null, pending: null, remove: false, maxKb: 512 };

  function renderLogo() {
    const box = clear($("st-logo-preview")), url = coLogo.remove ? null : coLogo.pending ? coLogo.pending.dataUrl : coLogo.url;
    if (url) box.append(el("img", { src: url, alt: "Şirket logosu" }));
    else box.append(el("span", { class: "muted", text: coLogo.remove ? "Logo kaldırılacak (Kaydet ile)" : "Logo yüklenmedi" }));
    const rm = $("st-logo-remove"), label = rm.querySelector("span");
    rm.hidden = !(coLogo.pending || coLogo.remove || coLogo.has);
    label.textContent = coLogo.pending ? "Seçimi geri al" : coLogo.remove ? "Kaldırmayı geri al" : "Logoyu kaldır";
    $("st-logo-hint").textContent = coLogo.pending ? "Yeni logo seçildi; “Kaydet” ile yüklenir."
      : "PNG ya da JPEG, en çok " + coLogo.maxKb + " KB. Çıktının sol üstünde görünür; yeni logo “Kaydet” ile yüklenir.";
  }

  function pickLogo(file) {
    const box = clear($("st-co-msg"));
    if (!file) return;
    if (!["image/png", "image/jpeg"].includes(file.type)) { alerts(box, ["Logo PNG ya da JPEG olmalı."], "alert-error"); return; }
    if (file.size > coLogo.maxKb * 1024) { alerts(box, ["Logo en çok " + coLogo.maxKb + " KB olabilir (seçilen: " + Math.ceil(file.size / 1024) + " KB). Daha küçük bir dosya seçin."], "alert-error"); return; }
    const fr = new FileReader();
    fr.onload = () => { coLogo.pending = { dataUrl: String(fr.result) }; coLogo.remove = false; renderLogo(); };
    fr.onerror = () => alerts(box, ["Logo dosyası okunamadı."], "alert-error");
    fr.readAsDataURL(file);
  }

  function undoLogo() {
    if (coLogo.pending) coLogo.pending = null; else if (coLogo.remove) coLogo.remove = false; else if (coLogo.has) coLogo.remove = true;
    $("st-logo-file").value = "";
    renderLogo();
  }

  let coSeq = 0;   // üst üste başlayan okumalardan yalnızca SONUNCUSU uygulanır (gecikmiş eski yanıt, yazılanı ezmesin)
  async function loadCompany() {
    const box = clear($("st-co-msg")), seq = ++coSeq;
    let r;
    try { r = await api("/settings/company-profile"); }
    catch (e) { if (seq === coSeq) alerts(box, [e.message], "alert-error"); return; }
    if (seq !== coSeq) return;
    if (r.error_code) { alerts(box, r.errors || ["Şirket bilgileri okunamadı."], "alert-error"); return; }
    const co = state.me.company;
    $("st-co-company").textContent = (co ? "Şirket: " + co.code + " · " + co.name + ". " : "")
      + "Teklif ve sipariş çıktılarının (PDF / Yazdır) üst bilgisi ve altındaki koşullar. Her şirket için ayrıca girilir; boş bırakılan alan çıktıda görünmez.";
    const f = r.fields || {};
    for (const [id, key] of CO_FIELDS) $(id).value = f[key] || "";
    const seed = $("st-co-seed");
    seed.hidden = r.source !== "suggested";
    seed.textContent = "Bu şirket için henüz kayıt yok: alanlar şirket adından ve EDM satıcı bilgisinden önerildi, çıktılar da kaydedene kadar bu öneriyi kullanır. Eksikleri (adres, banka / IBAN, koşullar) doldurup “Kaydet”e basın.";
    coLogo.has = !!r.has_logo; coLogo.url = r.logo_data_url || null; coLogo.pending = null; coLogo.remove = false; coLogo.maxKb = r.max_logo_kb || 512;
    $("st-logo-file").value = "";
    renderLogo();
  }

  async function saveCompany(ev) {
    ev.preventDefault();
    const box = clear($("st-co-msg")), btn = $("st-co-save"), pw = $("st-co-admin-pw").value;
    if (!$("st-co-trade").value.trim()) { alerts(box, ["Ünvan boş olamaz (çıktının başlığında görünür)."], "alert-error"); $("st-co-trade").focus(); return; }
    if (!pw) { alerts(box, ["Önce yönetici şifrenizi girin."], "alert-error"); $("st-co-admin-pw").focus(); return; }
    const body = { current_password: pw };
    for (const [id, key] of CO_FIELDS) body[key] = $(id).value.trim() || null;
    btn.disabled = true;
    const fail = (list, code) => { btn.disabled = false; alerts(clear($("st-co-msg")), list, "alert-error"); if (code === "BAD_PASSWORD") $("st-co-admin-pw").value = ""; };
    let r;
    try { r = await api("/settings/company-profile", { method: "POST", body }); }
    catch (e) { fail([e.message]); return; }
    if (r.error_code) { fail(r.errors || ["Kaydedilemedi."], r.error_code); return; }
    const done = ["Şirket bilgileri kaydedildi."];
    if (coLogo.pending || coLogo.remove) {
      let l;
      try {
        l = coLogo.pending ? await api("/settings/company-profile/logo", { method: "POST", body: { data_base64: coLogo.pending.dataUrl, current_password: pw } })
          : await api("/settings/company-profile/logo/delete", { method: "POST", body: { current_password: pw } });
      } catch (e) { fail(["Şirket bilgileri kaydedildi ancak logo işlenemedi: " + e.message]); return; }
      if (l.error_code) { fail(["Şirket bilgileri kaydedildi ancak logo işlenemedi: " + (l.errors || []).join(" ")], l.error_code); return; }
      done.push(coLogo.pending ? "Logo yüklendi." : "Logo kaldırıldı.");
    }
    $("st-co-admin-pw").value = "";
    btn.disabled = false;
    await loadCompany();
    alerts(clear($("st-co-msg")), done, "alert-ok");
  }

  // ----- Modül Ayarları (şirket başına; yönetici + şifre) -----
  // Anahtarlar ve bağımlılıklar sunucudan gelir (merkezi kayıt: ModuleRegistry). Bağlı modüller birlikte değişir: ana modül kapatılınca ona bağlı aktif modüller de
  // kapanacak olarak işaretlenir, bağımlı modül açılınca gerekli ana modüller de açılır; hepsi onay penceresinde / satır notunda görünür. Sunucu aynı kuralı yeniden denetler.
  const md = { items: [], orig: new Map(), pending: new Map(), notes: new Map(), saving: false };

  function mdSetItems(items) {
    md.items = items || [];
    md.orig = new Map(md.items.map((m) => [m.key, !!m.active]));
    md.pending = new Map(md.orig);
    md.notes = new Map();
  }
  const mdName = (key) => { const m = md.items.find((x) => x.key === key); return m ? m.name : key; };
  const mdChanges = () => [...md.pending].filter(([k, v]) => md.orig.get(k) !== v);

  /** key'in ilişki kapanışı (depends_on: gerekli ana modüller · dependents: ona bağlı modüller), key hariç. */
  function mdClosure(key, rel) {
    const seen = new Set(), stack = [key];
    while (stack.length) {
      const cur = stack.pop(), m = md.items.find((x) => x.key === cur);
      for (const d of (m && m[rel]) || []) if (!seen.has(d.key)) { seen.add(d.key); stack.push(d.key); }
    }
    return [...seen];
  }

  function mdToggle(m, want) {
    md.notes = new Map();
    if (want) {
      const need = mdClosure(m.key, "depends_on").filter((k) => !md.pending.get(k));
      md.pending.set(m.key, true);
      for (const k of need) md.pending.set(k, true);
      if (need.length) md.notes.set(m.key, "Gerekli " + (need.length > 1 ? "modüller" : "modül") + " de açılacak: " + need.map(mdName).join(", ") + ".");
    } else {
      const bound = mdClosure(m.key, "dependents").filter((k) => md.pending.get(k));
      md.pending.set(m.key, false);
      for (const k of bound) md.pending.set(k, false);
      if (bound.length) md.notes.set(m.key, "Buna bağlı " + (bound.length > 1 ? "modüller" : "modül") + " de pasife alınacak: " + bound.map(mdName).join(", ") + ".");
    }
    mdRender();
  }

  function mdRow(m) {
    const on = md.pending.get(m.key), changed = on !== md.orig.get(m.key);
    const input = el("input", { type: "checkbox", role: "switch", "aria-label": m.name + " modülü", checked: on, disabled: m.core || md.saving });
    input.addEventListener("change", () => mdToggle(m, input.checked));
    const deps = (m.depends_on || []).map((d) => d.name);
    return el("div", { class: "md-row" + (on ? "" : " off") + (changed ? " changed" : ""), "data-key": m.key },
      el("span", { class: "icon-tile", "aria-hidden": "true" }, icon(m.icon || "doc")),
      el("div", { class: "md-main" },
        el("strong", { text: m.name }),
        el("small", { text: m.description }),
        el("div", { class: "md-meta" },
          m.core ? badge("Her zaman açık", "badge-info", "shield") : null,
          m.admin_only ? badge("Yalnızca yönetici", "") : null,
          deps.length ? badge("Gerektirir: " + deps.join(", "), "") : null,
          m.updated_at ? badge("Son değişiklik: " + ctWhen(m.updated_at) + (m.updated_by ? " · " + ctWho(m.updated_by) : ""), "") : null)),
      el("label", { class: "switch" }, input, el("span", { text: on ? "Aktif" : "Pasif" })),
      el("div", { class: "md-note", text: md.notes.get(m.key) || "" }));
  }

  function mdRender() {
    const list = clear($("st-md-list")), n = mdChanges().length;
    list.append(...md.items.map(mdRow));
    $("st-md-save").disabled = n === 0 || md.saving;
    $("st-md-reset").disabled = n === 0 || md.saving;
    $("st-md-status").textContent = n ? n + " değişiklik kaydedilmeyi bekliyor." : "";
  }

  let mdSeq = 0;
  async function loadModules() {
    const box = clear($("st-md-msg")), seq = ++mdSeq;
    let r;
    try { r = await api("/settings/modules"); }
    catch (e) { if (seq === mdSeq) alerts(box, [e.message], "alert-error"); return; }
    if (seq !== mdSeq) return;
    if (r.error_code) { alerts(box, r.errors || ["Modül ayarları okunamadı."], "alert-error"); return; }
    const co = state.me.company;
    $("st-md-company").textContent = (co ? "Şirket: " + co.code + " · " + co.name + ". " : "")
      + "Kullanmadığınız modülleri pasife alın: menüden kalkar ve adresi elle yazılsa da açılmaz. Verileriniz silinmez; tekrar aktif edince olduğu gibi geri gelir. Bu ayar yalnızca bu şirket için geçerlidir.";
    mdSetItems(r.items);
    mdRender();
  }

  /** Pasife alma onayı (confirm() gömülü tarayıcılarda görünmez → sayfa içi pencere). Onaylanırsa true. */
  function mdConfirmOff(keys) {
    return new Promise((resolve) => {
      const dlg = $("md-confirm"), list = clear($("md-confirm-list"));
      $("md-confirm-text").textContent = (keys.length > 1 ? "Bu modüller" : "Bu modül") + " pasife alınırsa menüden kaldırılır ve erişilemez olur. Mevcut verileriniz silinmez.";
      for (const k of keys) list.append(el("li", { text: mdName(k) }));
      let answered = false;
      const finish = (ok) => { if (answered) return; answered = true; resolve(ok); if (dlg.open) dlg.close(); };
      dlg.addEventListener("close", () => finish(false), { once: true });   // Esc
      $("md-confirm-ok").onclick = () => finish(true);
      $("md-confirm-cancel").onclick = () => finish(false);
      $("md-confirm-x").onclick = () => finish(false);
      dlg.showModal();
    });
  }

  async function mdSave() {
    const box = clear($("st-md-msg")), changes = mdChanges();
    if (!changes.length || md.saving) return;
    const pw = $("st-md-admin-pw").value;
    if (!pw) { alerts(box, ["Önce yönetici şifrenizi girin."], "alert-error"); $("st-md-admin-pw").focus(); return; }
    const off = changes.filter(([, v]) => !v).map(([k]) => k);
    if (off.length && !(await mdConfirmOff(off))) return;
    md.saving = true; mdRender();
    let r;
    try { r = await api("/settings/modules", { method: "POST", body: { modules: changes.map(([key, active]) => ({ key, active })), current_password: pw } }); }
    catch (e) { md.saving = false; mdRender(); alerts(box, [e.message], "alert-error"); return; }
    md.saving = false;
    if (r.error_code) {
      alerts(box, r.errors || ["Kaydedilemedi."], "alert-error");
      if (r.error_code === "BAD_PASSWORD") $("st-md-admin-pw").value = "";
      mdRender();
      return;
    }
    $("st-md-admin-pw").value = "";
    mdSetItems(r.items);
    setModules(r.modules);   // önbellek + menü anında güncellenir (sayfa yenilenmez)
    mdRender();
    alerts(clear(box), ["Modül ayarları kaydedildi. Menü güncellendi."], "alert-ok");
  }

  function mdReset() {
    md.pending = new Map(md.orig); md.notes = new Map();
    clear($("st-md-msg"));
    mdRender();
  }

  function renderAccount() {
    const me = st.data.me, box = clear($("st-account"));
    const m = me.methods;
    box.append(
      el("div", { class: "card-head" },
        el("span", { class: "icon-tile", "aria-hidden": "true" }, icon("user")),
        el("div", {}, el("h2", { text: me.display_name || me.username }), el("p", { text: "Kullanıcı adı: " + me.username }))),
      el("div", { class: "row st-badges" },
        me.is_admin ? badge("Yönetici", "badge-info", "shield") : null,
        badge("Authenticator " + (m.totp ? "tanımlı" : "yok"), m.totp ? "badge-ok" : ""),
        badge("WhatsApp " + (m.whatsapp ? "tanımlı" : "yok"), m.whatsapp ? "badge-ok" : ""),
        badge("E-posta: " + (m.email ? me.email : "tanımlı değil"), m.email ? "badge-ok" : "badge-warn")),
      ...(m.email ? [] : [el("div", { class: "alert alert-warn" }, el("div", {}, "Hesabınızda e-posta adresi yok; e-posta ile giriş kodu alamazsınız. Bir yönetici ekleyebilir."))]),
      totpSection(m.totp));
  }

  // ----- Authenticator'ı telefona tanıtma: şifre → QR (ve elle girilecek anahtar) → telefondaki kodla doğrulama -----
  const SVG_NS = "http://www.w3.org/2000/svg";

  /** otpauth adresinden QR kodu (SVG). Kütüphane: js/lib/qrcode.js (MIT); okunabilirlik için beyaz zemin + 4 modül boşluk. */
  function qrSvg(text) {
    const qr = qrcode(0, "M");
    qr.addData(text, "Byte");
    qr.make();
    const n = qr.getModuleCount(), margin = 4, size = n + margin * 2;
    let path = "";
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) if (qr.isDark(y, x)) path += "M" + (x + margin) + " " + (y + margin) + "h1v1h-1z";
    const svg = document.createElementNS(SVG_NS, "svg");
    svg.setAttribute("viewBox", "0 0 " + size + " " + size);
    svg.setAttribute("class", "qr-svg");
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", "Authenticator QR kodu");
    svg.setAttribute("shape-rendering", "crispEdges");
    const bg = document.createElementNS(SVG_NS, "rect");
    for (const [k, v] of [["width", size], ["height", size], ["fill", "#ffffff"]]) bg.setAttribute(k, v);
    const dark = document.createElementNS(SVG_NS, "path");
    dark.setAttribute("d", path); dark.setAttribute("fill", "#000000");
    svg.append(bg, dark);
    return svg;
  }

  function totpSection(has) {
    const wrap = el("div", { class: "st-totp" });
    const msg = el("div", { class: "st-totp-msg", "aria-live": "polite" });
    const body = el("div", { class: "st-totp-body" });
    const fail = (list) => { clear(msg); alerts(msg, list, "alert-error"); };

    function showStart() {
      clear(body); clear(msg);
      const pw = el("input", { type: "password", autocomplete: "current-password", placeholder: "Şifreniz", "aria-label": "Şifreniz", maxlength: "200" });
      const go = el("button", { class: "btn btn-secondary", type: "button", text: has ? "Authenticator'ı yeniden tanıt" : "Authenticator ekle" });
      const run = async () => {
        if (!pw.value) { fail(["Önce şifrenizi girin."]); pw.focus(); return; }
        go.disabled = true;
        let r;
        try { r = await api("/settings/totp/start", { method: "POST", body: { current_password: pw.value } }); }
        catch (e) { go.disabled = false; fail([e.message]); return; }
        pw.value = "";
        go.disabled = false;
        if (r.error_code) { fail(r.errors || ["Başlatılamadı."]); return; }
        showQr(r);
      };
      go.addEventListener("click", run);
      pw.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); run(); } });
      body.append(
        el("p", { class: "muted", text: has
          ? "Authenticator tanımlı. Telefonunuzu değiştirdiyseniz yeniden tanıtabilirsiniz; eski kayıt, doğrulama bitince geçersiz olur."
          : "Telefonunuzdaki Authenticator uygulamasıyla (Google Authenticator, Microsoft Authenticator vb.) giriş kodu alabilirsiniz. Başlamak için şifrenizi girin." }),
        el("div", { class: "row st-pw-row" }, pw, go));
    }

    function showQr(r) {
      clear(body); clear(msg);
      let uri;
      try { uri = qrSvg(r.uri); } catch { uri = null; }
      const key = r.secret.replace(/(.{4})/g, "$1 ").trim();
      const code = el("input", { inputmode: "numeric", autocomplete: "one-time-code", maxlength: "7", placeholder: "6 haneli kod", "aria-label": "Authenticator kodu" });
      const ok = el("button", { class: "btn btn-primary", type: "button", text: "Doğrula ve etkinleştir" });
      const cancel = el("button", { class: "btn btn-secondary", type: "button", text: "Vazgeç", onclick: showStart });
      const verify = async () => {
        if (!/^\d{3}\s?\d{3}$/.test(code.value.trim())) { fail(["6 haneli kodu girin."]); code.focus(); return; }
        ok.disabled = true;
        let v;
        try { v = await api("/settings/totp/confirm", { method: "POST", body: { code: code.value.trim() } }); }
        catch (e) { ok.disabled = false; fail([e.message]); return; }
        ok.disabled = false;
        if (v.error_code) {
          fail(v.errors || ["Doğrulanamadı."]);
          if (v.error_code === "TOTP_EXPIRED") showStart();   // süre doldu / çok yanlış kod: yeniden başlat
          else { code.value = ""; code.focus(); }
          return;
        }
        has = true;
        await loadSettings();
        // loadSettings hesabı yeniden çizdi: başarı iletisi yeni bölümün ileti alanına (yeniden tanıtma başlayınca temizlenir)
        const done = document.querySelector("#st-account .st-totp-msg");
        if (done) alerts(done, ["Authenticator etkinleştirildi. Bundan sonra girişte \"Authenticator\" yöntemiyle telefondaki kodu kullanabilirsiniz."], "alert-ok");
      };
      ok.addEventListener("click", verify);
      code.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); verify(); } });
      body.append(
        el("ol", { class: "st-totp-steps" },
          el("li", { text: "Telefonunuzda Authenticator uygulamasını açın, \"hesap ekle\" → \"QR kodu tara\" deyin." }),
          el("li", { text: "Aşağıdaki QR kodunu okutun (okutamıyorsanız anahtarı elle girin: zaman tabanlı)." }),
          el("li", { text: "Uygulamada görünen 6 haneli kodu aşağıya yazıp doğrulayın." })),
        el("div", { class: "qr-box" },
          uri ? el("div", { class: "qr-frame" }, uri) : el("div", { class: "alert alert-warn" }, el("div", {}, "QR kodu oluşturulamadı; anahtarı elle girin.")),
          el("div", { class: "qr-key" }, el("small", { text: "Elle giriş anahtarı" }), el("code", { text: key }),
            el("small", { class: "muted", text: "Hesap: " + r.account + " · " + r.issuer }))),
        el("div", { class: "row st-pw-row" }, code, ok, cancel),
        el("small", { class: "muted", text: "QR kodu ve anahtar yalnızca sizin içindir; kimseyle paylaşmayın. " + Math.round((r.expires_in || 600) / 60) + " dakika içinde doğrulayın." }));
      code.focus();
    }

    wrap.append(el("h3", { text: "Authenticator (telefon uygulaması)" }), body, msg);
    showStart();
    return wrap;
  }

  function setTransport(t) {
    st.transport = t;
    segSet("st-mail-transport", t);
    for (const e of document.querySelectorAll(".st-smtp")) e.hidden = t === "mail";
  }

  function renderMailForm() {
    const mail = st.data.mail;
    const src = { db: "Şu an bu sayfadan kaydedilen ayarlar kullanılıyor.", env: "Şu an sunucudaki .env ayarları kullanılıyor; buradan kaydederseniz bunların yerine geçer (SMTP şifresini yeniden girin).",
      none: "Henüz posta sunucusu tanımlı değil." };
    $("st-mail-source").textContent = "Giriş kodları bu hesaptan gönderilir. " + (src[mail.source] || "");
    $("st-mail-enabled").checked = mail.enabled;
    setTransport(mail.transport);
    $("st-mail-from").value = mail.from; $("st-mail-name").value = mail.from_name;
    $("st-mail-host").value = mail.host;
    $("st-mail-port").value = mail.port === 587 ? "587" : "465";
    $("st-mail-user").value = mail.user;
    $("st-mail-pw").value = "";
    $("st-mail-pw").placeholder = mail.password_set && mail.source === "db" ? "•••••••• (kayıtlı; değiştirmek için yazın)" : mail.source === "env" ? "Şifreyi girin (zorunlu)" : "";
    clear($("st-mail-msg"));
  }

  function mailBody() {
    const port = Number($("st-mail-port").value);
    return {
      enabled: $("st-mail-enabled").checked, transport: st.transport, from: $("st-mail-from").value.trim(), from_name: $("st-mail-name").value.trim(),
      host: $("st-mail-host").value.trim(), port, secure: port === 587 ? "tls" : "ssl", user: $("st-mail-user").value.trim(),
      password: $("st-mail-pw").value || null, current_password: stPassword(),
    };
  }

  /** Yönetici işlemi gönder; şifre alanı boşsa göndermez. Hata iletileri `box`a yazılır. Başarıda yanıt, değilse null. */
  async function adminPost(path, body, box) {
    clear(box);
    if (!stPassword()) { alerts(box, ["Önce sayfanın üstündeki \"Yönetici şifreniz\" alanını doldurun."], "alert-error"); $("st-admin-pw").focus(); return null; }
    let r;
    // Yönetici şifresi her yönetici isteğine buradan eklenir (satır işlemleri dahil; sunucu her işlemde yeniden doğrular)
    try { r = await api(path, { method: "POST", body: { ...body, current_password: stPassword() } }); }
    catch (e) { alerts(box, [e.message], "alert-error"); return null; }
    if (r.error_code) {
      alerts(box, r.errors || ["İşlem yapılamadı."], "alert-error");
      if (r.error_code === "BAD_PASSWORD") $("st-admin-pw").value = "";
      return null;
    }
    return r;
  }

  async function saveMail(ev) {
    ev.preventDefault();
    const box = $("st-mail-msg"), btn = $("st-mail-save");
    btn.disabled = true;
    const r = await adminPost("/settings/mail", mailBody(), box);
    btn.disabled = false;
    if (!r) return;
    $("st-mail-pw").value = "";
    await loadSettings();
    alerts(clear($("st-mail-msg")), [r.enabled ? "Posta ayarları kaydedildi. E-posta ile giriş kodu etkin; \"Test e-postası gönder\" ile deneyin." : "E-posta ile giriş kodu kapatıldı."], "alert-ok");
  }

  async function testMail() {
    const box = $("st-mail-msg"), btn = $("st-mail-test");
    btn.disabled = true;
    const r = await adminPost("/settings/mail/test", { current_password: stPassword() }, box);
    btn.disabled = false;
    if (r) alerts(box, ["Test e-postası " + r.to + " adresine gönderildi. Gelen kutusunu (ve spam klasörünü) kontrol edin."], "alert-ok");
  }

  function renderUsers() {
    const box = clear($("st-users"));
    const list = st.data.users || [];
    if (!list.length) { box.append(el("div", { class: "list-empty", text: "Kullanıcı yok." })); return; }
    box.append(el("div", { class: "st-user-list" }, list.map(userRow)));
  }

  function userRow(u) {
    const self = st.data.me.username === u.username;
    const emailInput = el("input", { type: "email", value: u.email || "", maxlength: "254", placeholder: "E-posta adresi", "aria-label": u.username + " e-posta", inputmode: "email" });
    const msg = el("div", { class: "st-row-msg" });
    const act = async (body, ok) => {
      const r = await adminPost("/settings/users/" + u.id, body, msg);
      if (r) { await loadSettings(); if (ok) alerts(clear($("st-u-msg")), [ok], "alert-ok"); }
    };
    const last = u.last_login_at ? new Date(u.last_login_at).toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit" }) : "hiç girmedi";
    return el("div", { class: "st-user" + (u.active ? "" : " st-user-off") },
      el("div", { class: "st-user-main" },
        el("strong", { text: u.display_name || u.username }),
        el("small", { class: "muted", text: u.username + " · son giriş: " + last }),
        el("div", { class: "row st-badges" },
          u.is_admin ? badge("Yönetici", "badge-info") : null, u.active ? null : badge("Pasif", "badge-danger"), u.locked ? badge("Kilitli", "badge-warn") : null,
          badge(u.email ? "E-posta" : "E-posta yok", u.email ? "badge-ok" : "badge-warn"), u.totp ? badge("Authenticator") : null, u.whatsapp ? badge("WhatsApp") : null)),
      el("div", { class: "st-user-email" },
        emailInput,
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "E-postayı kaydet",
          onclick: () => act({ action: "email", email: emailInput.value.trim() }, u.username + " için e-posta adresi kaydedildi; açık oturumları kapandı.") })),
      el("div", { class: "st-user-actions" },
        // Kendi hesabınızı pasifleştiremez / yöneticiliğinizi kaldıramazsınız (sunucu da reddeder)
        self ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", text: u.active ? "Pasifleştir" : "Aktifleştir",
          onclick: () => act({ action: "active", active: !u.active }, u.username + (u.active ? " pasifleştirildi." : " aktifleştirildi.")) }),
        self ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", text: u.is_admin ? "Yöneticiliği kaldır" : "Yönetici yap",
          onclick: () => act({ action: "admin", admin: !u.is_admin }, u.username + (u.is_admin ? " artık yönetici değil." : " yönetici yapıldı.")) }),
        u.locked ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Kilidi aç", onclick: () => act({ action: "unlock" }, u.username + " için kilit kaldırıldı.") }) : null),
      msg);
  }

  function randomPassword() {
    const sets = ["ABCDEFGHJKLMNPQRSTUVWXYZ", "abcdefghijkmnopqrstuvwxyz", "23456789", "!@#$%*-_+="];
    const all = sets.join("");
    const pick = (s) => { const b = new Uint32Array(1); let x; do { crypto.getRandomValues(b); x = b[0]; } while (x >= Math.floor(4294967296 / s.length) * s.length); return s[x % s.length]; };
    const chars = sets.map(pick);
    while (chars.length < 16) chars.push(pick(all));
    for (let i = chars.length - 1; i > 0; i--) { const b = new Uint32Array(1); crypto.getRandomValues(b); const j = b[0] % (i + 1); [chars[i], chars[j]] = [chars[j], chars[i]]; }
    return chars.join("");
  }

  async function createUser(ev) {
    ev.preventDefault();
    const box = $("st-u-msg"), btn = $("st-u-create");
    if (!$("st-u-name").value.trim() || !$("st-u-email").value.trim() || !$("st-u-pw").value) {
      alerts(clear(box), ["Kullanıcı adı, e-posta ve şifre gerekli."], "alert-error");
      return;
    }
    btn.disabled = true;
    const r = await adminPost("/settings/users", {
      username: $("st-u-name").value.trim(), display_name: $("st-u-display").value.trim(), email: $("st-u-email").value.trim(),
      password: $("st-u-pw").value, is_admin: $("st-u-admin").checked, current_password: stPassword(),
    }, box);
    btn.disabled = false;
    if (!r) return;
    for (const id of ["st-u-name", "st-u-display", "st-u-email", "st-u-pw"]) $(id).value = "";
    $("st-u-pw").type = "password"; $("st-u-admin").checked = false;
    await loadSettings();
    const done = ["Kullanıcı oluşturuldu: " + r.user.username + ". Giriş: kullanıcı adı + şifre, ardından " + r.user.email + " adresine gelen kod."];
    alerts(clear(box), done, "alert-ok");
    if (!r.mail_active) alerts(box, ["E-posta ile giriş şu an etkin değil: yukarıdaki posta ayarlarını kaydedip etkinleştirmezseniz bu kullanıcı giriş yapamaz."], "alert-warn");
  }

  // ---------- Stok sayımı ----------
  // Oturum (depo) aç, barkod/stok kodu okut (kamera, USB okuyucu, el terminali: hepsi "yaz + Enter"), adet gir, önizle.
  // WOLVOX'a yazmaz: önizleme yalnızca fark ve TL karşılığını gösterir; stok güncelleme ayrı, onaylı aşamadır.
  const ct = { seq: 0, sessions: [], depots: null, session: null, items: [], hot: null, preview: null, write: null, confirmPost: false, posting: false, busy: false, pending: null, queue: [],
    cam: { stream: null, timer: null, detector: null, lastCode: "", lastAt: 0 } };
  const CT_NOKBD = "kf-count-nokbd";
  const ctKey = () => "kf-count-session:" + (companyCode || "default");
  const ctQ = (n) => num.format(n);
  const ctQInput = (n) => String(n).replace(".", ",");
  const ctWho = (u) => String(u || "").replace(/^php:/, "");
  const ctWhen = (iso) => iso ? new Date(iso).toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit" }) : "";
  const ctSigned = (n) => (n > 0 ? "+" : "") + ctQ(n);
  const ctCls = (n) => (n > 0 ? "ct-pos" : n < 0 ? "ct-neg" : "");
  const CT_STATUS = { OPEN: ["Açık", "badge-ok"], CANCELLED: ["İptal", ""], POSTED: ["WOLVOX'a işlendi", "badge-info"], POSTING: ["Yazım yarıda — kontrol edin", "badge-warn"] };
  const ctStatusText = (s) => (s.reversal_of ? "geri alma sayımı · " : "") + (s.status === "OPEN" ? "açık" : s.status === "CANCELLED" ? "iptal edildi"
    : s.status === "POSTED" ? "WOLVOX'a işlendi (fiş " + s.wolvox_count_id + ")" + (s.reversed_by ? " · geri alındı" : "") : "WOLVOX'a yazım yarıda kaldı; WOLVOX'ta fişi kontrol edin");

  async function loadCount() {
    const seq = ++ct.seq;
    const warn = clear($("ct-warnings")), list = clear($("ct-list"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Sayımlar okunuyor…"));
    let r;
    try { r = await api("/stockcount"); }
    catch (e) { if (seq === ct.seq) { clear(list); alerts(warn, [e.message], "alert-error"); } return; }
    if (seq !== ct.seq) return;
    if (r.error_code) { clear(list); alerts(warn, r.errors, "alert-error"); return; }
    ct.sessions = r.items || [];
    renderCountList();
    if (ct.session) {   // açık oturum ekranı sayfaya dönüşte korunur
      renderCountSession();
      if (ct.pending) { const p = ct.pending; ct.pending = null; scanCode(p.code, p.qty); }   // "Stok kartı aç"tan dönüş: okutmayı tekrarla
      return;
    }
    let remembered = null;
    try { remembered = localStorage.getItem(ctKey()); } catch { /* gizli pencere */ }
    const open = ct.sessions.find((s) => s.id === remembered && s.status === "OPEN");
    if (open) openCount(open.id);
    else renderCountSession();
  }

  function renderCountList() {
    const list = clear($("ct-list"));
    if (!ct.sessions.length) { list.append(el("div", { class: "list-empty", text: "Henüz sayım yok. “Yeni sayım” ile bir depo seçip başlayın." })); return; }
    list.append(el("div", { class: "ct-sessions" }, ct.sessions.map((s) => el("div", { class: "ct-sess" + (s.status === "OPEN" ? "" : " closed") },
      el("div", { class: "ct-sess-main" },
        el("strong", { text: s.title }),
        el("small", { class: "muted", text: s.item_count + " ürün · toplam " + ctQ(s.total_counted) + " adet · " + ctWhen(s.created_at) + " · " + ctWho(s.created_by) }),
        ct.confirmDelete === s.id ? el("div", { class: "alert alert-warn" },
          el("div", { text: "“" + s.title + "” sayımı silinsin mi?" + (s.status === "POSTED" ? " Bu sayım WOLVOX'a işlenmişti: silmek WOLVOX'taki stok hareketini SİLMEZ, yalnızca bu listeden kaldırır." : "")
            + " Silinen sayımı “Silinen kayıtları listele”den geri alabilirsiniz." }),
          el("button", { class: "btn btn-danger-solid btn-sm", type: "button", text: "Evet, sil", onclick: () => deleteCount(s.id) }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Vazgeç", onclick: () => { ct.confirmDelete = null; renderCountList(); } })) : null),
      el("div", { class: "ct-sess-end" }, badge(s.depo, "badge-info"), s.reversal_of ? badge("Geri alma", "badge-warn") : null, badge(...(CT_STATUS[s.status] || [s.status, ""])),
        s.reversed_by ? badge("Geri alındı", "badge-warn") : null,
        el("button", { class: "btn btn-sm " + (s.status === "OPEN" ? "btn-primary" : "btn-ghost"), type: "button", text: s.status === "OPEN" ? "Devam et" : "Görüntüle",
          onclick: () => openCount(s.id) }),
        s.status === "POSTING" ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Sayımı listeden sil (geri alınabilir)", onclick: () => { ct.confirmDelete = s.id; renderCountList(); } },
          icon("x"), el("span", { text: "Sil" })))))));
  }

  async function deleteCount(id) {
    if (ct.busyDelete) return;
    ct.busyDelete = true;
    let r;
    try { r = await api("/stockcount/" + encodeURIComponent(id) + "/delete", { method: "POST", body: {} }); }
    catch (e) { ct.busyDelete = false; alerts(clear($("ct-warnings")), [e.message], "alert-error"); return; }
    ct.busyDelete = false; ct.confirmDelete = null;
    if (r.error_code) { alerts(clear($("ct-warnings")), r.errors, "alert-error"); return; }
    await loadCount();
    alerts(clear($("ct-warnings")), ["Sayım silindi. Geri almak için “Silinen kayıtları listele”yi kullanın."], "alert-ok");
  }

  // ---------- Silinen sayımlar (geri alma) ----------
  async function loadDeletedCounts() {
    const warn = clear($("cd-warnings")), list = clear($("cd-list"));
    let r;
    try { r = await api("/stockcount/deleted"); } catch (e) { alerts(warn, [e.message], "alert-error"); return; }
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
    const items = r.items || [];
    $("cd-count").textContent = items.length ? items.length + " silinmiş sayım" : "";
    if (!items.length) { list.append(el("div", { class: "list-empty", text: "Silinmiş sayım yok." })); return; }
    list.append(el("div", { class: "ct-sessions" }, items.map((d) => {
      const s = d.session;
      return el("div", { class: "ct-sess closed" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: s.title }),
          el("small", { class: "muted", text: s.item_count + " ürün · toplam " + ctQ(s.total_counted) + " adet · oluşturulma " + ctWhen(s.created_at) + " · silinme " + ctWhen(d.deleted_at) + " · " + ctWho(d.deleted_by) })),
        el("div", { class: "ct-sess-end" }, badge(s.depo, "badge-info"), badge(...(CT_STATUS[s.status] || [s.status, ""])),
          el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Geri al", onclick: () => restoreCount(s.id) })));
    })));
  }

  async function restoreCount(id) {
    let r;
    try { r = await api("/stockcount/" + encodeURIComponent(id) + "/restore", { method: "POST", body: {} }); }
    catch (e) { alerts(clear($("cd-warnings")), [e.message], "alert-error"); return; }
    if (r.error_code) { alerts(clear($("cd-warnings")), r.errors, "alert-error"); return; }
    await loadDeletedCounts();
    alerts(clear($("cd-warnings")), ["Sayım geri alındı; sayım listesinde görünür."], "alert-ok");
  }

  async function openCount(id) {
    const warn = clear($("ct-warnings"));
    let r;
    try { r = await api("/stockcount/" + encodeURIComponent(id)); } catch (e) { alerts(warn, [e.message], "alert-error"); return; }
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
    ct.session = r.session; ct.items = r.items || []; ct.preview = null; ct.hot = null;
    clear($("ct-last")).hidden = true;
    try { localStorage.setItem(ctKey(), id); } catch { /* gizli pencere */ }
    renderCountSession();
    if (ct.session.status === "OPEN") $("ct-code").focus();
  }

  function leaveCount() {
    stopCamera();
    ct.session = null; ct.items = []; ct.preview = null; ct.hot = null; ct.pending = null;
    try { localStorage.removeItem(ctKey()); } catch { /* gizli pencere */ }
    clear($("ct-warnings"));
    renderCountSession();
    loadCount();
  }

  function renderCountSession() {
    const s = ct.session, open = !!s && s.status === "OPEN";
    $("ct-session").hidden = !s;
    $("ct-list-card").hidden = !!s;
    $("sk-card").hidden = !!s;   // Stok ara yalnızca sayım listesinde (oturum açıkken gizli)
    $("ct-new").hidden = !!s;
    if (!s) return;
    $("ct-s-title").textContent = s.title;
    $("ct-s-sub").textContent = s.depo + " deposu · " + ctStatusText(s) + " · " + ctWhen(s.created_at) + " · " + ctWho(s.created_by);
    $("ct-scan-form").hidden = !open; $("ct-nokbd").closest("label").hidden = !open;
    $("ct-cancel-btn").hidden = !open; $("ct-preview-btn").hidden = !open;
    $("ct-import-btn").hidden = !open; $("ct-export-btn").hidden = false;
    if (!open || ctImp.file === null) { clear($("ct-import")).hidden = true; ctImp.file = null; }
    // Tersine sayım: yalnız WOLVOX'a işlenmiş, henüz geri alınmamış ve kendisi geri alma olmayan sayımda
    $("ct-reverse-btn").hidden = !(s.status === "POSTED" && s.wolvox_count_id && !s.reversed_by && !s.reversal_of);
    $("ct-reverse-confirm").hidden = true;
    if (!open) stopCamera();
    $("ct-confirm").hidden = true;
    renderCountItems();
    renderCountPreview();
  }

  function renderCountItems() {
    const open = ct.session && ct.session.status === "OPEN";
    const total = ct.items.reduce((a, i) => a + i.counted, 0);
    $("ct-items-title").textContent = "Okutulanlar · " + ct.items.length + " ürün · " + ctQ(total) + " adet";
    const box = clear($("ct-items"));
    if (!ct.items.length) { box.append(el("div", { class: "list-empty", text: open ? "Henüz ürün okutulmadı." : "Bu sayımda ürün yok." })); return; }
    box.append(el("div", { class: "ct-items-list" }, ct.items.map((i) => {
      const inp = el("input", { value: ctQInput(i.counted), inputmode: "decimal", "aria-label": i.stock_code + " sayılan adet", disabled: !open });
      inp.addEventListener("change", () => setItemQty(i, inp));
      inp.addEventListener("keydown", (ev) => { if (ev.key === "Enter") { ev.preventDefault(); inp.blur(); } });
      // Açık sayımda ürün adına tıklayınca WOLVOX stok kartı düzenlenir (ad, barkod, KDV, fiyat, web görünürlüğü)
      const mainAttrs = open ? { title: "Stok kartını düzenle (ad, barkod, KDV, fiyat)", onclick: () => ceOpen(i), class: "ct-item-main row-open", role: "button", tabindex: "0",
        onkeydown: (ev) => { if (ev.key === "Enter" || ev.key === " ") { ev.preventDefault(); ceOpen(i); } } } : { class: "ct-item-main" };
      return el("div", { class: "ct-item" + (ct.hot === i.stock_id ? " hot" : "") },
        el("div", mainAttrs, el("strong", { text: i.stock_name || i.stock_code }),
          el("small", { class: "muted", text: i.stock_code + (i.barcode ? " · " + i.barcode : "") + " · " + i.scans + " okutma" })),
        el("div", { class: "ct-item-end" }, inp,
          open ? el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Oturumdan çıkar", "aria-label": i.stock_code + " çıkar", onclick: () => removeItem(i) }, icon("trash")) : null));
    })));
  }

  function setLast(kind, nodes) {
    const box = clear($("ct-last"));
    box.className = "ct-last" + (kind ? " " + kind : "");
    box.append(...nodes);
    box.hidden = false;
  }

  async function ctPost(path, body) {
    let r;
    try { r = await api(path, { method: "POST", body }); }
    catch (e) { alerts(clear($("ct-warnings")), [e.message], "alert-error"); return null; }
    return r;
  }

  async function scanCode(rawCode, qtyText) {
    const s = ct.session;
    if (!s || s.status !== "OPEN") return;
    const code = String(rawCode || "").trim();
    if (!code) return;
    const qty = qtyText === undefined || qtyText === "" ? 1 : parseTr(qtyText);
    if (qty === null || !(qty > 0)) { setLast("err", [el("strong", { text: "Adet geçersiz: 0'dan büyük bir sayı girin." })]); return; }
    if (ct.busy) { ct.queue.push([code, qtyText]); return; }   // okuyucu hızlı okutursa sıraya al
    ct.busy = true;
    try {
      const r = await ctPost("/stockcount/" + s.id + "/scan", { code, quantity: qty });
      if (!r) return;
      if (r.error_code === "STOCK_NOT_FOUND") {
        beep(false);
        setLast("err", [el("strong", { text: "Stok bulunamadı: " + code }),
          el("small", { text: "Kartı olmayan ürün: Stok ekle ile kart açın (barkod hazır gelir); sayıma dönünce aynı okutma otomatik tekrarlanır." }),
          el("div", { class: "ct-last-actions" }, el("button", { class: "btn btn-primary btn-sm", type: "button", onclick: () => {
            ct.pending = { code, qty: qtyText };
            stopCamera();
            prefillCard("#stok-ekle", { "sc-barcode": code });
          } }, icon("box-plus"), el("span", { text: "Stok kartı aç" })))]);
      } else if (r.error_code === "AMBIGUOUS_STOCK") {
        beep(false);
        setLast("warn", [el("strong", { text: "Bu barkod birden fazla stoğa ait; birini seçin:" }),
          el("div", { class: "ct-last-actions" }, (r.candidates || []).map((c) => el("button", { class: "btn btn-ghost btn-sm", type: "button",
            text: c.code + " · " + (c.name || ""), onclick: () => scanCode(c.code, qtyText) })))]);
      } else if (r.error_code === "SESSION_CLOSED" || r.error_code === "NOT_FOUND") {
        alerts(clear($("ct-warnings")), r.errors, "alert-error");
        await openCount(s.id);
      } else if (r.error_code) {
        setLast("err", [el("strong", { text: (r.errors && r.errors[0]) || "Okutulamadı." })]);
      } else {
        beep(true);
        const it = r.item;
        const next = { session_id: s.id, stock_id: it.id, stock_code: it.code, stock_name: it.name, barcode: it.barcode, counted: r.counted, scans: r.scans };
        ct.items = [next, ...ct.items.filter((x) => x.stock_id !== it.id)];
        ct.hot = it.id; ct.preview = null;
        setLast(r.system_balance < 0 ? "warn" : "", [el("strong", { text: it.name || it.code }),
          el("small", { class: "muted", text: it.code + (it.barcode ? " · " + it.barcode : "") }),
          el("div", { class: "ct-last-nums" }, el("span", {}, "Sayılan ", el("b", { text: ctQ(r.counted) })), el("span", {}, "Sistem ", el("b", { text: ctQ(r.system_balance) })),
            el("span", {}, "Fark ", el("b", { class: ctCls(r.diff), text: ctSigned(r.diff) })))]);
        renderCountItems(); renderCountPreview();
      }
    } finally {
      ct.busy = false;
      const q = ct.queue.shift();
      if (q) scanCode(q[0], q[1]);
    }
  }

  async function setItemQty(item, inp) {
    const q = parseTr(inp.value);
    if (q === null || q < 0) { inp.value = ctQInput(item.counted); return; }
    const r = await ctPost("/stockcount/" + ct.session.id + "/items/" + item.stock_id, { quantity: q });
    if (!r) return;
    if (r.error_code) { alerts(clear($("ct-warnings")), r.errors, "alert-error"); inp.value = ctQInput(item.counted); return; }
    ct.items = r.items || []; ct.session = r.session; ct.hot = null; ct.preview = null;
    renderCountItems(); renderCountPreview();
  }

  async function removeItem(item) {
    const r = await ctPost("/stockcount/" + ct.session.id + "/items/" + item.stock_id + "/delete", {});
    if (!r) return;
    if (r.error_code) { alerts(clear($("ct-warnings")), r.errors, "alert-error"); return; }
    ct.items = r.items || []; ct.session = r.session; ct.hot = null; ct.preview = null;
    renderCountItems(); renderCountPreview();
  }

  // ---- Sayım Excel'i: indir / Excel'den al (WOLVOX'a yazmaz; sayım yine Önizle + "WOLVOX'a işle" ile işlenir) ----
  const XLSX_TYPE = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
  const ctImp = { file: null, name: "", how: "set", busy: false };

  async function exportCount(btn) {
    const s = ct.session;
    if (!s) return;
    const text = btn.querySelector("span"), old = text.textContent, warn = clear($("ct-warnings"));
    btn.disabled = true; text.textContent = "Hazırlanıyor…";
    try {
      const r = await fetch(apiUrl("/stockcount/" + s.id + "/export"), { credentials: "same-origin", headers: withCompany({}) });
      if (r.status === 401) { location.replace(CFG.login); return; }
      if (!r.ok || !(r.headers.get("content-type") || "").includes("spreadsheet")) {
        const j = await r.json().catch(() => ({}));
        throw new Error((j.errors && j.errors[0]) || "Excel alınamadı (" + r.status + ").");
      }
      const m = /filename="?([^";]+)"?/i.exec(r.headers.get("content-disposition") || ""), name = m ? m[1] : "sayim.xlsx";
      saveBlob(new Blob([await r.arrayBuffer()], { type: XLSX_TYPE }), name);
      alerts(warn, ["Sayım Excel'i indirildi: " + name], "alert-ok");
    } catch (e) { alerts(warn, [e.message], "alert-error"); }
    finally { btn.disabled = false; text.textContent = old; }
  }

  function bufferToBase64(buf) {
    const bytes = new Uint8Array(buf);
    let bin = "";
    for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
    return btoa(bin);
  }

  async function pickImportFile(input) {
    const f = input.files && input.files[0];
    input.value = "";   // aynı dosya yeniden seçilebilsin
    if (!f || !ct.session) return;
    const warn = clear($("ct-warnings"));
    if (!/\.xlsx$/i.test(f.name)) { alerts(warn, ["Yalnızca .xlsx dosyası alınır (Excel'de \"Farklı kaydet → Excel Çalışma Kitabı\")."], "alert-error"); return; }
    if (f.size > 5 * 1024 * 1024) { alerts(warn, ["Dosya çok büyük (en fazla 5 MB)."], "alert-error"); return; }
    ctImp.file = bufferToBase64(await f.arrayBuffer()); ctImp.name = f.name; ctImp.how = "set";
    await importCall(false);
  }

  /** apply=false: yalnızca eşleştirir ve özet gösterir; apply=true: sayıma işler. */
  async function importCall(apply) {
    const s = ct.session, box = $("ct-import");
    if (!s || !ctImp.file || ctImp.busy) return;
    ctImp.busy = true;
    clear(box).hidden = false;
    box.append(el("div", { class: "muted", text: apply ? "Sayıma alınıyor…" : "Dosya okunuyor ve ürünler eşleştiriliyor…" }));
    let r;
    try { r = await api("/stockcount/" + s.id + "/import", { method: "POST", body: { file: ctImp.file, mode: apply ? "apply" : "preview", how: ctImp.how } }); }
    catch (e) { r = { error_code: "ERROR", errors: [e.message] }; }
    finally { ctImp.busy = false; }
    if (r.error_code) { closeImport(); alerts(clear($("ct-warnings")), r.errors, "alert-error"); return; }
    if (r.applied) {
      ct.items = r.items || []; ct.session = r.session; ct.hot = null; ct.preview = null;
      closeImport();
      renderCountItems(); renderCountPreview();
      const sk = r.skipped, left = sk.not_found_count + sk.ambiguous_count + sk.invalid_count;
      alerts(clear($("ct-warnings")), [r.imported + " ürün Excel'den sayıma alındı." + (left ? " " + left + " satır alınmadı (bulunamayan / okunamayan)." : "")], "alert-ok");
      return;
    }
    renderImport(r);
  }

  function closeImport() { ctImp.file = null; clear($("ct-import")).hidden = true; }

  function renderImport(r) {
    const box = clear($("ct-import")), sm = r.summary, sk = r.skipped;
    box.hidden = false;
    const skippedList = (title, list, fmt) => list.length ? el("div", { class: "ct-imp-skip" }, el("strong", { text: title }),
      el("ul", {}, list.map((x) => el("li", { text: fmt(x) })))) : null;
    const how = (value, label, hint) => el("label", { class: "check-line" },
      el("input", { type: "radio", name: "ct-imp-how", value, checked: ctImp.how === value, onchange: () => { ctImp.how = value; importCall(false); } }),
      el("span", {}, el("strong", { text: label }), " — ", hint));
    box.append(
      el("div", { class: "ct-imp-head" }, el("strong", { text: "Excel'den al: " + ctImp.name }),
        el("small", { class: "muted", text: sm.rows + " satır okundu · " + sm.products + " ürün eşleşti · toplam " + ctQ(sm.total) + " adet"
          + (sm.duplicates ? " · " + sm.duplicates + " üründe tekrarlayan satırlar toplandı" : "") })),
      el("div", { class: "ct-imp-how" },
        how("set", "Üzerine yaz", "ürünün sayılan adedi dosyadaki adet olur (aynı sayımı indirip düzenleyip geri yüklemek için)"),
        how("add", "Mevcut adede ekle", "dosyadaki adet, sayımdaki adedin üstüne eklenir")),
      sm.products ? el("div", { class: "table-wrap" }, el("table", { class: "table" },
        el("thead", {}, el("tr", {}, el("th", { text: "Stok kodu" }), el("th", { text: "Ürün" }), el("th", { class: "num", text: "Şimdi" }),
          el("th", { class: "num", text: "Dosya" }), el("th", { class: "num", text: "Sonuç" }))),
        el("tbody", {}, r.lines.slice(0, 30).map((l) => el("tr", {}, el("td", { text: l.code }), el("td", { text: l.name || "" }),
          el("td", { class: "num", text: ctQ(l.current) }), el("td", { class: "num", text: ctQ(l.file) }), el("td", { class: "num", text: ctQ(l.result) })))))) : null,
      sm.products > 30 ? el("small", { class: "muted", text: "İlk 30 ürün gösterildi; hepsi sayıma alınır." }) : null,
      skippedList("Stok kartı bulunamadı — bu satırlar alınmaz (" + sk.not_found_count + ")", sk.not_found, (x) => "Satır " + x.row + ": " + x.code),
      skippedList("Birden fazla karta uyuyor — bu satırlar alınmaz (" + sk.ambiguous_count + ")", sk.ambiguous, (x) => "Satır " + x.row + ": " + x.code),
      skippedList("Okunamayan satırlar — alınmaz (" + sk.invalid_count + ")", sk.invalid, (x) => "Satır " + x.row + ": " + x.reason),
      skippedList("Adet sınırını aşan ürünler — alınmaz", sk.too_large, (x) => x),
      el("div", { class: "ct-last-actions" },
        el("button", { class: "btn btn-primary btn-sm", type: "button", disabled: sm.products ? null : "", onclick: () => importCall(true) }, icon("check"), el("span", { text: sm.products ? sm.products + " ürünü sayıma al" : "Alınacak ürün yok" })),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", onclick: closeImport }, icon("x"), el("span", { text: "Vazgeç" }))));
  }

  async function cancelCount() {
    const r = await ctPost("/stockcount/" + ct.session.id + "/cancel", {});
    if (!r) return;
    if (r.error_code) { alerts(clear($("ct-warnings")), r.errors, "alert-error"); return; }
    stopCamera();
    ct.session = r.session; ct.items = r.items || [];
    renderCountSession();
  }

  async function previewCount(btn) {
    const text = btn.querySelector("span"), old = text.textContent;
    btn.disabled = true; text.textContent = "Hesaplanıyor…";
    try {
      const r = await api("/stockcount/" + ct.session.id + "/preview");
      if (r.error_code) { alerts(clear($("ct-warnings")), r.errors, "alert-error"); return; }
      ct.preview = r.preview; ct.write = r.write || null; ct.confirmPost = false;
      renderCountPreview();
      $("ct-preview").scrollIntoView({ behavior: "smooth", block: "start" });
    } catch (e) { alerts(clear($("ct-warnings")), [e.message], "alert-error"); }
    finally { btn.disabled = false; text.textContent = old; }
  }

  function renderCountPreview() {
    const box = clear($("ct-preview")), p = ct.preview;
    box.hidden = !p;
    if (!p) return;
    const t = p.totals;
    box.append(el("div", { class: "card-head" }, el("span", { class: "icon-tile", "aria-hidden": "true" }, icon("doc")),
      el("div", {}, el("h2", { text: "Önizleme · " + p.depo }), el("p", { text: ctWhen(p.as_of) + " itibarıyla; WOLVOX'a yazılmadı." }))));
    for (const w of p.warnings) box.append(el("div", { class: "alert " + (w.startsWith("ÖNİZLEME") ? "alert-info" : "alert-warn") }, el("div", {}, w)));
    const card = (label, value, sub) => el("div", { class: "r-card" }, el("small", { text: label }), el("strong", { text: value }), sub ? el("span", { class: "muted", text: sub }) : null);
    box.append(el("div", { class: "ct-p-cards" },
      card("Farkın TL karşılığı (net)", TL(t.net_value), t.diff_lines_without_cost ? t.diff_lines_without_cost + " satır maliyetsiz, dahil değil" : "tahmini (Tip 7)"),
      card("Fazla (artış)", TL(t.increase_value), t.increases + " ürün"),
      card("Eksik (azalış)", TL(t.decrease_value), t.decreases + " ürün"),
      card("Tüm depolar toplam stok etkisi", ctSigned(t.total_stock_effect) + " adet", t.double_count_risks ? t.double_count_risks + " satırda çift sayım riski" : "")));
    const th = (text, cls) => el("th", { class: cls || "", text });
    const rows = p.lines.map((l) => el("tr", {},
      el("td", {}, el("strong", { text: l.name || l.code }), el("small", { text: l.code + (l.barcode ? " · " + l.barcode : "") }),
        l.warnings.map((w) => el("small", { class: "ct-warn", text: "⚠ " + w }))),
      el("td", { class: "num", text: ctQ(l.counted) }), el("td", { class: "num", text: ctQ(l.system) }),
      el("td", { class: "num " + ctCls(l.diff), text: ctSigned(l.diff) }),
      el("td", { class: "num", text: l.unit_cost === null || l.unit_cost === undefined ? "—" : price4.format(l.unit_cost) }),
      el("td", { class: "num " + ctCls(l.diff_value || 0), text: l.diff_value === null || l.diff_value === undefined ? (l.diff ? "maliyet yok" : "—") : TL(l.diff_value) }),
      el("td", { class: "num", text: ctQ(l.total_before) + " → " + ctQ(l.total_after) })));
    box.append(el("div", { class: "ct-p-table-wrap" }, el("table", { class: "ct-p-table" },
      el("thead", {}, el("tr", {}, th("Ürün"), th("Sayılan", "num"), th("Sistem", "num"), th("Fark", "num"), th("Birim maliyet ₺", "num"), th("Fark ₺", "num"), th("Tüm depolar", "num"))),
      el("tbody", {}, rows))));
    renderWritePanel(box);
  }

  // ---- WOLVOX'a işle (önizlemenin altında; sunucu ayarına göre: kapalı / prova / gerçek yazım) ----
  function renderWritePanel(box) {
    const w = ct.write, panel = el("div", { class: "ct-write", id: "ct-write" });
    box.append(panel);
    if (!w) return;
    const t = ct.preview.totals;
    for (const m of w.errors || []) panel.append(el("div", { class: "alert alert-error" }, el("div", {}, m)));
    for (const m of w.warnings || []) panel.append(el("div", { class: "alert alert-warn" }, el("div", {}, m)));
    if (w.mode === "DISABLED") { panel.append(el("div", { class: "alert alert-info" }, el("div", {}, "WOLVOX'a sayım işleme kapalı (sunucu ayarı). Önizleme yalnızca bilgi içindir."))); return; }
    if (!w.can_write) return;
    if (!w.profile_found) { panel.append(el("div", { class: "alert alert-error" }, el("div", {}, "Sayım yazımı için gerekli profil dosyası (config) sunucuda yok; WOLVOX'a işlenemez."))); return; }
    const dry = w.mode === "DRY_RUN", rev = !!(ct.session && ct.session.reversal_of);
    const info = el("div", { class: "ct-write-info" },
      el("strong", { text: (dry ? "Prova: " : rev ? "Geri alma, WOLVOX'a işlenecek: " : "WOLVOX'a işlenecek: ") + w.lines + " ürün · " + (t.net_value ? "net " + TL(t.net_value) : "tutar yok") }),
      el("small", { class: "muted", text: dry ? "Prova modunda WOLVOX'a hiçbir şey yazılmaz; plan doğrulanır."
        : rev ? "Önceki sayımın farkları ters yönde yeni bir fişle " + ct.preview.depo + " deposuna yazılır; eski fiş silinmez."
        : "Stok hareketleri " + ct.preview.depo + " deposuna yazılır; yazıldıktan sonra sayım işlenmiş olur. Yanlışsa işlenmiş sayımdaki \"Tersine sayım\" ile geri alabilirsiniz." }));
    panel.append(info);
    if (!ct.confirmPost) {
      panel.append(el("button", { class: "btn btn-success btn-lg", type: "button", onclick: () => { ct.confirmPost = true; renderCountPreview(); } },
        icon("check"), el("span", { text: dry ? "Prova çalıştır" : "WOLVOX'a işle" })));
      return;
    }
    panel.append(el("div", { class: "alert alert-warn" }, el("div", {}, dry ? "Prova çalıştırılsın mı?" : "Emin misiniz? " + w.lines + " ürünün stok hareketi " + ct.preview.depo + " deposuna WOLVOX'a yazılacak.")),
      el("div", { class: "ct-write-actions" },
        el("button", { class: "btn btn-success btn-lg", type: "button", disabled: ct.posting, onclick: commitCount }, icon("check"), el("span", { text: ct.posting ? "İşleniyor…" : dry ? "Evet, prova yap" : "Evet, WOLVOX'a işle" })),
        el("button", { class: "btn btn-ghost btn-lg", type: "button", disabled: ct.posting, text: "Vazgeç", onclick: () => { ct.confirmPost = false; renderCountPreview(); } })));
  }

  /** İşlenmiş sayımı tersine çevirecek yeni (açık) sayımı hazırlar; kullanıcı onu normal önizleme + "WOLVOX'a işle" ile işler. */
  async function reverseCount() {
    const warn = clear($("ct-warnings")), btn = $("ct-reverse-yes"), id = ct.session.id;
    btn.disabled = true;
    let r;
    try { r = await api("/stockcount/" + id + "/reverse", { method: "POST", body: {} }); }
    catch (e) { btn.disabled = false; alerts(warn, [e.message], "alert-error"); return; }
    btn.disabled = false;
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); $("ct-reverse-confirm").hidden = true; return; }
    await openCount(r.session.id);   // önce aç (uyarıları temizler), sonra mesajı göster
    alerts(clear($("ct-warnings")), ["Geri alma sayımı hazırlandı (fiş " + r.original_count_id + " tersine çevrilecek). Önizleyip \"WOLVOX'a işle\" ile onaylayın; WOLVOX'a henüz hiçbir şey yazılmadı."], "alert-ok");
  }

  async function commitCount() {
    if (ct.posting || !ct.write) return;
    ct.posting = true; renderCountPreview();
    const warn = clear($("ct-warnings"));
    let r;
    try { r = await api("/stockcount/" + ct.session.id + "/commit", { method: "POST", body: { hash: ct.write.hash } }); }
    catch (e) { ct.posting = false; ct.confirmPost = false; alerts(warn, [e.message + " Sonucu WOLVOX'ta kontrol edin; sayım listesinden durumuna bakın."], "alert-error"); renderCountPreview(); return; }
    ct.posting = false; ct.confirmPost = false;
    if (r.error_code) {
      alerts(warn, r.errors, "alert-error");
      if (r.error_code === "PREVIEW_STALE") { previewCount($("ct-preview-btn")); return; }   // bakiye değişti: yeni önizleme
      if (r.error_code === "ALREADY_POSTED") { await openCount(ct.session.id); return; }
      renderCountPreview(); return;
    }
    if (r.dry_run) {
      alerts(warn, ["Prova tamam: " + r.summary.lines + " ürün işlenecekti" + (r.summary.total ? ", net " + TL(r.summary.total) : "") + ". WOLVOX'a hiçbir şey yazılmadı."], "alert-ok");
      for (const m of r.warnings || []) alerts(warn, [m], "alert-warn");
      renderCountPreview(); return;
    }
    const v = r.verification || {};
    alerts(warn, ["WOLVOX'a işlendi: fiş " + r.count_id + " · " + r.rows_inserted + " satır · evrak " + r.first_evrak + (r.last_evrak && r.last_evrak !== r.first_evrak ? "–" + r.last_evrak : "") +
      (v.clean ? ". Geri okuma: plan ile birebir." : ". Geri okumada fark var: WOLVOX'ta fişi kontrol edin.")], v.clean ? "alert-ok" : "alert-warn");
    for (const m of v.issues || []) alerts(warn, [m], "alert-warn");
    ct.preview = null; ct.write = null;
    await openCount(ct.session.id);   // oturum artık "işlendi": yalnızca görüntülenir
  }

  // ---- yeni sayım ----
  async function openCountForm() {
    const f = $("ct-form"), warn = clear($("ct-warnings"));
    f.hidden = false;
    if (!ct.depots) {
      let r;
      try { r = await api("/stockcount/depots"); } catch (e) { alerts(warn, [e.message], "alert-error"); return; }
      if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
      ct.depots = r;
    }
    const sel = clear($("ct-depo"));
    sel.append(el("option", { value: "", text: "Depo seçin…" }), ...ct.depots.items.filter((d) => d && d !== ".").map((d) => el("option", { value: d, text: d })));
    $("ct-title").value = "";
    sel.focus();
  }

  async function startCount(ev) {
    ev.preventDefault();
    const warn = clear($("ct-warnings"));
    const depo = $("ct-depo").value;
    if (!depo) { alerts(warn, ["Depo seçin."], "alert-error"); return; }
    const btn = $("ct-start"); btn.disabled = true;
    try {
      const r = await api("/stockcount", { method: "POST", body: { depo, title: $("ct-title").value.trim() || null } });
      if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
      $("ct-form").hidden = true;
      await openCount(r.session.id);
    } catch (e) { alerts(warn, [e.message], "alert-error"); }
    finally { btn.disabled = false; }
  }

  // ---- geri bildirim: kısa ses + titreşim (kullanıcı hareketinden sonra çalışır; desteklenmezse sessiz) ----
  let audioCtx = null;
  function beep(ok) {
    try { if (navigator.vibrate) navigator.vibrate(ok ? 40 : [80, 60, 80]); } catch { /* destek yok */ }
    try {
      audioCtx = audioCtx || new (window.AudioContext || window.webkitAudioContext)();
      const o = audioCtx.createOscillator(), g = audioCtx.createGain();
      o.frequency.value = ok ? 1100 : 220; g.gain.value = 0.08;
      o.connect(g); g.connect(audioCtx.destination);
      o.start(); o.stop(audioCtx.currentTime + (ok ? 0.08 : 0.25));
    } catch { /* destek yok */ }
  }

  // ---- kamera ile barkod okuma (tarayıcının BarcodeDetector'ı: Chrome/Android, Edge). Desteklemeyen tarayıcıda okuyucu / elle giriş kullanılır. ----
  // Kamera hedefi: sayım okutması (varsayılan) ya da stok kartı düzenleme penceresindeki barkod alanı (CE_CAM)
  const CT_CAM = { box: "ct-cam-box", video: "ct-video", msg: "ct-cam-msg", ready: "Barkodu çerçeveye tutun; okununca otomatik eklenir.",
    onCode: (code) => scanCode(code, $("ct-qty").value.trim()) };
  function camMsg(text, isError) {
    const m = $((ct.cam.cfg || CT_CAM).msg);
    m.textContent = text;
    m.className = isError ? "ct-neg" : "muted";
  }

  // Yedek okuyucu (tarayıcıda BarcodeDetector yoksa, ör. iPhone Safari): ZXing (js/lib/zxing-library.min.js, @zxing/library 0.21.3).
  // Yalnızca gerektiğinde yüklenir; SRI ile doğrulanır (kaynak/sürüm: js/lib/zxing-library-SOURCE.txt).
  const ZXING_URL = "js/lib/zxing-library.min.js";
  const ZXING_SRI = "sha384-BzBxP10ZE72aitqj5UMmUsbKFliP/DZqA8Wq+BNNhlIJDGoEd1tpkMYXOg9+n6sB";
  function loadZxing() {
    if (window.ZXing) return Promise.resolve();
    return new Promise((resolve, reject) => {
      const s = document.createElement("script");
      s.src = ZXING_URL; s.integrity = ZXING_SRI;
      s.onload = () => (window.ZXing ? resolve() : reject(new Error("Barkod kütüphanesi başlatılamadı.")));
      s.onerror = () => reject(new Error("Barkod kütüphanesi yüklenemedi."));
      document.head.append(s);
    });
  }

  /** BarcodeDetector.detect(video) ile aynı sözleşme: [{rawValue}] ya da []. Kareyi küçültüp ZXing ile çözer. */
  function makeZxingDetector() {
    const Z = window.ZXing;
    const F = Z.BarcodeFormat;
    const hints = new Map();
    hints.set(Z.DecodeHintType.POSSIBLE_FORMATS, [F.EAN_13, F.EAN_8, F.UPC_A, F.UPC_E, F.CODE_128, F.CODE_39, F.ITF, F.CODABAR, F.QR_CODE, F.DATA_MATRIX]);
    hints.set(Z.DecodeHintType.TRY_HARDER, true);
    const reader = new Z.MultiFormatReader();
    reader.setHints(hints);
    const canvas = document.createElement("canvas");
    const ctx = canvas.getContext("2d", { willReadFrequently: true });
    return {
      async detect(video) {
        const w = video.videoWidth, h = video.videoHeight;
        if (!w || !h) return [];
        const scale = Math.min(1, 960 / w);
        canvas.width = Math.round(w * scale); canvas.height = Math.round(h * scale);
        ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
        try {
          const bitmap = new Z.BinaryBitmap(new Z.HybridBinarizer(new Z.HTMLCanvasElementLuminanceSource(canvas)));
          return [{ rawValue: reader.decodeWithState(bitmap).getText() }];
        } catch { return []; }   // barkod bulunamadı (NotFoundException) ya da bozuk kare: normal, bir sonrakini dener
      },
    };
  }

  async function startCamera(cfg = CT_CAM) {
    ct.cam.cfg = cfg;
    const box = $(cfg.box);
    box.hidden = false;
    $(cfg.video).hidden = true;   // kamera gerçekten açılana kadar boş siyah kutu görünmesin
    if (!window.isSecureContext || !navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
      camMsg("Kamera yalnızca güvenli bağlantıda (https) açılır.", true); return;
    }
    try {
      if ("BarcodeDetector" in window) {
        const supported = await window.BarcodeDetector.getSupportedFormats();
        const want = ["ean_13", "ean_8", "upc_a", "upc_e", "code_128", "code_39", "itf", "codabar", "qr_code", "data_matrix"].filter((f) => supported.includes(f));
        ct.cam.detector = new window.BarcodeDetector(want.length ? { formats: want } : undefined);
        ct.cam.interval = 180;
      } else {
        camMsg("Barkod okuyucu hazırlanıyor…", false);
        await loadZxing();
        ct.cam.detector = makeZxingDetector();
        ct.cam.interval = 250;   // ZXing kareyi kendisi çözer: biraz daha seyrek
      }
      ct.cam.stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" } }, audio: false });
    } catch (e) {
      stopCamera(true);
      camMsg(e && e.name === "NotAllowedError" ? "Kamera izni verilmedi. Tarayıcı ayarlarından bu site için kamerayı açın." : "Kamera açılamadı: " + (e && e.message ? e.message : "bilinmeyen hata"), true);
      return;
    }
    const v = $(cfg.video);
    v.hidden = false;
    v.srcObject = ct.cam.stream;
    try { await v.play(); } catch { /* kullanıcı hareketi gerekebilir */ }
    camMsg(cfg.ready, false);
    const tick = async () => {
      if (!ct.cam.stream) return;
      try {
        if (v.readyState >= 2) {
          const found = await ct.cam.detector.detect(v);
          const code = found && found[0] && found[0].rawValue;
          const now = Date.now();
          if (code && !(code === ct.cam.lastCode && now - ct.cam.lastAt < 2500)) {   // aynı barkodu arka arkaya saymasın
            ct.cam.lastCode = code; ct.cam.lastAt = now;
            await cfg.onCode(code);
          } else if (code) ct.cam.lastAt = now;
        }
      } catch { /* kare okunamadı: bir sonrakinde dener */ }
      if (ct.cam.stream) ct.cam.timer = setTimeout(tick, ct.cam.interval || 180);
    };
    ct.cam.timer = setTimeout(tick, 300);
  }

  function stopCamera(keepBox) {
    clearTimeout(ct.cam.timer); ct.cam.timer = null;
    if (ct.cam.stream) for (const t of ct.cam.stream.getTracks()) t.stop();
    ct.cam.stream = null; ct.cam.lastCode = "";
    const cfg = ct.cam.cfg || CT_CAM;
    const v = $(cfg.video); if (v) v.srcObject = null;
    if (!keepBox) $(cfg.box).hidden = true;
  }

  // ---------- Stok sayımı → ürün adı: WOLVOX stok kartını düzenle ----------
  // GET /cards/stocks/{id} (kartın güncel hali) · POST /cards/stocks/{id}/update (ad, barkod, KDV, web görünürlüğü, satış fiyatı). Yazım sunucuda
  // WOLVOX_ALLOW_STOCK_UPDATE ister (kapalıysa Kaydet pasif). Barkod sayımdaki okutma akışıyla girilir: okuyucu (Enter) ya da kamera; okunan barkodun
  // başka stokta olup olmadığı hemen denetlenir. Kod, birim, ek barkod ve resim değişmez.
  const ce = { item: null, card: null, busy: false, seq: 0, scanSeq: 0, onSaved: null };   // onSaved: Stok listesinden açıldıysa kayıt sonrası yapılacak iş
  const CE_CAM = { box: "ce-cam-box", video: "ce-video", msg: "ce-cam-msg", ready: "Yeni barkodu çerçeveye tutun; okununca alana yazılır.", onCode: (code) => ceBarcode(code) };
  const CE_FIELDS = ["ce-name", "ce-barcode", "ce-vat", "ce-price", "ce-web", "ce-save", "ce-cam"];

  function ceKbd(on) { $("ce-barcode").inputMode = on ? "none" : "text"; }

  async function ceOpen(item) {
    stopCamera();
    ce.item = item; ce.card = null;
    const seq = ++ce.seq;
    for (const id of ["ce-msg", "ce-barcode-hint", "ce-price-hint"]) clear($(id));
    $("ce-note").hidden = true; $("ce-cam-box").hidden = true;
    $("ce-code").textContent = item.stock_code + " · kod değişmez; geçmiş belgeler kesim anındaki adla kalır.";
    $("ce-name").value = item.stock_name || ""; $("ce-barcode").value = item.barcode || ""; $("ce-price").value = ""; $("ce-web").checked = false;
    $("ce-vat").replaceChildren(...((state.me && state.me.vat_rates) || [0, 1, 10, 20]).map((v) => el("option", { value: String(v), text: "%" + v })));
    let nokbd = false;
    try { nokbd = localStorage.getItem(CT_NOKBD) === "1"; } catch { /* gizli pencere */ }
    $("ce-nokbd").checked = nokbd; ceKbd(nokbd);
    for (const id of CE_FIELDS) $(id).disabled = true;
    $("ce-dialog").showModal();
    let r;
    try { r = await api("/cards/stocks/" + item.stock_id); }
    catch (e) { if (seq === ce.seq) alerts($("ce-msg"), [e.message], "alert-error"); return; }
    if (seq !== ce.seq) return;
    if (r.error_code) { alerts($("ce-msg"), r.errors, "alert-error"); return; }
    const c = r.item;
    ce.card = c;
    if (![...$("ce-vat").options].some((o) => o.value === String(c.vat_rate))) $("ce-vat").append(el("option", { value: String(c.vat_rate), text: "%" + c.vat_rate }));
    $("ce-name").value = c.name; $("ce-barcode").value = c.barcode || ""; $("ce-vat").value = String(c.vat_rate); $("ce-web").checked = !!c.web_visible;
    $("ce-price").value = c.price === null || c.price === undefined ? "" : String(c.price).replace(".", ",");
    $("ce-price-hint").textContent = c.price_editable ? "Para birimi: " + (c.price_currency === "USD" ? "$ USD" : "₺ TL") + " (değişmez); boş = değişmez." : "Satış fiyatı satırı tek değil ya da yok: fiyatı WOLVOX'tan değiştirin.";
    for (const id of CE_FIELDS) $(id).disabled = false;
    $("ce-price").disabled = !c.price_editable;
    if (!r.edit_flag) {
      $("ce-note").textContent = "WOLVOX'ta stok kartı düzenleme bu sunucuda kapalı (WOLVOX_ALLOW_STOCK_UPDATE). Alanlar görülebilir, kaydedilemez.";
      $("ce-note").hidden = false; $("ce-save").disabled = true;
    } else if (!r.editable) {
      $("ce-note").textContent = "Prova modu: Kaydet WOLVOX'u değiştirmez, yalnızca yapılacak farkı gösterir.";
      $("ce-note").hidden = false;
    }
    $("ce-name").focus();
  }

  /** Okunan / yazılan barkod: alana yazılır ve başka stokta kayıtlı mı hemen denetlenir (kayıtta sunucu da denetler). */
  async function ceBarcode(raw) {
    const code = String(raw || "").trim();
    const hint = clear($("ce-barcode-hint")), seq = ++ce.scanSeq;
    $("ce-barcode").value = code;
    hint.className = "field-hint";
    if (!code || !ce.card) return;
    if (code === (ce.card.barcode || "")) { hint.textContent = "Barkod değişmedi."; return; }
    beep(true);
    hint.textContent = "Kontrol ediliyor…";
    let list = null;
    try { list = await api("/stocks?q=" + encodeURIComponent(code)); } catch { /* kayıtta denetlenir */ }
    if (seq !== ce.scanSeq) return;
    if (list === null) { hint.textContent = "Barkod okundu: " + code + " (başka stokta var mı denetlenemedi; kayıtta denetlenir)."; return; }
    const other = list.filter((s) => !s.suggested && s.barcode === code && s.code !== ce.card.code);
    if (other.length) {
      beep(false);
      hint.className = "field-hint ct-neg";
      hint.textContent = "Bu barkod başka stokta kayıtlı: " + other.map((s) => s.code + " " + (s.name || "")).join(", ") + ". Kaydedilemez.";
    } else hint.textContent = "Yeni barkod okundu: " + code + " (başka stokta yok).";
  }

  async function ceSave(ev) {
    ev.preventDefault();
    if (ce.busy || !ce.card) return;
    const box = clear($("ce-msg")), btn = $("ce-save");
    const priceText = $("ce-price").value.trim(), price = parseTr(priceText);
    if (priceText !== "" && price === null) { alerts(box, ["Fiyat sayı olmalı."], "alert-error"); return; }
    ce.busy = true; btn.disabled = true;
    let r;
    try {
      r = await api("/cards/stocks/" + ce.card.id + "/update", { method: "POST", body: {
        name: $("ce-name").value, barcode: $("ce-barcode").value.trim() || null, vat_rate: Number($("ce-vat").value),
        price: $("ce-price").disabled ? null : price, price_currency: ce.card.price_currency || "TRY", web_visible: $("ce-web").checked } });
    } catch (e) { ce.busy = false; btn.disabled = false; alerts(box, [e.message], "alert-error"); return; }
    ce.busy = false; btn.disabled = false;
    if (r.error_code) { alerts(box, (r.errors || []).concat(r.warnings || []), r.error_code === "NOTHING_TO_CHANGE" ? "alert-info" : "alert-error"); return; }
    const changes = (r.card && r.card.changes) || [];
    if (r.dry_run) { alerts(box, ["Prova: WOLVOX'ta değişiklik yapılmadı. Yapılacak fark:"].concat(changes, r.warnings || []), "alert-info"); return; }
    stopCamera();
    const saved = ce.onSaved; ce.onSaved = null;
    $("ce-dialog").close();
    if (saved) { await saved([r.code + " stok kartı güncellendi."].concat(changes, r.warnings || [])); return; }   // Stok listesi: listeyi yenile
    if (ct.session) await openCount(ct.session.id);   // ad / barkod kopyaları sunucuda güncellendi: listeyi yeniden yükle
    alerts(clear($("ct-warnings")), [r.code + " stok kartı güncellendi."].concat(changes, r.warnings || []), "alert-ok");
  }

  function initCardEdit() {
    $("ce-form").addEventListener("submit", ceSave);
    const barcode = $("ce-barcode");
    barcode.addEventListener("focus", () => barcode.select());   // yeniden okutma: mevcut barkodun üzerine yazılır
    barcode.addEventListener("keydown", (ev) => { if (ev.key === "Enter") { ev.preventDefault(); ceBarcode(barcode.value); barcode.select(); } });
    barcode.addEventListener("change", () => ceBarcode(barcode.value));
    $("ce-nokbd").addEventListener("change", (e) => {
      ceKbd(e.target.checked);
      $("ct-nokbd").checked = e.target.checked; $("ct-code").inputMode = e.target.checked ? "none" : "text";
      try { localStorage.setItem(CT_NOKBD, e.target.checked ? "1" : "0"); } catch { /* gizli pencere */ }
      barcode.focus();
    });
    $("ce-cam").addEventListener("click", () => (ct.cam.stream && ct.cam.cfg === CE_CAM ? stopCamera() : (stopCamera(), startCamera(CE_CAM))));
    $("ce-cam-stop").addEventListener("click", () => stopCamera());
    for (const id of ["ce-x", "ce-cancel"]) $(id).addEventListener("click", () => $("ce-dialog").close());
    $("ce-dialog").addEventListener("close", () => { stopCamera(); ce.seq++; ce.onSaved = null; });
  }
  initCardEdit();

  function initCount() {
    let nokbd = false;
    try { nokbd = localStorage.getItem(CT_NOKBD) === "1"; } catch { /* gizli pencere */ }
    $("ct-nokbd").checked = nokbd;
    $("ct-code").inputMode = nokbd ? "none" : "text";
    $("ct-nokbd").addEventListener("change", (e) => {
      $("ct-code").inputMode = e.target.checked ? "none" : "text";
      try { localStorage.setItem(CT_NOKBD, e.target.checked ? "1" : "0"); } catch { /* gizli pencere */ }
      $("ct-code").focus();
    });
    $("ct-scan-form").addEventListener("submit", (e) => {
      e.preventDefault();
      const code = $("ct-code").value, qty = $("ct-qty").value.trim();
      $("ct-code").value = "";
      $("ct-qty").value = "1";
      scanCode(code, qty);
      $("ct-code").focus();
    });
    $("ct-cam").addEventListener("click", () => (ct.cam.stream ? stopCamera() : startCamera()));
    $("ct-cam-stop").addEventListener("click", () => stopCamera());
    $("ct-new").addEventListener("click", openCountForm);
    $("ct-form-cancel").addEventListener("click", () => { $("ct-form").hidden = true; });
    $("ct-form").addEventListener("submit", startCount);
    $("ct-back").addEventListener("click", leaveCount);
    $("ct-preview-btn").addEventListener("click", (e) => previewCount(e.currentTarget));
    $("ct-export-btn").addEventListener("click", (e) => exportCount(e.currentTarget));
    $("ct-import-btn").addEventListener("click", () => $("ct-import-file").click());
    $("ct-import-file").addEventListener("change", (e) => pickImportFile(e.currentTarget));
    $("ct-cancel-btn").addEventListener("click", () => { $("ct-confirm").hidden = false; });
    $("ct-cancel-no").addEventListener("click", () => { $("ct-confirm").hidden = true; });
    $("ct-cancel-yes").addEventListener("click", cancelCount);
    $("ct-reverse-btn").addEventListener("click", () => { $("ct-reverse-confirm").hidden = false; });
    $("ct-reverse-no").addEventListener("click", () => { $("ct-reverse-confirm").hidden = true; });
    $("ct-reverse-yes").addEventListener("click", reverseCount);
    document.addEventListener("visibilitychange", () => { if (document.hidden) stopCamera(); });   // arka plana geçince kamera kapanır
  }
  initCount();

  // ---------- Sayım → Stok ara: barkod / stok kodu / ürün adı → depo bazında güncel adet (kutucuklar) + hangi sayımlarda sayıldı (salt okunur) ----------
  // GET /stockcount/find?q= (aday stoklar) · GET /stockcount/find/{id} (depo adetleri + sayımlar). Adet = WOLVOX STOKHR bakiyesi (Σ giriş − Σ çıkış, depo adına göre).
  const sk = { seq: 0, detailSeq: 0, items: [] };

  function skTile(name, qty, opts = {}) {
    return el("div", { class: "depo-tile" + (qty === 0 ? " zero" : qty < 0 ? " neg" : "") + (opts.total ? " total" : "") },
      el("span", { class: "depo-name", text: name }),
      el("strong", { class: "depo-qty num", text: num.format(qty) }),
      opts.note ? el("small", { class: "muted", text: opts.note }) : null);
  }

  async function skOpen(item) {
    clear($("sk-results"));
    const box = clear($("sk-detail")), seq = ++sk.detailSeq;
    box.append(el("div", { class: "list-empty", text: "Yükleniyor…" }));
    let r;
    try { r = await api("/stockcount/find/" + item.id); }
    catch (e) { if (seq === sk.detailSeq) { clear(box); alerts(box, [e.message], "alert-error"); } return; }
    if (seq !== sk.detailSeq) return;
    clear(box);
    if (r.error_code) { alerts(box, r.errors, "alert-error"); return; }
    const s = r.item;
    box.append(el("div", { class: "sk-head" }, el("strong", { text: s.name || s.code }),
      el("small", { class: "muted", text: [s.code, s.barcode ? "Barkod " + s.barcode : null, s.unit].filter(Boolean).join(" · ") })));
    const tiles = r.depots.map((d) => skTile(d.name, d.qty, d.is_main ? { note: "ana depo" } : {}));
    if (r.unassigned !== 0) tiles.push(skTile("Depo belirtilmemiş", r.unassigned, { note: "hareketinde depo adı yok" }));
    tiles.push(skTile("Toplam", r.total, { total: true, note: r.as_of + " itibarıyla" }));
    box.append(el("div", { class: "depo-tiles" }, tiles));
    box.append(el("h3", { class: "sk-sub", text: "Sayımlarda" }));
    if (!r.counts.length) box.append(el("div", { class: "list-empty", text: "Bu ürün henüz hiçbir sayımda okutulmamış." }));
    else box.append(el("div", { class: "ct-sessions" }, r.counts.map((c) =>
      el("div", { class: "ct-sess" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: c.title }), el("small", { class: "muted", text: [trDate(c.date), c.depo].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, badge(c.status === "POSTED" ? "İşlendi" : c.status === "CANCELLED" ? "İptal" : "Açık", c.status === "POSTED" ? "badge-ok" : ""),
          el("strong", { class: "num", text: num.format(c.counted) + " sayıldı" }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Aç", onclick: () => openCount(c.session_id) }))))));
  }

  /** Arama: openFirst (Enter / okuyucu) ilk adayı hemen açar; aksi halde tek aday ya da kesin barkod/kod eşleşmesi otomatik açılır. */
  async function skRun(q, openFirst) {
    const res = clear($("sk-results")), seq = ++sk.seq;
    if (!q.trim()) { clear($("sk-detail")); return; }
    let r;
    try { r = await api("/stockcount/find?q=" + encodeURIComponent(q.trim())); }
    catch (e) { if (seq === sk.seq) res.append(empty(e.message)); return; }
    if (seq !== sk.seq) return;
    if (r.error_code) { res.append(empty((r.errors || [])[0] || "Arama yapılamadı.")); return; }
    sk.items = r.items || [];
    if (!sk.items.length) { clear($("sk-detail")); res.append(empty("Eşleşen stok bulunamadı.")); return; }
    if (openFirst || sk.items.length === 1 || (sk.items[0].exact && !sk.items[1]?.exact)) { skOpen(sk.items[0]); return; }
    clear($("sk-detail"));
    res.append(...[suggestHint(sk.items), ...sk.items.map((it) => el("button", { class: "result", type: "button", onclick: () => skOpen(it) },
      el("div", { class: "result-main" }, el("strong", { text: it.name || it.code }),
        el("small", { text: [it.code, it.barcode ? "Barkod " + it.barcode : null, it.unit].filter(Boolean).join(" · ") }))))].filter(Boolean));
  }
  const skSearch = debounce((q) => skRun(q, false), 250);

  function initStockFind() {
    $("sk-q").addEventListener("input", (e) => skSearch(e.target.value));
    $("sk-q").addEventListener("keydown", (e) => {
      if (e.key !== "Enter") return;
      e.preventDefault();   // okuyucu Enter gönderir: beklemeden ara ve ilk adayı aç
      skRun(e.target.value, true);
    });
  }
  initStockFind();

  // ---------- Teklifler / Siparişler ----------
  // Cari + stok kartlarıyla belge hazırlanır; belgeler Kolay Fatura'nın deposunda durur (WOLVOX'a yazılmaz). Teklif → siparişe çevrilebilir; her ikisi
  // "Faturaya aktar" ile fatura sihirbazını doldurur: fatura mevcut onaylı akıştan kesilir ve kesilince belge "Faturalandı" olur (sunucu iki kez faturalamayı engeller).
  const DC_STATUS = {
    quote: { DRAFT: ["Taslak", ""], SENT: ["Gönderildi", "badge-info"], ACCEPTED: ["Onaylandı", "badge-ok"], REJECTED: ["Reddedildi", "badge-warn"], ORDERED: ["Siparişe çevrildi", "badge-info"], INVOICED: ["Faturalandı", "badge-ok"] },
    order: { OPEN: ["Açık", "badge-ok"], CANCELLED: ["İptal", ""], INVOICED: ["Faturalandı", "badge-info"] },
  };
  const DC_SETTABLE = { quote: ["DRAFT", "SENT", "ACCEPTED", "REJECTED"], order: ["OPEN", "CANCELLED"] };
  const DC_EDITABLE = { quote: ["DRAFT", "SENT", "ACCEPTED"], order: ["OPEN"] };
  const dc = { type: "quote", status: "", q: "", seq: 0, id: null, doc: null, customer: null, lines: [], dirty: false, busy: false, pendingOpen: null, items: [] };
  const dcLabel = (t = dc.type) => (t === "order" ? "Sipariş" : "Teklif");
  const dcEditable = () => !dc.doc || DC_EDITABLE[dc.type].includes(dc.doc.status);
  const dcMsg = (list, cls) => alerts(clear($("dc-msg")), list, cls);
  const deMsg = (list, cls) => alerts(clear($("de-msg")), list, cls);

  /**
   * Satır tutarları — sunucudaki DocumentTotals.Line ile AYNI kural (2 hane, yarım yukarı): iskonto KDV hariç fiyatta matraha, KDV dahil fiyatta KDV dahil tutara uygulanır;
   * iskonto 0 iken eski hesapla birebir aynıdır. Tutarlar bilgi amaçlıdır (faturada WOLVOX hesabı geçerli).
   */
  function dcLineAmounts(l) {
    const q = Number(l.quantity), p = Number(l.price);
    if (!(q > 0) || !(p >= 0) || Number.isNaN(p)) return null;
    const d = Number(l.discount) > 0 ? Number(l.discount) : 0, rate = Number(l.vat_rate), div = 1 + rate / 100;
    let base, net, vat, gross;
    if (l.includesVat) {
      const g0 = round(q * p, 2);
      gross = round(g0 - round(g0 * d / 100, 2), 2);
      net = round(gross / div, 2); vat = round(gross - net, 2); base = round(g0 / div, 2);
    } else {
      base = round(q * p, 2); net = round(base - round(base * d / 100, 2), 2);
      vat = round(net * rate / 100, 2); gross = round(net + vat, 2);
    }
    return { base, disc: Math.max(round(base - net, 2), 0), net, vat, gross };
  }

  function dcTotals(lines) {
    let base = 0, disc = 0, excl = 0, vat = 0, gross = 0;
    for (const l of lines) {
      const a = dcLineAmounts(l);
      if (!a) continue;
      base += a.base; disc += a.disc; excl += a.net; vat += a.vat; gross += a.gross;
    }
    return { base: round(base, 2), disc: round(disc, 2), excl: round(excl, 2), vat: round(vat, 2), gross: round(gross, 2) };
  }

  function dcSetType(type) {
    dc.type = type === "order" ? "order" : "quote";
    const quote = dc.type === "quote";
    $("dc-title").textContent = quote ? "Teklifler" : "Siparişler";
    $("dc-desc").textContent = quote ? "Cari ve stok kartlarıyla teklif hazırlayın, durumunu izleyin, siparişe çevirin ya da faturaya aktarın."
      : "Cari ve stok kartlarıyla sipariş girin, durumunu izleyin ve faturaya aktarın.";
    $("dc-new-text").textContent = quote ? "Yeni teklif" : "Yeni sipariş";
    $("de-valid-lbl").textContent = quote ? "Geçerlilik tarihi" : "Teslim tarihi";
    const seg = clear($("dc-status"));
    for (const [v, t] of [["", "Tümü"], ...Object.entries(DC_STATUS[dc.type]).map(([k, x]) => [k, x[0]])])
      seg.append(el("button", { type: "button", "data-v": v, class: v === dc.status ? "active" : "", text: t }));
    if (!seg.querySelector(".active")) { dc.status = ""; seg.firstChild.classList.add("active"); }
  }

  async function dcLoadList() {
    const seq = ++dc.seq, list = clear($("dc-list"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Okunuyor…"));
    let r;
    try { r = await api("/documents?type=" + dc.type + "&status=" + encodeURIComponent(dc.status) + "&q=" + encodeURIComponent(dc.q)); }
    catch (e) { if (seq === dc.seq) { clear(list); dcMsg([e.message], "alert-error"); } return; }
    if (seq !== dc.seq) return;
    clear(list);
    if (r.error_code) { dcMsg(r.errors, "alert-error"); return; }
    dc.items = r.items || [];
    if (!dc.items.length) { list.append(el("div", { class: "list-empty", text: dc.q || dc.status ? "Eşleşen kayıt yok." : "Henüz " + dcLabel().toLowerCase() + " yok. “Yeni” ile başlayın." })); return; }
    const today = state.me.today;
    list.append(el("div", { class: "ct-sessions" }, dc.items.map((d) => {
      const [stText, stCls] = (DC_STATUS[d.type === "ORDER" ? "order" : "quote"][d.status]) || [d.status, ""];
      const expired = d.type === "QUOTE" && d.valid_until && d.valid_until < today && ["DRAFT", "SENT"].includes(d.status);
      return el("div", { class: "ct-sess" + (["INVOICED", "CANCELLED", "REJECTED", "ORDERED"].includes(d.status) ? " closed" : "") },
        el("div", { class: "ct-sess-main" }, el("strong", { text: d.no + " · " + d.customer_name }),
          el("small", { class: "muted", text: [shortDate(d.date), d.valid_until ? (d.type === "ORDER" ? "teslim " : "geçerlilik ") + shortDate(d.valid_until) : null, d.line_count + " kalem", d.invoice_no ? "fatura " + d.invoice_no : null, d.note].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, badge(stText, stCls), expired ? badge("Süresi doldu", "badge-warn") : null,
          el("strong", { class: "num", text: AMT(d.total_gross, d.price_currency) }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Aç", onclick: () => deOpen(d.id) }),
          el("button", { class: "btn btn-ghost btn-sm btn-act", type: "button", title: "Yazdır", "aria-label": d.no + " yazdır", onclick: (e) => docOutput(d.id, "print", e.currentTarget, dcListErr) }, icon("print")),
          el("button", { class: "btn btn-ghost btn-sm btn-act", type: "button", title: "PDF indir", "aria-label": d.no + " PDF indir", onclick: (e) => docOutput(d.id, "download", e.currentTarget, dcListErr) }, icon("download"))));
    })));
  }

  // ----- düzenleyici -----
  function deShow(editor) {
    $("dc-list-wrap").hidden = editor; $("dc-edit-wrap").hidden = !editor;
    window.scrollTo({ top: 0 });
  }

  function deFill() {
    const d = dc.doc, ro = !dcEditable(), quote = dc.type === "quote";
    $("de-title").textContent = d ? d.no : "Yeni " + dcLabel().toLowerCase();
    $("de-sub").textContent = d ? ((DC_STATUS[dc.type][d.status] || [d.status])[0]) + (d.invoice_no ? " · fatura " + d.invoice_no : "") + (d.from_id ? " · tekliften hazırlandı" : "") : "";
    $("de-date").value = dc.date; $("de-valid").value = dc.valid || ""; $("de-note").value = dc.note || "";
    segSet("de-cur", dc.currency);
    for (const id of ["de-date", "de-valid", "de-note", "de-stock-q", "de-customer-q", "de-save"]) $(id).disabled = ro;
    for (const b of document.querySelectorAll("#de-cur button")) b.disabled = ro;
    $("de-save").hidden = ro;
    $("de-print").hidden = !d; $("de-pdf").hidden = !d;
    $("de-toorder").hidden = !(d && quote && DC_EDITABLE.quote.includes(d.status));
    $("de-invoice").hidden = !(d && DC_EDITABLE[dc.type].includes(d.status));
    $("de-despatch").hidden = !d;
    const st = $("de-state"), sel = $("de-status-select");
    st.hidden = !(d && DC_SETTABLE[dc.type].includes(d.status));
    if (!st.hidden) { sel.replaceChildren(...DC_SETTABLE[dc.type].map((k) => el("option", { value: k, text: DC_STATUS[dc.type][k][0] }))); sel.value = d.status; }
    deRenderCustomer(); deRenderLines();
  }

  function deRenderCustomer() {
    const box = clear($("de-customer")), ro = !dcEditable();
    $("de-customer-q").hidden = !!dc.customer; clear($("de-customer-results"));
    if (!dc.customer) return;
    box.append(badge(dc.customer.name + " · " + dc.customer.code, "badge-info", "user"),
      ro ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Değiştir", onclick: () => { dc.customer = null; dc.dirty = true; deRenderCustomer(); $("de-customer-q").focus(); } }));
  }

  function deRenderLines() {
    const box = clear($("de-lines")), ro = !dcEditable();
    if (!dc.lines.length) { box.append(el("div", { class: "list-empty", text: "Henüz ürün eklenmedi." })); deRenderTotals(); return; }
    const rates = (state.me && state.me.vat_rates) || [0, 1, 10, 20];
    const cur = dc.currency === "USD" ? "$" : "₺";
    box.append(...dc.lines.map((l, i) => {
      const total = el("strong", { class: "num dc-line-total" });
      const upd = () => { const t = dcTotals([l]); total.textContent = money.format(t.gross) + " " + cur; deRenderTotals(); };
      const num_ = (val, onv, ph, w) => { const inp = el("input", { class: "dc-num", inputmode: "decimal", value: val === null || val === undefined ? "" : String(val).replace(".", ","), placeholder: ph, disabled: ro });
        inp.addEventListener("input", () => { onv(parseTr(inp.value)); dc.dirty = true; upd(); }); return inp; };
      const vat = el("select", { "aria-label": "KDV", disabled: ro }, rates.map((r) => el("option", { value: String(r), text: "%" + r })));
      vat.value = String(l.vat_rate); vat.addEventListener("change", () => { l.vat_rate = Number(vat.value); dc.dirty = true; upd(); });
      const disc = num_(l.discount > 0 ? l.discount : null, (v) => { l.discount = v; }, "0"); disc.classList.add("dc-disc"); disc.setAttribute("aria-label", "İskonto yüzdesi");
      const incl = el("select", { "aria-label": "Fiyat türü", disabled: ro }, el("option", { value: "0", text: "KDV hariç" }), el("option", { value: "1", text: "KDV dahil" }));
      incl.value = l.includesVat ? "1" : "0"; incl.addEventListener("change", () => { l.includesVat = incl.value === "1"; dc.dirty = true; upd(); });
      upd();
      return el("div", { class: "dc-line" },
        el("div", { class: "dc-line-main" }, el("strong", { text: l.description || l.name }), el("small", { class: "muted", text: [l.stock_code, l.barcode ? "Barkod " + l.barcode : null, l.unit].filter(Boolean).join(" · ") + (l.hint ? " · " + l.hint : "") })),
        el("div", { class: "dc-line-fields" },
          el("label", {}, el("span", { class: "lbl", text: "Adet" }), num_(l.quantity, (v) => { l.quantity = v; }, "1")),
          el("label", {}, el("span", { class: "lbl", text: "Birim fiyat (" + cur + ")" }), num_(l.price, (v) => { l.price = v; }, "0,00")),
          el("label", {}, el("span", { class: "lbl", text: "Fiyat" }), incl),
          el("label", {}, el("span", { class: "lbl", text: "KDV" }), vat),
          el("label", {}, el("span", { class: "lbl", text: "İskonto %" }), disc),
          el("div", { class: "dc-line-sum" }, el("span", { class: "lbl", text: "Tutar (KDV dahil)" }), total),
          ro ? null : el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Satırı kaldır", onclick: () => { dc.lines.splice(i, 1); dc.dirty = true; deRenderLines(); } }, icon("x"))));
    }));
    deRenderTotals();
  }

  function deRenderTotals() {
    const t = dcTotals(dc.lines), cur = dc.currency === "USD" ? "USD" : "TRY", box = clear($("de-totals"));
    if (!dc.lines.length) return;
    const disc = t.disc > 0;
    box.append(el("div", {}, el("span", { class: "muted", text: disc ? "Ara toplam (KDV hariç, iskonto öncesi)" : "Ara toplam (KDV hariç)" }), el("strong", { class: "num", text: AMT(disc ? t.base : t.excl, cur) })),
      disc ? el("div", { class: "dc-disc-row" }, el("span", { text: "İskonto" }), el("strong", { class: "num", text: "−" + AMT(t.disc, cur) })) : null,
      disc ? el("div", {}, el("span", { class: "muted", text: "KDV hariç toplam" }), el("strong", { class: "num", text: AMT(t.excl, cur) })) : null,
      el("div", {}, el("span", { class: "muted", text: "KDV" }), el("strong", { class: "num", text: AMT(t.vat, cur) })),
      el("div", { class: "dc-grand" }, el("span", { text: "Genel toplam" }), el("strong", { class: "num", text: AMT(t.gross, cur) })),
      el("small", { class: "muted", text: "Tutarlar bilgi amaçlıdır; fatura kesiminde WOLVOX hesabı geçerlidir." }));
  }

  function deNew() {
    dc.id = newClientId(); dc.doc = null; dc.customer = null; dc.lines = []; dc.dirty = false;
    const d = new Date(state.me.today + "T00:00:00"); d.setDate(d.getDate() + 30);
    dc.date = state.me.today; dc.valid = dc.type === "quote" ? d.toISOString().slice(0, 10) : ""; dc.currency = "TRY"; dc.note = "";
    clear($("de-msg")); clear($("de-stock-results")); $("de-stock-q").value = ""; $("de-customer-q").value = "";
    deFill(); deShow(true);
  }

  async function deOpen(id) {
    let r;
    try { r = await api("/documents/" + encodeURIComponent(id)); } catch (e) { dcMsg([e.message], "alert-error"); return; }
    if (r.error_code) { dcMsg(r.errors, "alert-error"); return; }
    const d = r.item;
    dcSetType(d.type === "ORDER" ? "order" : "quote");
    dc.id = d.id; dc.doc = d; dc.dirty = false;
    dc.customer = { code: d.customer_code, name: d.customer_name };
    dc.date = d.date; dc.valid = d.valid_until || ""; dc.currency = d.price_currency; dc.note = d.note || "";
    dc.lines = d.lines.map((l) => ({ stock_code: l.stock_code, name: l.description || "", description: l.description || null, barcode: l.barcode, unit: l.unit,
      quantity: l.quantity, price: l.price, includesVat: l.price_includes_vat, vat_rate: l.vat_rate, discount: l.discount_rate > 0 ? l.discount_rate : null }));
    clear($("de-msg")); clear($("de-stock-results")); $("de-stock-q").value = "";
    deFill(); deShow(true);
    // Ürün adları stok kartından (açıklama boşsa)
    for (const l of dc.lines) if (!l.name) { try { const ss = await api("/stocks?q=" + encodeURIComponent(l.stock_code)); const s = Array.isArray(ss) ? ss.find((x) => x.code === l.stock_code) : null; l.name = s ? s.name : l.stock_code; } catch { l.name = l.stock_code; } }
    deRenderLines();
  }

  function dePayload() {
    return {
      id: dc.id, type: dc.type, customer_code: dc.customer && dc.customer.code, date: $("de-date").value || null, valid_until: $("de-valid").value || null,   // teklif: geçerlilik, sipariş: teslim tarihi
      price_currency: dc.currency, note: $("de-note").value.trim() || null,
      lines: dc.lines.map((l) => ({ stock_code: l.stock_code, description: l.description, quantity: l.quantity, price: l.price, price_includes_vat: !!l.includesVat, vat_rate: l.vat_rate,
        discount_rate: l.discount > 0 ? l.discount : 0 })),
    };
  }

  /** Kaydeder; başarılıysa true. */
  async function deSave(quiet = false) {
    if (dc.busy) return false;
    const problems = [];
    if (!dc.customer) problems.push("Cari seçilmedi.");
    if (!dc.lines.length) problems.push("En az bir ürün ekleyin.");
    dc.lines.forEach((l, i) => {
      if (!(Number(l.quantity) > 0)) problems.push((i + 1) + ". satır: adet girin.");
      if (l.price === null || l.price === undefined || Number.isNaN(l.price) || l.price < 0) problems.push((i + 1) + ". satır: birim fiyat girin.");
      if (l.discount !== null && l.discount !== undefined && (Number.isNaN(l.discount) || l.discount < 0 || l.discount > 100)) problems.push((i + 1) + ". satır: iskonto %0–100 arasında olmalı.");
    });
    if (problems.length) { deMsg(problems, "alert-error"); return false; }
    dc.busy = true; $("de-save").disabled = true;
    let r;
    try { r = await api("/documents", { method: "POST", body: dePayload() }); }
    catch (e) { dc.busy = false; $("de-save").disabled = false; deMsg([e.message], "alert-error"); return false; }
    dc.busy = false; $("de-save").disabled = false;
    if (r.error_code) { deMsg(r.errors, "alert-error"); return false; }
    dc.doc = r.item; dc.dirty = false;
    deFill();
    if (!quiet) deMsg([dc.doc.no + " kaydedildi."], "alert-ok");
    return true;
  }

  const deCustomerSearch = debounce(async (q) => {
    const box = clear($("de-customer-results"));
    if (q.trim().length < 2) return;
    let list;
    try { list = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { box.append(empty(e.message)); return; }
    if (!Array.isArray(list) || !list.length) { box.append(empty("Eşleşen cari bulunamadı.")); return; }
    box.append(...[suggestHint(list), ...list.map((c) => el("button", { class: "result", type: "button",
      onclick: () => { dc.customer = { code: c.code, name: c.name }; dc.dirty = true; $("de-customer-q").value = ""; deRenderCustomer(); $("de-stock-q").focus(); } },
      el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.tax_number || c.tc_number, c.city].filter(Boolean).join(" · ") }))))].filter(Boolean));
  }, 250);

  async function deAddStock(s) {
    clear($("de-stock-results")); $("de-stock-q").value = "";
    const existing = dc.lines.find((l) => l.stock_code === s.code);
    if (existing) { existing.quantity = (Number(existing.quantity) || 0) + 1; dc.dirty = true; deRenderLines(); return; }
    const line = { stock_code: s.code, name: s.name, description: null, barcode: s.barcode, unit: s.unit, quantity: 1, price: null, includesVat: false,
      vat_rate: s.vat_rate !== null && s.vat_rate !== undefined ? Number(s.vat_rate) : 20, discount: null, hint: null };
    dc.lines.push(line); dc.dirty = true; deRenderLines();
    // Satış fiyatı 1 (WOLVOX, KDV hariç) belge para birimindeyse otomatik gelir; değilse elle girilir
    try {
      const r = await api("/documents/price?type=" + dc.type + "&code=" + encodeURIComponent(s.code));   // Fiyat Gör modülünden bağımsız uç (o modül pasifken de çalışır)
      const it = r && r.item;
      if (it && it.price_excl !== null && it.price_excl !== undefined) {
        const want = dc.currency === "USD" ? "USD" : "TRY";
        if ((it.currency || "TRY") === want) line.price = it.price_excl; else line.hint = "satış fiyatı " + (it.currency === "USD" ? "$" : "₺") + " cinsinden; fiyatı girin";
      } else line.hint = "satış fiyatı yok; fiyatı girin";
    } catch { line.hint = "fiyat okunamadı; fiyatı girin"; }
    deRenderLines();
  }

  async function deStockSearch(q, enter) {
    const box = clear($("de-stock-results"));
    if (q.trim().length < 2 && !enter) return;
    let list;
    try { list = await api("/stocks?q=" + encodeURIComponent(q)); } catch (e) { box.append(empty(e.message)); return; }
    if (!Array.isArray(list) || !list.length) { box.append(empty("Eşleşen stok bulunamadı.")); return; }
    const exact = list.filter((s) => !s.suggested && (s.barcode === q.trim() || s.code === q.trim()));
    if (enter && (exact.length === 1 || list.length === 1)) { deAddStock(exact[0] || list[0]); return; }
    box.append(...[suggestHint(list), ...list.map((s) => el("button", { class: "result", type: "button", onclick: () => deAddStock(s) },
      el("div", { class: "result-main" }, el("strong", { text: s.name }), el("small", { text: [s.code, s.barcode ? "Barkod " + s.barcode : null, s.unit, s.vat_rate !== null && s.vat_rate !== undefined ? "KDV %" + s.vat_rate : null].filter(Boolean).join(" · ") }))))].filter(Boolean));
  }
  const deStockSearchSoon = debounce((q) => deStockSearch(q, false), 250);

  async function deStatus() {
    if (!dc.doc || dc.busy) return;
    const target = $("de-status-select").value;
    if (target === dc.doc.status) return;
    dc.busy = true;
    let r;
    try { r = await api("/documents/" + dc.doc.id + "/status", { method: "POST", body: { status: target } }); } catch (e) { dc.busy = false; deMsg([e.message], "alert-error"); deFill(); return; }
    dc.busy = false;
    if (r.error_code) { deMsg(r.errors, "alert-error"); deFill(); return; }
    dc.doc = r.item; deFill(); deMsg(["Durum güncellendi: " + DC_STATUS[dc.type][dc.doc.status][0] + "."], "alert-ok");
  }

  async function deToOrder() {
    if (dc.busy || !dc.doc) return;
    if (dc.dirty && !(await deSave(true))) return;
    dc.busy = true;
    let r;
    try { r = await api("/documents/" + dc.doc.id + "/to-order", { method: "POST", body: {} }); } catch (e) { dc.busy = false; deMsg([e.message], "alert-error"); return; }
    dc.busy = false;
    if (r.error_code) { deMsg(r.errors, "alert-error"); return; }
    dc.pendingOpen = r.item.id; dc.pendingMsg = r.item.no + " siparişi oluşturuldu (" + r.quote.no + " tekliften).";
    location.hash = "#siparisler";   // route() siparişi açar
  }

  /** Belgeyi (teklif / sipariş) fatura sihirbazına aktarır (Periyodik "Fatura hazırla" ile aynı yol). Hata metni errFn ile bildirilir; başarılıysa true. */
  async function invoiceDocument(d, errFn) {
    try {
      const cs = await api("/customers?q=" + encodeURIComponent(d.customer_code));
      const customer = Array.isArray(cs) ? cs.find((c) => c.code === d.customer_code) : null;
      if (!customer) { errFn(["Cari WOLVOX'ta bulunamadı ya da pasif: " + d.customer_code]); return false; }
      const stocks = {};
      for (const code of new Set(d.lines.map((l) => l.stock_code))) {
        const ss = await api("/stocks?q=" + encodeURIComponent(code));
        const s = Array.isArray(ss) ? ss.find((x) => x.code === code) : null;
        if (!s) { errFn(["Stok WOLVOX'ta bulunamadı ya da pasif: " + code + ". Belgeden ürünü değiştirin."]); return false; }
        stocks[code] = s;
      }
      reset();   // yeni sihirbaz oturumu (yeni client_id)
      state.customer = customer; state.docCurrency = null;
      // Fatura sihirbazında satır iskontosu yok: belgedeki iskonto birim fiyata yansıtılır (4 hane); kullanıcı 4. adımda toplamı kontrol eder
      state.lines = d.lines.map((l) => newLine(stocks[l.stock_code], { quantity: l.quantity, price: l.discount_rate > 0 ? round(l.price * (1 - l.discount_rate / 100), 4) : l.price,
        includesVat: l.price_includes_vat, vatRate: l.vat_rate, description: l.description || null }));
      state.priceCurrency = d.price_currency === "USD" ? "USD" : "TRY";
      state.note = dcLabel(d.type === "ORDER" ? "order" : "quote") + " " + d.no; $("inv-note").value = state.note;
      state.sourceDoc = { id: d.id, no: d.no, type: d.type === "ORDER" ? "order" : "quote", discounted: d.lines.some((l) => l.discount_rate > 0) };
      if (tracksUsd() || usesUsd()) await ensureRate();
      state.preview = null;
      state.step = stepError(2) ? 2 : 4;
      renderAll();
      location.hash = "";
      if (state.step === 4) loadPreview();
      return true;
    } catch (e) {
      errFn([e.message]);
      return false;
    }
  }

  /** Siparişten / tekliften irsaliye: belge kaydedilir, irsaliye formu cari ve satırlarla açılır. */
  async function deDespatch(btn) {
    if (dc.busy || !dc.doc) return;
    if (dc.dirty && !(await deSave(true))) return;
    btn.disabled = true;
    try { await window.__kfDespatch?.fromDocument({ ...dc.doc, lines: dc.doc.lines.map((l, i) => ({ ...l, name: dc.lines[i]?.name })) }); } finally { btn.disabled = false; }
  }

  async function deInvoice(btn) {
    if (dc.busy || !dc.doc) return;
    if (dc.dirty && !(await deSave(true))) return;
    btn.disabled = true;
    try { await invoiceDocument(dc.doc, (m) => deMsg(m, "alert-error")); } finally { btn.disabled = false; }
  }

  // ----- yazdır / PDF -----
  // Çıktı SUNUCUDA tek şablondan (DocumentPrintTemplate) PDF olarak üretilir; "Yazdır" ve "PDF İndir" AYNI dosyayı kullanır (görünüm birebir aynı, logo ve yazı tipi gömülü,
  // şirketin kendi bilgileri). Yazdır: PDF gizli çerçevede açılıp tarayıcının yazdırma penceresi / önizlemesi çağrılır; tarayıcı bunu desteklemezse önizleme penceresi açılır.
  const DOC_PDF_FAIL = "PDF oluşturulamadı. Lütfen tekrar deneyin; sorun sürerse yöneticinize bildirin.";
  const dcListErr = (list) => { dcMsg(list, "alert-error"); window.scrollTo({ top: 0, behavior: "smooth" }); };

  async function fetchDocPdf(id) {
    let r;
    try { r = await fetch(apiUrl("/documents/" + encodeURIComponent(id) + "/pdf"), { credentials: "same-origin", headers: withCompany({}) }); }
    catch { throw new Error("Sunucuya ulaşılamadı; bağlantınızı kontrol edip tekrar deneyin."); }
    if (r.status === 401) { location.replace(CFG.login); throw new Error("Oturum kapandı."); }
    if (r.status === 429) throw new Error("Çok fazla istek; biraz bekleyin.");
    if (!r.ok || !(r.headers.get("content-type") || "").includes("pdf")) {
      const j = await r.json().catch(() => ({}));
      if (r.status === 423 && j.error_code === "MODULE_INACTIVE") noteModuleInactive(j.module);
      throw new Error((j.errors && j.errors[0]) || (r.status === 404 ? "Teklif / sipariş bulunamadı (silinmiş olabilir). Listeyi yenileyip tekrar deneyin." : DOC_PDF_FAIL));
    }
    const m = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(r.headers.get("content-disposition") || "");
    let name = "belge.pdf";
    if (m) { try { name = decodeURIComponent(m[1]); } catch { name = m[1]; } }
    return { blob: new Blob([await r.arrayBuffer()], { type: "application/pdf" }), name };
  }

  /** PDF'i gizli çerçevede yazdırır (tarayıcının yazdırma penceresi / önizlemesi açılır). Açılamazsa false: çağıran önizleme penceresine düşer. */
  function printPdfBlob(blob) {
    return new Promise((resolve) => {
      const url = URL.createObjectURL(blob);
      const frame = el("iframe", { class: "print-frame", title: "Yazdırılacak belge", "aria-hidden": "true", tabindex: "-1" });
      let settled = false;
      const cleanup = () => { frame.remove(); URL.revokeObjectURL(url); };
      const giveUp = () => { if (settled) return; settled = true; cleanup(); resolve(false); };
      const timer = setTimeout(giveUp, 10000);   // çerçeve hiç yüklenmedi
      frame.addEventListener("load", () => {
        if (settled) return;
        setTimeout(() => {   // PDF görüntüleyicisi sayfaları çizsin
          if (settled) return;
          try { frame.contentWindow.focus(); frame.contentWindow.print(); } catch { giveUp(); return; }
          settled = true; clearTimeout(timer); resolve(true);
          setTimeout(cleanup, 5 * 60 * 1000);
        }, 400);
      });
      document.body.append(frame);
      frame.src = url;
    });
  }

  /** Teklif / sipariş çıktısı. mode: "print" (yazdırma penceresi) | "download" (PDF indir). errFn(list): hatanın gösterileceği yer. Basılan düğme beklerken kilitlenir. */
  async function docOutput(id, mode, btn, errFn) {
    const text = btn.querySelector("span"), old = text ? text.textContent : "";
    btn.disabled = true; btn.classList.add("busy"); if (text) text.textContent = "Hazırlanıyor…";
    try {
      const { blob, name } = await fetchDocPdf(id);
      if (mode === "download") saveBlob(blob, name);
      else if (!(await printPdfBlob(blob))) showPdfDialog(blob, name, name, true);   // tarayıcı çerçeveden yazdırmayı desteklemedi → önizleme (Yazdır / İndir)
    } catch (e) { errFn([e.message]); }
    finally { btn.disabled = false; btn.classList.remove("busy"); if (text) text.textContent = old; }
  }

  /** Editördeki düğmeler: PDF kayıtlı belgeden üretilir, bekleyen değişiklik önce kaydedilir (Faturaya aktar / Siparişe çevir ile aynı kural). */
  async function deOutput(mode, btn) {
    if (dc.busy || !dc.doc) return;
    if (dc.dirty && dcEditable() && !(await deSave(true))) return;
    await docOutput(dc.doc.id, mode, btn, (list) => deMsg(list, "alert-error"));
  }

  function initDocuments() {
    $("dc-new").addEventListener("click", deNew);
    $("de-back").addEventListener("click", () => { if (dc.dirty && dcEditable() && !window.__dcLeave) { deMsg(["Kaydedilmemiş değişiklikler var. Kaydedin ya da “Listeye dön”e tekrar basarak vazgeçin."], "alert-warn"); window.__dcLeave = true; return; } window.__dcLeave = false; dc.dirty = false; deShow(false); dcLoadList(); });
    $("dc-q").addEventListener("input", debounce((e) => { dc.q = e.target.value.trim(); dcLoadList(); }, 300));
    $("dc-status").addEventListener("click", (e) => { const b = e.target.closest("button[data-v]"); if (!b) return; dc.status = b.dataset.v; for (const x of $("dc-status").children) x.classList.toggle("active", x === b); dcLoadList(); });
    $("de-form").addEventListener("submit", (e) => { e.preventDefault(); deSave(); });
    $("de-customer-q").addEventListener("input", (e) => deCustomerSearch(e.target.value));
    $("de-stock-q").addEventListener("input", (e) => deStockSearchSoon(e.target.value));
    $("de-stock-q").addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); deStockSearch(e.target.value, true); } });
    for (const id of ["de-date", "de-valid", "de-note"]) $(id).addEventListener("input", () => { dc.dirty = true; });
    $("de-cur").addEventListener("click", (e) => { const b = e.target.closest("button[data-v]"); if (!b || !dcEditable()) return; dc.currency = b.dataset.v; segSet("de-cur", dc.currency); dc.dirty = true;
      if (dc.lines.length) deMsg(["Para birimi değişti: satır fiyatlarını yeni para biriminde kontrol edin."], "alert-warn"); deRenderLines(); });
    $("de-status-select").addEventListener("change", deStatus);
    $("de-toorder").addEventListener("click", deToOrder);
    $("de-invoice").addEventListener("click", (e) => deInvoice(e.currentTarget));
    $("de-despatch").addEventListener("click", (e) => deDespatch(e.currentTarget));
    $("de-print").addEventListener("click", (e) => deOutput("print", e.currentTarget));
    $("de-pdf").addEventListener("click", (e) => deOutput("download", e.currentTarget));
  }
  initDocuments();

  // ---------- Üretim ----------
  // Müşteri talebi → teknik inceleme → maliyet + teklif (Teklifler) → sipariş + iş emri → malzeme / satın alma / kabul → üretim → kalite → sevkiyat onayı → sevkiyat →
  // fatura (mevcut fatura sihirbazı) / tahsilat bağlantısı → kapanış. Tüm durum geçişleri ve yetkiler SUNUCUDA denetlenir; ekran yalnızca sunucunun söylediği sonraki işlemi / engeli gösterir.
  // Veriler Kolay Fatura deposunda (WOLVOX'a yazılmaz); WOLVOX stoğu yalnızca okunur.
  const PD_REQ = { NEW: ["Yeni", ""], REVIEWED: ["İnceleme uygun", "badge-info"], NOT_FEASIBLE: ["Uygun değil", "badge-warn"], COSTED: ["Maliyet girildi", "badge-info"], QUOTED: ["Teklif hazır", "badge-info"],
    ACCEPTED: ["Teklif kabul", "badge-ok"], REJECTED: ["Teklif reddedildi", "badge-warn"], IN_WORK: ["İş emri açık", "badge-ok"], CANCELLED: ["İptal", ""] };
  const PD_WO = { OPEN: ["Açık (planlama)", "badge-info"], IN_PRODUCTION: ["Üretimde", "badge-ok"], PRODUCED: ["Üretildi", "badge-ok"], CLOSED: ["Kapalı", ""], CANCELLED: ["İptal", ""] };
  const PD_ACTION = { CREATED: "Oluşturuldu", UPDATED: "Güncellendi", REVIEW: "Teknik inceleme", COST: "Maliyet", QUOTE_ATTACHED: "Teklif hazırlandı", QUOTE_ACCEPTED: "Teklif kabul", QUOTE_REJECTED: "Teklif reddedildi",
    WORK_ORDER_OPENED: "İş emri açıldı", CANCELLED: "İptal", PLANNED: "Plan", STARTED: "Üretime geçti", PURCHASE: "Satın alma", RECEIPT: "Malzeme kabulü", PRODUCED: "Üretim tamamlandı",
    QUALITY_FINAL: "Final kalite", QUALITY_INTERMEDIATE: "Ara kalite", SHIP_APPROVED: "Sevkiyat onayı", SHIPPED: "Sevkiyat", COLLECTION_LINKED: "Tahsilat bağlandı", CLOSED: "Kapatıldı" };
  const pd = { tab: "shop", status: "", q: "", seq: 0, kind: null, id: null, data: null, cid: {}, depots: null };
  const pdMsg = (list, cls) => alerts(clear($("pd-msg")), list, cls);
  const pdDMsg = (list, cls) => { const b = clear($("pd-d-msg")); alerts(b, list, cls); if (list && list.length) window.scrollTo({ top: 0, behavior: "smooth" }); };
  const pdCid = (key) => (pd.cid[key] ||= newClientId());   // aynı form tekrar gönderilirse aynı kimlik (sunucu çoğaltmaz); başarıdan sonra yenilenir
  const pdQ = (n) => (n === null || n === undefined ? "—" : num.format(n));
  const pdWho = (u) => (u ? ctWho(u) : "");

  function pdSetTab(tab) {
    pd.tab = "shop";   // Üretim doğrudan Atölye (eski talep / satış iş emri sekmeleri kaldırıldı; veriler silinmez)
    segSet("pd-tabs", pd.tab);
    $("pd-new").hidden = pd.tab === "shop";
    if (pd.tab === "shop") { shopSegs(); return; }
    const map = pd.tab === "orders" ? PD_WO : PD_REQ;
    const seg = clear($("pd-status"));
    if (!(pd.status in map)) pd.status = "";
    for (const [v, t] of [["", "Tümü"], ...Object.entries(map).map(([k, x]) => [k, x[0]])]) seg.append(el("button", { type: "button", "data-v": v, class: v === pd.status ? "active" : "", text: t }));
  }

  async function pdLoadList() {
    if (pd.tab === "shop") return shopLoad();
    const seq = ++pd.seq, list = clear($("pd-list"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Okunuyor…"));
    let r;
    try { r = await api("/production/" + (pd.tab === "orders" ? "work-orders" : "requests") + "?status=" + encodeURIComponent(pd.status) + "&q=" + encodeURIComponent(pd.q)); }
    catch (e) { if (seq === pd.seq) { clear(list); pdMsg([e.message], "alert-error"); } return; }
    if (seq !== pd.seq) return;
    clear(list);
    if (r.error_code) { pdMsg(r.errors, "alert-error"); return; }
    if (!r.items.length) { list.append(el("div", { class: "list-empty", text: pd.q || pd.status ? "Eşleşen kayıt yok." : pd.tab === "orders" ? "Henüz iş emri yok. Kabul edilen tekliften iş emri açılır." : "Henüz talep yok. “Yeni talep” ile başlayın." })); return; }
    list.append(el("div", { class: "ct-sessions" }, r.items.map((x) => {
      const isWo = pd.tab === "orders", [st, cls] = (isWo ? PD_WO : PD_REQ)[x.status] || [x.status, ""];
      return el("div", { class: "ct-sess" + (["CLOSED", "CANCELLED", "REJECTED", "NOT_FEASIBLE"].includes(x.status) ? " closed" : "") },
        el("div", { class: "ct-sess-main" }, el("strong", { text: x.no + " · " + x.customer_name }),
          el("small", { class: "muted", text: [x.product_name, pdQ(x.quantity) + (x.unit ? " " + x.unit : ""), isWo ? "üretilen " + pdQ(x.produced) + " · sevk " + pdQ(x.shipped) : x.quote_no ? "teklif " + x.quote_no : null, ctWhen(x.updated_at)].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, badge(st, cls), el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Aç", onclick: () => (isWo ? pdOpenOrder(x.id) : pdOpenRequest(x.id)) })));
    })));
  }

  // ===== Atölye (Üretim → "Atölye" sekmesi): iş emri · operasyon rotası · barkodlu saha girişi · barkodlu PDF · Excel içe aktarma (WOLVOX'a yazmaz) =====
  const SHOP_ST = { draft: ["Taslak", "badge-muted"], approved: ["Onaylı", "badge-info"], in_progress: ["Üretimde", "badge-warn"], completed: ["Tamamlandı", "badge-ok"], on_hold: ["Beklemede", "badge-warn"], cancelled: ["İptal", "badge-muted"] };
  const SHOP_OP = { pending: ["Bekliyor", "badge-muted"], in_progress: ["Devam ediyor", "badge-warn"], paused: ["Duraklatıldı", "badge-info"], completed: ["Tamamlandı", "badge-ok"] };
  const shop = { state: "", seq: 0, setup: null, order: null, cid: {} };
  const shopCid = (k) => (shop.cid[k] ||= newClientId());
  const shopMsg = (list, cls) => (!$("pd-detail-wrap").hidden ? pdDMsg(list, cls) : pdMsg(list, cls));
  const shopQ = (n) => (n === null || n === undefined ? "—" : num.format(n));

  async function shopPost(path, body, cidKey) {
    let r;
    try { r = await api("/production/shop/" + path, { method: "POST", body: body || {} }); } catch (e) { shopMsg([e.message], "alert-error"); return null; }
    if (r.error_code) { shopMsg(r.errors, r.error_code === "NOT_AUTHORIZED" ? "alert-warn" : "alert-error"); return null; }
    if (cidKey) delete shop.cid[cidKey];
    return r;
  }

  async function shopLoad() {
    const seq = ++shop.seq, list = clear($("pd-list")); clear($("pd-msg"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Okunuyor…"));
    let r;
    try { [r, shop.setup] = await Promise.all([api("/production/shop/orders?state=" + encodeURIComponent(shop.state) + "&q=" + encodeURIComponent(pd.q)), api("/production/shop/setup")]); }
    catch (e) { if (seq === shop.seq) { clear(list); pdMsg([e.message], "alert-error"); } return; }
    if (seq !== shop.seq) return;
    clear(list);
    if (r.error_code) { pdMsg(r.errors, "alert-error"); return; }
    const bar = el("div", { class: "shop-bar" },
      el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Yeni", onclick: () => shopForm() }),
      el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Excel'den içe aktar", onclick: shopImport }),
      el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Tanımlar (iş merkezi / operasyon)", onclick: shopDefs }));
    const scan = el("input", { placeholder: "Barkod okutun ya da yazın (UE-2026-0001 / UE-2026-0001/20) ve Enter", "aria-label": "Barkod", autocomplete: "off" });
    scan.addEventListener("keydown", async (e) => {
      if (e.key !== "Enter" || !scan.value.trim()) return;
      let x; try { x = await api("/production/shop/resolve?code=" + encodeURIComponent(scan.value.trim())); } catch (er) { pdMsg([er.message], "alert-error"); return; }
      scan.value = "";
      if (x.error_code) { pdMsg(x.errors, "alert-error"); return; }
      shopOpen(x.order_id, x.op_id);
    });
    list.append(bar, el("label", {}, el("span", { class: "lbl", text: "Barkod terminali" }), scan));
    if (r.late) list.append(el("div", { class: "alert alert-warn" }, el("div", {}, r.late + " iş emrinin termini geçti.")));
    if (!r.items.length) { list.append(el("div", { class: "list-empty", text: pd.q || shop.state ? "Eşleşen iş emri yok." : "Henüz atölye iş emri yok. 'Yeni atölye iş emri' ya da Excel içe aktarma ile başlayın." })); return; }
    const th = (t, cls) => el("th", { class: cls || "", text: t });
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table" },
      el("thead", {}, el("tr", {}, th("Referans"), th("Termin"), th("Ürün / iş tanımı"), th("Müşteri"), th("Sipariş / resim"), th("Hedef", "num"), th("Kabul", "num"), th("Kalan", "num"), th("Durum"), th(""))),
      el("tbody", {}, r.items.map((x) => {
        const [st, cls] = SHOP_ST[x.state] || [x.state, ""], t = x.totals;
        return el("tr", { class: x.late ? "row-late" : "" },
          el("td", {}, el("button", { class: "linklike", type: "button", text: x.no, onclick: () => shopOpen(x.id) })),
          el("td", { class: x.late ? "text-danger" : "", text: x.due_date ? x.due_date.split("-").reverse().join(".") : "—" }),
          el("td", { text: x.product_name }), el("td", { text: x.customer_name || "—" }), el("td", { text: [x.sales_order_no, x.drawing].filter(Boolean).join(" · ") || "—" }),
          el("td", { class: "num", text: shopQ(t.target) + (x.unit ? " " + x.unit : "") }), el("td", { class: "num", text: shopQ(t.accepted) }), el("td", { class: "num", text: shopQ(t.remaining) }),
          el("td", {}, badge(st, cls), x.imported ? badge("Excel", "badge-muted") : null),
          el("td", {}, el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Aç", onclick: () => shopOpen(x.id) })));
      })))));
  }

  function shopSegs() {
    const seg = clear($("pd-status"));
    for (const [v, t] of [["", "Tümü"], ...Object.entries(SHOP_ST).map(([k, x]) => [k, x[0]])]) seg.append(el("button", { type: "button", "data-v": v, class: v === shop.state ? "active" : "", text: t }));
  }

  function shopSelect(options, value, placeholder) {
    const s = el("select", {}, el("option", { value: "", text: placeholder }), options.map(([v, t]) => el("option", { value: v, text: t })));
    s.value = value || ""; return s;
  }

  /** Rota düzenleyici (yeni emir formu ve taslak emir detayı ortak): operasyon + iş merkezi + plan süre satırları. */
  function shopOpsEditor(setup, initial) {
    const types = (setup.op_types || []).map((t) => [t, t]), wcs = (setup.work_centers || []).filter((w) => w.active).map((w) => [w.id, w.code + " · " + w.name]);
    const rows = [], box = el("div", {});
    const add = (v) => {
      const o = { type: shopSelect(types, v && v.op_type, "Operasyon seçin"), wc: shopSelect(wcs, v && v.work_center_id, "İş merkezi (isteğe bağlı)"), min: el("input", { inputmode: "numeric", placeholder: "Plan süre (dk)", value: v && v.planned_minutes ? String(v.planned_minutes) : "" }) };
      rows.push(o);
      box.append(el("div", { class: "shop-bar shop-op" }, el("strong", { text: String(rows.length * 10) }), o.type, o.wc, o.min));
    };
    if (!types.length) box.append(el("div", { class: "alert alert-warn" }, el("div", {}, "Operasyon tipi tanımlı değil. 'Tanımlar' bölümünden (yetkili) varsayılan operasyonları yükleyin.")));
    else if (initial && initial.length) initial.forEach(add); else { add(); add(); }
    return { box, add, canAdd: types.length > 0, get: () => rows.filter((o) => o.type.value).map((o) => ({ op_type: o.type.value, work_center_id: o.wc.value, planned_minutes: o.min.value ? Number(o.min.value) : null })) };
  }

  /** Yeni iş emri formu (taslak + rota). Aynı form tekrar gönderilirse aynı istemci kimliği: sunucu çoğaltmaz. */
  async function shopForm() {
    if (!shop.setup) shop.setup = await api("/production/shop/setup");
    clear($("pd-d-msg"));
    pdShow(true); clear($("pd-d-body")); $("pd-d-title").textContent = "Yeni atölye iş emri"; $("pd-d-sub").textContent = "Taslak oluşur; rota onaylandıktan sonra saha işlemleri başlar.";
    const f = {
      customer: el("input", { maxlength: 150, autocomplete: "off" }), product: el("input", { maxlength: 200 }), code: el("input", { maxlength: 40 }), drawing: el("input", { maxlength: 80 }), rev: el("input", { maxlength: 20 }),
      so: el("input", { maxlength: 40 }), qty: el("input", { inputmode: "decimal" }), unit: el("input", { value: "ADET", maxlength: 10 }), od: el("input", { type: "date" }), dd: el("input", { type: "date" }),
      parent: el("input", { maxlength: 40 }), note: el("textarea", { rows: 2, maxlength: 1000 }),
    };
    const ed = shopOpsEditor(shop.setup);
    const save = el("button", { class: "btn btn-primary", type: "button", text: "Taslağı kaydet" });
    save.addEventListener("click", async () => {
      const body = { client_id: shopCid("new"), customer_name: f.customer.value, product_name: f.product.value, product_code: f.code.value, drawing: f.drawing.value, drawing_rev: f.rev.value, sales_order_no: f.so.value,
        target_qty: Number(String(f.qty.value).replace(",", ".")) || 0, unit: f.unit.value, order_date: f.od.value, due_date: f.dd.value, parent_no: f.parent.value, note: f.note.value,
        ops: ed.get() };
      save.disabled = true; const r = await shopPost("orders", body, "new"); save.disabled = false;
      if (r) shopOpen(r.id);
    });
    $("pd-d-body").append(el("section", { class: "card pd-card" }, el("div", { class: "form-grid" },
      pdIn("Müşteri (serbest metin; cariye otomatik bağlanmaz)", f.customer).wrap, pdIn("Ürün / iş tanımı *", f.product).wrap, pdIn("Ürün kodu", f.code).wrap, pdIn("Teknik resim no", f.drawing).wrap,
      pdIn("Revizyon", f.rev).wrap, pdIn("Müşteri sipariş no", f.so).wrap, pdIn("Hedef miktar *", f.qty).wrap, pdIn("Birim", f.unit).wrap, pdIn("Sipariş tarihi", f.od).wrap, pdIn("Termin", f.dd).wrap,
      pdIn("Üst iş emri / proje no", f.parent).wrap, pdIn("Açıklama", f.note).wrap), el("h3", { text: "Operasyon rotası" }), ed.box,
      el("div", { class: "shop-bar shop-top" }, el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Operasyon ekle", onclick: () => ed.add() }), save)));
  }

  async function shopOpen(id, highlightOp) {
    clear($("pd-d-msg"));
    pdShow(true); const body = clear($("pd-d-body")); body.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Okunuyor…"));
    let r; try { r = await api("/production/shop/orders/" + encodeURIComponent(id)); } catch (e) { clear(body); pdDMsg([e.message], "alert-error"); return; }
    clear(body); if (r.error_code) { pdDMsg(r.errors, "alert-error"); return; }
    const o = r.order, t = o.totals, [st, cls] = SHOP_ST[o.state] || [o.state, ""];
    $("pd-d-title").textContent = o.no + " · " + (o.customer_name || "—"); $("pd-d-sub").textContent = o.product_name;
    const act = (label, action, opts = {}) => el("button", { class: "btn btn-sm " + (opts.cls || "btn-soft"), type: "button", text: label, onclick: async () => {
      const reason = opts.ask ? window.prompt(opts.ask) : undefined; if (opts.ask && !reason) return;
      const x = await pdPost("shop/orders", o.id, action, { reason, version: o.version }); if (x) shopOpen(o.id); } });
    const pdfBtn = el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Barkodlu PDF", onclick: async () => {
      try { const rr = await fetch(apiUrl("/production/shop/orders/" + encodeURIComponent(o.id) + "/pdf"), { credentials: "same-origin", headers: withCompany({}) });
        if (!rr.ok || !(rr.headers.get("content-type") || "").includes("pdf")) throw new Error("PDF oluşturulamadı.");
        const blob = new Blob([await rr.arrayBuffer()], { type: "application/pdf" }), a = el("a", { href: URL.createObjectURL(blob), download: "is-emri-" + o.no + ".pdf" }); document.body.append(a); a.click(); a.remove();
      } catch (e) { pdDMsg([e.message], "alert-error"); } } });
    const head = pdCard("Genel bilgiler", null);
    pdAdd(head.body, badge(st, cls), pdKv([["Müşteri sipariş no", o.sales_order_no], ["Teknik resim", [o.drawing, o.drawing_rev].filter(Boolean).join(" rev. ")], ["Üst iş emri", o.parent_no], ["Termin", o.due_date], ["Hedef", shopQ(t.target) + " " + (o.unit || "")],
      ["Kabul edilmiş sağlam mamul", shopQ(t.accepted)], ["Kalan", shopQ(t.remaining)], ["Fazla üretim", t.over > 0 ? shopQ(t.over) : null], ["Fire (toplam)", shopQ(t.scrap_total)], ["Yeniden işleme", t.rework_total > 0 ? shopQ(t.rework_total) : null],
      ["Fire oranı (fire / işlenen)", t.scrap_rate === null ? null : (t.scrap_rate * 100).toFixed(1) + " %"], ["Açıklama", o.note]]),
      el("div", { class: "shop-bar shop-top" }, pdfBtn,
        r.can_manage && o.state === "draft" ? act("Onayla", "approve", { cls: "btn-primary" }) : null,
        r.can_manage && ["approved", "in_progress"].includes(o.state) ? act("Beklet", "hold", { ask: "Bekletme gerekçesi:" }) : null,
        r.can_manage && o.state === "on_hold" ? act("Devam ettir", "resume") : null,
        r.can_manage && ["draft", "approved", "on_hold"].includes(o.state) ? act("İptal", "cancel", { ask: "İptal gerekçesi:", cls: "btn-danger-solid" }) : null,
        r.can_manage && ["approved", "in_progress"].includes(o.state) ? act("Tamamla", "complete", { ask: t.accepted < t.target ? "Hedefin altında tamamlama gerekçesi:" : "Not (isteğe bağlı):" }) : null),
      !r.can_manage ? el("small", { class: "muted", text: "Onay, bekletme, iptal, tamamlama ve mamul kabulü PRODUCTION_ADMINS listesindeki yetkililere aittir." }) : null);
    const opsCard = pdCard("Operasyonlar", "Barkod: emir numarası + / + sıra. Her olay sunucuda kimlik + zaman damgasıyla kaydedilir; tekrar gönderim çoğaltmaz.");
    const active = ["approved", "in_progress"].includes(o.state);
    pdAdd(opsCard.body, el("div", { class: "ct-sessions" }, r.ops.map((p) => {
      const [pst, pcls] = SHOP_OP[p.state] || [p.state, ""];
      const ev = async (kind, extra = {}) => { const x = await pdPost("shop/orders", o.id, "event", { client_id: shopCid("ev" + p.id + kind + (extra.k || "")), op_id: p.id, kind, ...extra }, null); if (x) { shop.cid = {}; shopOpen(o.id, p.id); } };
      const good = el("input", { inputmode: "decimal", placeholder: "Sağlam", size: 6 }), scrap = el("input", { inputmode: "decimal", placeholder: "Fire", size: 5 }), rw = el("input", { inputmode: "decimal", placeholder: "Y.işl.", size: 5 });
      const n = (i) => Number(String(i.value).replace(",", ".")) || 0;
      return el("div", { class: "ct-sess" + (p.id === highlightOp ? " active" : "") },
        el("div", { class: "ct-sess-main" }, el("strong", { text: p.seq + " · " + p.op_type + (p.work_center_name ? " · " + p.work_center_name : "") }),
          el("small", { class: "muted", text: ["plan " + (p.planned_minutes ?? "—") + " dk", "sağlam " + shopQ(p.good), "fire " + shopQ(p.scrap), p.rework ? "yeniden işleme " + shopQ(p.rework) : null, p.barcode].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end shop-end" }, badge(pst, pcls),
          active && p.state === "pending" ? el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Başlat", onclick: () => ev("START") }) : null,
          active && p.state === "in_progress" ? [good, scrap, rw, el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Miktar gir", onclick: () => {
            const reason = n(scrap) > 0 ? window.prompt("Fire nedeni:") : null; if (n(scrap) > 0 && !reason) return; ev("REPORT", { good: n(good), scrap: n(scrap), rework: n(rw), reason, k: Date.now() }); } }),
            el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Duraklat", onclick: () => { const re = window.prompt("Duruş nedeni:"); if (re) ev("PAUSE", { reason: re, k: Date.now() }); } }),
            el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Tamamla", onclick: () => ev("COMPLETE") })] : null,
          active && p.state === "paused" ? el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Devam", onclick: () => ev("RESUME", { k: Date.now() }) }) : null));
    })), !r.ops.length ? el("div", { class: "list-empty", text: "Operasyon rotası yok." }) : null);
    const accept = r.can_manage && active ? pdCard("Mamul kabulü", "Mamul miktarı operasyon toplamlarından değil, buradaki kabulden gelir; toplam kabul son operasyonun sağlam çıkışını aşamaz.") : null;
    if (accept) {
      const q = el("input", { inputmode: "decimal", placeholder: "Kabul edilen sağlam mamul" });
      accept.body.append(el("div", { class: "shop-bar" }, q, el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Kabul et", onclick: async () => {
        const x = await pdPost("shop/orders", o.id, "accept", { client_id: shopCid("acc" + q.value), qty: Number(String(q.value).replace(",", ".")) || 0 }); if (x) { shop.cid = {}; shopOpen(o.id); } } })));
    }
    const hist = pdCard("Hareketler ve geçmiş", null);
    hist.body.append(pdHistory(r.history.map((h) => ({ action: h.action, from: h.from, to: h.to, by: h.by, at: h.at, reason: h.reason }))),
      el("div", { class: "ct-sessions" }, r.events.slice(0, 30).map((e) => el("div", { class: "ct-sess" }, el("div", { class: "ct-sess-main" },
        el("strong", { text: e.kind + " · op " + e.seq }), el("small", { class: "muted", text: [ctWhen(e.at), pdWho(e.by), e.good ? "sağlam " + shopQ(e.good) : null, e.scrap ? "fire " + shopQ(e.scrap) : null, e.reason].filter(Boolean).join(" · ") }))))));
    let routeCard = null;
    if (o.state === "draft") {
      const sp = shop.setup || (shop.setup = await api("/production/shop/setup"));
      const ed = shopOpsEditor(sp, r.ops);
      routeCard = pdCard("Rota düzenle", "Taslakta operasyonlar eklenir / değiştirilir; onay için en az bir operasyon gerekir (Excel'den gelen emirlerde rota boştur).");
      routeCard.body.append(ed.box, el("div", { class: "shop-bar shop-top" }, ed.canAdd ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Operasyon ekle", onclick: () => ed.add() }) : null,
        el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Rotayı kaydet", onclick: async () => { const x = await pdPost("shop/orders", o.id, "route", { version: o.version, ops: ed.get() }); if (x) shopOpen(o.id); } })));
    }
    pdAdd(body, head.card, routeCard ? routeCard.card : null, opsCard.card, accept ? accept.card : null, hist.card);
  }

  /** Excel içe aktarma: önizleme (yazma yok) → onay. Dosya tarayıcıda okunur; sunucu satırları yeniden çözümler. */
  function shopImport() {
    pdShow(true); const body = clear($("pd-d-body")); $("pd-d-title").textContent = "Excel'den içe aktar"; $("pd-d-sub").textContent = "Önce önizleme: hiçbir kayıt yazılmaz. Belirsiz miktar / cari uydurulmaz; mükerrer iş emri atlanır.";
    const file = el("input", { type: "file", accept: ".xlsx,.xls" }), sheetSel = el("select", {}), out = el("div", {});
    let wb = null;
    const rowsOf = () => wb.sheets[sheetSel.value].rows.map((r) => r.slice(0, 80).map((c) => (c instanceof Date ? Math.round(c.getTime() / 86400000 + 25569) : c)));
    const payload = () => ({ sheet: wb.sheets[sheetSel.value].name, file_name: file.files[0] && file.files[0].name, rows: rowsOf() });
    const preview = async () => {
      clear(out); out.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Çözümleniyor…"));
      let r; try { r = await api("/production/shop/imports/preview", { method: "POST", body: payload() }); } catch (e) { clear(out); alerts(out, [e.message], "alert-error"); return; }
      clear(out); if (r.error_code) { alerts(out, r.errors, "alert-error"); return; }
      if (r.header_row < 0) { alerts(out, r.unmapped_headers, "alert-error"); return; }
      out.append(pdKv([["Başlık satırı", r.header_row], ["Toplam", r.total], ["Geçerli", r.ok], ["Uyarılı (içe alınır)", r.warning], ["İnceleme gerekli (içe alınmaz)", r.review], ["Mükerrer (atlanır)", r.duplicate], ["Hatalı", r.error],
        ["Operasyon sütunları (yalnızca işaret)", (r.unmapped_headers || []).join(", ")]]));
      const ST = { ok: "Geçerli", warning: "Uyarılı", review: "İnceleme", duplicate: "Mükerrer", error: "Hatalı" };
      out.append(el("div", { class: "ct-sessions" }, r.rows.slice(0, 60).map((x) => el("div", { class: "ct-sess" }, el("div", { class: "ct-sess-main" },
        el("strong", { text: x.order_no + " · " + (x.customer || "—") }),
        el("small", { class: "muted", text: [x.description, x.quantity ? shopQ(x.quantity) + " " + (x.unit || "") : "miktar yok", x.parent_suggestion ? "üst iş emri önerisi: " + x.parent_suggestion + " (doğrulayın)" : null, ...x.warnings, ...x.errors].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, badge(ST[x.status] || x.status, x.status === "ok" ? "badge-ok" : x.status === "warning" ? "badge-warn" : x.status === "error" ? "badge-error" : "badge-muted"))))));
      if (r.ok + r.warning > 0) out.append(el("button", { class: "btn btn-primary", type: "button", text: (r.ok + r.warning) + " satırı taslak iş emri olarak içe aktar", onclick: async () => {
        const x = await pdPost("shop/imports", "", "commit", { ...payload(), include_warnings: true }); if (!x) return;
        clear(out); alerts(out, [x.created + " iş emri oluşturuldu, " + x.skipped + " mükerrer atlandı, " + x.not_imported + " satır içe alınmadı (inceleme / hatalı / mükerrer)."], "alert-ok"); } }));
    };
    file.addEventListener("change", async () => {
      clear(out); if (!file.files[0]) return;
      if (file.files[0].size > 8 * 1024 * 1024) { alerts(out, ["Dosya çok büyük (en çok 8 MB)."], "alert-error"); return; }
      try { wb = window.KfXls.read(await file.files[0].arrayBuffer()); } catch (e) { alerts(out, [e.message || "Dosya okunamadı."], "alert-error"); return; }
      clear(sheetSel); wb.sheets.forEach((s, i) => sheetSel.append(el("option", { value: i, text: s.name + " (" + s.rows.length + " satır)" })));
      sheetSel.value = Math.min(1, wb.sheets.length - 1); preview();
    });
    sheetSel.addEventListener("change", () => wb && preview());
    body.append(el("section", { class: "card pd-card" }, pdIn("Excel dosyası (.xlsx / .xls)", file).wrap, pdIn("Sayfa", sheetSel).wrap, out));
  }

  async function shopDefs() {
    clear($("pd-d-msg"));
    const s = shop.setup = await api("/production/shop/setup");
    pdShow(true); const body = clear($("pd-d-body")); $("pd-d-title").textContent = "Atölye tanımları"; $("pd-d-sub").textContent = "İş merkezleri ve operasyon tipleri (değiştirmek yetkili kullanıcıya aittir).";
    const code = el("input", { placeholder: "Kod (ör. CNC-1)", maxlength: 20 }), name = el("input", { placeholder: "Ad", maxlength: 80 });
    const c1 = pdCard("İş merkezleri", null);
    pdAdd(c1.body, el("div", { class: "ct-sessions" }, (s.work_centers || []).map((w) => el("div", { class: "ct-sess" }, el("div", { class: "ct-sess-main" }, el("strong", { text: w.code + " · " + w.name }))))),
      s.can_manage ? el("div", { class: "shop-bar shop-top" }, code, name, el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Ekle", onclick: async () => { const x = await pdPost("shop", "", "work-centers", { code: code.value, name: name.value }); if (x) shopDefs(); } })) : null);
    body.append(c1.card);
    const c2 = pdCard("Operasyon tipleri", (s.op_types || []).join(", ") || "Tanımlı değil.");
    c2.body.append(s.can_manage && (s.op_types || []).length < (s.default_op_types || []).length ? el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Varsayılan operasyonları yükle (" + (s.default_op_types || []).length + ")", onclick: async () => { const x = await pdPost("shop", "", "op-types/defaults", {}); if (x) shopDefs(); } }) : el("small", { class: "muted", text: "Yetkili kullanıcı ekler." }));
    body.append(c2.card);
  }

  // ----- ortak parçalar -----
  /** Yerel append(null) ekrana "null" yazar; koşullu parçalar bu yardımcıyla eklenir (null / false / undefined atlanır). */
  const pdAdd = (parent, ...kids) => { for (const k of kids.flat()) if (k !== null && k !== undefined && k !== false) parent.append(k); return parent; };
  function pdIn(label, input, cls = "") { return { wrap: el("label", { class: cls }, el("span", { class: "lbl", text: label }), input), input }; }
  function pdCard(title, sub) {
    const body = el("div", {});
    const card = el("section", { class: "card pd-card" }, el("div", { class: "card-head" }, el("div", {}, el("h2", { text: title }), sub ? el("p", { text: sub }) : null)), body);
    return { card, body };
  }
  function pdKv(pairs) { return el("dl", { class: "card-summary" }, pairs.filter((p) => p[1] !== null && p[1] !== undefined && p[1] !== "").flatMap(([k, v]) => [el("dt", { text: k }), el("dd", { text: String(v) })])); }
  function pdHistory(list) {
    if (!list || !list.length) return el("div", { class: "list-empty", text: "Kayıt yok." });
    return el("div", { class: "ct-sessions" }, list.map((h) => el("div", { class: "ct-sess" },
      el("div", { class: "ct-sess-main" }, el("strong", { text: (PD_ACTION[h.action] || h.action) + (h.to && h.from !== h.to ? " → " + h.to : "") }), el("small", { class: "muted", text: [ctWhen(h.at), pdWho(h.by), h.reason].filter(Boolean).join(" · ") })))));
  }

  function pdStockPicker(placeholder, onPick) {
    const input = el("input", { placeholder, autocomplete: "off", "aria-label": "Stok ara" }), results = el("div", { class: "results" });
    const run = debounce(async (q) => {
      clear(results);
      if (q.trim().length < 2) return;
      let list; try { list = await api("/stocks?q=" + encodeURIComponent(q)); } catch (e) { results.append(empty(e.message)); return; }
      if (!Array.isArray(list) || !list.length) { results.append(empty("Eşleşen stok bulunamadı.")); return; }
      results.append(...[suggestHint(list), ...list.map((s) => el("button", { class: "result", type: "button", onclick: () => { clear(results); input.value = ""; onPick(s); } },
        el("div", { class: "result-main" }, el("strong", { text: s.name }), el("small", { text: [s.code, s.barcode ? "Barkod " + s.barcode : null, s.unit].filter(Boolean).join(" · ") }))))].filter(Boolean));
    }, 250);
    input.addEventListener("input", (e) => run(e.target.value));
    return el("div", {}, input, results);
  }

  function pdCustomerPicker(current, onPick) {
    const box = el("div", {}), picked = el("div", { class: "rc-picked" }), input = el("input", { placeholder: "Cari adı, kodu ya da VKN ile arayın", autocomplete: "off", "aria-label": "Cari ara" }), results = el("div", { class: "results" });
    const show = (c) => { clear(picked); input.hidden = !!c; if (c) picked.append(badge(c.name + " · " + c.code, "badge-info", "user"), el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Değiştir", onclick: () => { onPick(null); show(null); input.focus(); } })); };
    const run = debounce(async (q) => {
      clear(results);
      if (q.trim().length < 2) return;
      let list; try { list = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { results.append(empty(e.message)); return; }
      if (!Array.isArray(list) || !list.length) { results.append(empty("Eşleşen cari bulunamadı.")); return; }
      results.append(...[suggestHint(list), ...list.map((c) => el("button", { class: "result", type: "button", onclick: () => { clear(results); input.value = ""; const v = { code: c.code, name: c.name }; onPick(v); show(v); } },
        el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.tax_number || c.tc_number, c.city].filter(Boolean).join(" · ") }))))].filter(Boolean));
    }, 250);
    input.addEventListener("input", (e) => run(e.target.value));
    box.append(picked, input, results); show(current);
    return box;
  }

  /** Eylem gönderir; hata ekranda gösterilir ve null döner. Başarıda istemci kimliği yenilenir. */
  async function pdPost(kind, id, action, body, cidKey) {
    let r;
    try { r = await api("/production/" + kind + (id ? "/" + id : "") + "/" + action, { method: "POST", body: body || {} }); }
    catch (e) { pdDMsg([e.message], "alert-error"); return null; }
    if (r.error_code) { pdDMsg(r.errors, r.error_code === "NOT_AUTHORIZED" ? "alert-warn" : "alert-error"); return null; }
    if (cidKey) delete pd.cid[cidKey];
    return r;
  }

  function pdShow(detail) { $("pd-list-wrap").hidden = detail; $("pd-detail-wrap").hidden = !detail; window.scrollTo({ top: 0 }); }

  function pdStageCard(stage, statusBadge, history) {
    const { card, body } = pdCard("Mevcut aşama", null);
    body.append(el("div", { class: "pd-stage" }, statusBadge, el("strong", { text: stage.label })));
    const next = stage.next_action || stage.next;   // iş emrinde sunucu `next_action`, talepte çağıran `next` verir
    if (next) body.append(el("div", { class: "alert alert-info" }, el("div", { text: "Sonraki işlem: " + next })));
    if (stage.blockers && stage.blockers.length) body.append(el("div", { class: "alert alert-warn" }, el("div", {}, el("strong", { text: "Geçişi engelleyen nedenler" }), el("ul", { class: "pd-list" }, stage.blockers.map((b) => el("li", { text: b }))))));
    const det = el("details", {}, el("summary", { text: "Durum geçmişi (" + (history ? history.length : 0) + ")" }), pdHistory(history));
    body.append(det);
    return card;
  }

  // ======================= TALEP =======================
  async function pdOpenRequest(id, quiet) {
    let r;
    try { r = await api("/production/requests/" + encodeURIComponent(id)); } catch (e) { pdMsg([e.message], "alert-error"); return; }
    if (r.error_code) { pdMsg(r.errors, "alert-error"); return; }
    pd.kind = "requests"; pd.id = id; pd.data = r;
    if (!quiet) clear($("pd-d-msg"));
    pdRenderRequest(r); pdShow(true);
  }

  function pdNewRequest() {
    pd.kind = "requests"; pd.id = newClientId(); pd.data = null; clear($("pd-d-msg"));
    pdRenderRequest(null); pdShow(true);
  }

  function pdRenderRequest(d) {
    const body = clear($("pd-d-body")), r = d ? d.item : null;
    const st = d ? d.status : "NEW", editable = !r || (r.quote_id === null && ["NEW", "REVIEWED", "COSTED"].includes(r.status));
    $("pd-d-title").textContent = r ? r.no + " · " + r.customer_name : "Yeni müşteri talebi";
    $("pd-d-sub").textContent = r ? r.product_name + " · " + pdQ(r.quantity) + (r.unit ? " " + r.unit : "") : "Mevcut müşteri ve ürün (stok kartı) kayıtlarıyla ilişkilendirin.";
    if (d) body.append(pdStageCard({ label: (PD_REQ[st] || [st])[0], next: d.next_action, blockers: d.blockers }, badge(...(PD_REQ[st] || [st, ""])), d.history));

    // 1) Talep bilgileri
    const info = pdCard("Talep bilgileri", editable ? "Teklife bağlanana kadar düzenlenebilir." : null);
    const f = { customer: r ? { code: r.customer_code, name: r.customer_name } : null, product: r && r.product_code ? { code: r.product_code, name: r.product_name } : null };
    const qty = el("input", { inputmode: "decimal", value: r ? String(r.quantity).replace(".", ",") : "", placeholder: "0", disabled: !editable });
    const unit = el("input", { maxlength: "20", value: r && r.unit ? r.unit : "", placeholder: "ADET", disabled: !editable });
    const pname = el("input", { maxlength: "250", value: r ? r.product_name : "", placeholder: "Ürün adı (stok kartı seçilirse otomatik gelir)", disabled: !editable });
    const desc = el("textarea", { rows: "3", maxlength: "1000", placeholder: "Müşterinin isteği, teknik detaylar…", disabled: !editable }); desc.value = r && r.description ? r.description : "";
    const prodBox = el("div", {}, el("div", { class: "rc-picked", id: "pd-product-picked" }));
    const refreshProduct = () => { const box = prodBox.firstChild; clear(box); if (f.product) pdAdd(box, badge(f.product.name + " · " + f.product.code, "badge-info", "box"), editable ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Kaldır", onclick: () => { f.product = null; refreshProduct(); } }) : null); };
    if (editable) prodBox.append(pdStockPicker("Mevcut ürün (stok kartı): ad, kod ya da barkod", (s) => { f.product = { code: s.code, name: s.name }; pname.value = s.name; if (!unit.value) unit.value = s.unit || ""; refreshProduct(); }));
    refreshProduct();
    const custBox = editable ? pdCustomerPicker(f.customer, (c) => { f.customer = c; }) : el("div", {}, el("strong", { text: r.customer_name + " · " + r.customer_code }));
    info.body.append(el("div", { class: "form-grid" }, el("div", { class: "span-all field-block" }, el("span", { class: "field-label", text: "Müşteri (cari) *" }), custBox),
      el("div", { class: "span-all field-block" }, el("span", { class: "field-label", text: "Ürün (stok kartı; teklif için gerekir)" }), prodBox),
      pdIn("Ürün adı *", pname, "span2").wrap, pdIn("Miktar *", qty).wrap, pdIn("Birim", unit).wrap, pdIn("Açıklama", desc, "span-all").wrap));
    if (editable) info.body.append(el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", onclick: async () => {
      const res = await pdPost("requests", null, "", { id: pd.id, customer_code: f.customer && f.customer.code, product_code: f.product && f.product.code, product_name: pname.value, quantity: parseTr(qty.value), unit: unit.value, description: desc.value }, null);
      if (res) { await pdOpenRequest(res.item.id, true); pdDMsg([res.item.no + " kaydedildi."], "alert-ok"); }
    } }, icon("check"), el("span", { text: r ? "Kaydet" : "Talebi oluştur" }))));
    body.append(info.card);
    if (!d) return;

    // 2) Teknik inceleme
    const rev = pdCard("Teknik inceleme", r.review_at ? "Kaydedildi: " + ctWhen(r.review_at) + " · " + pdWho(r.review_by) : "Sonuç kaydedilince talep detayında görünür.");
    if (r.review_result) rev.body.append(el("div", { class: "alert " + (r.review_result === "FEASIBLE" ? "alert-ok" : "alert-warn") }, el("div", { text: (r.review_result === "FEASIBLE" ? "Uygun: " : "Uygun değil: ") + (r.review_note || "") })));
    if (["NEW", "REVIEWED", "NOT_FEASIBLE"].includes(r.status) && r.quote_id === null) {
      const res = el("select", { "aria-label": "Sonuç" }, el("option", { value: "1", text: "Uygun (üretilebilir)" }), el("option", { value: "0", text: "Uygun değil" }));
      const note = el("textarea", { rows: "3", maxlength: "1000", placeholder: "Teknik inceleme sonucu ve gerekçesi" });
      rev.body.append(el("div", { class: "form-grid" }, pdIn("Sonuç", res).wrap, pdIn("Not *", note, "span-all").wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "İncelemeyi kaydet", onclick: async () => {
          const x = await pdPost("requests", r.id, "review", { feasible: res.value === "1", note: note.value }); if (x) { pd.data = x; await pdOpenRequest(r.id, true); }
        } })));
    }
    body.append(rev.card);

    // 3) Maliyet ve teklif
    const cq = pdCard("Maliyet ve teklif", "Tahmini maliyet teklif fiyatından AYRI saklanır.");
    if (r.est_cost !== null && r.est_cost !== undefined) cq.body.append(pdKv([["Tahmini maliyet", money.format(r.est_cost) + " ₺"], ["Not", r.est_cost_note], ["Giren", pdWho(r.est_by) + " · " + ctWhen(r.est_at)]]));
    if (["REVIEWED", "COSTED"].includes(r.status) && r.quote_id === null) {
      const cost = el("input", { inputmode: "decimal", placeholder: "0,00", value: r.est_cost !== null && r.est_cost !== undefined ? String(r.est_cost).replace(".", ",") : "" }), cnote = el("input", { maxlength: "1000", placeholder: "Maliyet notu (hammadde, işçilik…)" });
      cq.body.append(el("div", { class: "form-grid" }, pdIn("Tahmini maliyet (₺) *", cost).wrap, pdIn("Not", cnote).wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Maliyeti kaydet", onclick: async () => {
          const x = await pdPost("requests", r.id, "cost", { estimated_cost: parseTr(cost.value), note: cnote.value }); if (x) await pdOpenRequest(r.id, true);
        } })));
    }
    if (r.status === "COSTED" && r.quote_id === null) {
      const price = el("input", { inputmode: "decimal", placeholder: "0,00" }), vat = el("select", { "aria-label": "KDV" }, ((state.me && state.me.vat_rates) || [0, 1, 10, 20]).map((v) => el("option", { value: String(v), text: "%" + v })));
      vat.value = "20";
      const incl = el("select", { "aria-label": "Fiyat türü" }, el("option", { value: "0", text: "KDV hariç" }), el("option", { value: "1", text: "KDV dahil" }));
      const cur = el("select", { "aria-label": "Para birimi" }, el("option", { value: "TRY", text: "₺ TL" }), el("option", { value: "USD", text: "$ USD" }));
      const valid = el("input", { type: "date" });
      cq.body.append(el("h3", { class: "sk-sub", text: "Teklif hazırla" }), el("div", { class: "form-grid" }, pdIn("Birim fiyat *", price).wrap, pdIn("Fiyat türü", incl).wrap, pdIn("KDV", vat).wrap, pdIn("Para birimi", cur).wrap, pdIn("Geçerlilik tarihi", valid).wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Teklifi hazırla", onclick: async () => {
          const x = await pdPost("requests", r.id, "quote", { unit_price: parseTr(price.value), price_includes_vat: incl.value === "1", vat_rate: Number(vat.value), currency: cur.value, valid_until: valid.value || null }); if (x) await pdOpenRequest(r.id, true);
        } })));
    }
    if (d.quote) {
      const q = d.quote;
      cq.body.append(el("h3", { class: "sk-sub", text: "Teklif" }), pdKv([["Teklif", q.no], ["Durum", (DC_STATUS.quote[q.status] || [q.status])[0]], ["Teklif tutarı (KDV hariç)", AMT(q.total_excl, q.price_currency)], ["Teklif tutarı (KDV dahil)", AMT(q.total_gross, q.price_currency)],
        ["Tahmini marj (teklif − maliyet, KDV hariç)", d.margin !== null && d.margin !== undefined ? money.format(d.margin) + " ₺" : null]]),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-ghost", type: "button", text: "Teklifi aç (Teklifler)", onclick: () => { dc.pendingOpen = q.id; location.hash = "#teklifler"; } })));
    }
    body.append(cq.card);

    // 4) Karar ve iş emri
    const dec = pdCard("Karar, sipariş ve iş emri", r.status === "REJECTED" ? "Reddedilen tekliften sipariş ve iş emri açılamaz." : null);
    if (r.status === "REJECTED" && r.reject_reason) dec.body.append(el("div", { class: "alert alert-warn" }, el("div", { text: "Ret gerekçesi: " + r.reject_reason })));
    if (st === "QUOTED") {
      const reason = el("input", { maxlength: "500", placeholder: "Ret gerekçesi (ret için zorunlu)" });
      dec.body.append(el("div", { class: "form-grid" }, pdIn("Gerekçe", reason, "span-all").wrap), el("div", { class: "form-actions" },
        el("button", { class: "btn btn-danger-solid", type: "button", text: "Teklif reddedildi", onclick: async () => { const x = await pdPost("requests", r.id, "decision", { accepted: false, reason: reason.value }); if (x) await pdOpenRequest(r.id, true); } }),
        el("button", { class: "btn btn-success", type: "button", text: "Teklif kabul edildi", onclick: async () => { const x = await pdPost("requests", r.id, "decision", { accepted: true }); if (x) await pdOpenRequest(r.id, true); } })));
    }
    if (st === "ACCEPTED") dec.body.append(el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary btn-lg", type: "button", text: "Siparişi ve iş emrini aç", onclick: async () => {
      const x = await pdPost("requests", r.id, "start-order", {}); if (x && x.item) await pdOpenOrder(x.item.id);
    } })));
    if (d.work_order) dec.body.append(el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "İş emrini aç (" + d.work_order.no + ")", onclick: () => pdOpenOrder(d.work_order.id) })));
    if (dec.body.childNodes.length) body.append(dec.card);
    if (!["IN_WORK", "CANCELLED", "REJECTED", "NOT_FEASIBLE"].includes(st)) {
      const cc = pdCard("Talebi iptal et", "İptal gerekçesi kayda geçer; iptal edilen talepten teklif, sipariş ve iş emri açılamaz."), why = el("input", { maxlength: "500", placeholder: "İptal gerekçesi" });
      cc.body.append(el("div", { class: "form-grid" }, pdIn("Gerekçe", why, "span-all").wrap), el("div", { class: "form-actions" },
        el("button", { class: "btn btn-ghost", type: "button", text: "Talebi iptal et", onclick: async () => { const x = await pdPost("requests", r.id, "cancel", { reason: why.value }); if (x) await pdOpenRequest(r.id, true); } })));
      body.append(cc.card);
    }
  }

  // ======================= İŞ EMRİ =======================
  async function pdOpenOrder(id, quiet) {
    let r;
    try { r = await api("/production/work-orders/" + encodeURIComponent(id)); } catch (e) { pdMsg([e.message], "alert-error"); return; }
    if (r.error_code) { pdMsg(r.errors, "alert-error"); return; }
    pd.kind = "work-orders"; pd.id = id; pd.data = r;
    if (!quiet) clear($("pd-d-msg"));
    if (location.hash !== "#uretim") { pd.pendingOpen = { kind: "work-orders", id }; location.hash = "#uretim"; return; }
    pdRenderOrder(r); pdShow(true);
  }

  async function pdDepots() {
    if (pd.depots) return pd.depots;
    try { const r = await api("/stockcount/depots"); pd.depots = Array.isArray(r.items) ? r.items : []; } catch { pd.depots = []; }
    return pd.depots;
  }

  const pdAfter = async (id, x) => { if (x) { pd.data = x; pdRenderOrder(x); window.scrollTo({ top: 0 }); } };

  function pdRenderOrder(d) {
    const body = clear($("pd-d-body")), w = d.item, auth = !!d.authorized;
    const [stText, stCls] = PD_WO[w.status] || [w.status, ""];
    $("pd-d-title").textContent = w.no + " · " + w.customer_name;
    $("pd-d-sub").textContent = w.product_name + " · " + pdQ(w.quantity) + (w.unit ? " " + w.unit : "");
    body.append(pdStageCard(d.stage, badge(stText, stCls), d.history));

    // Bağlantılar
    const links = pdCard("İlişkili kayıtlar", null);
    const row = el("div", { class: "pd-links" });
    if (d.request) row.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Talep " + d.request.no, onclick: () => pdOpenRequest(d.request.id) }));
    if (d.quote) row.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Teklif " + d.quote.no, onclick: () => { dc.pendingOpen = d.quote.id; location.hash = "#teklifler"; } }));
    if (d.order) row.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sipariş " + d.order.no + (d.order.invoice_no ? " · fatura " + d.order.invoice_no : ""), onclick: () => { dc.pendingOpen = d.order.id; location.hash = "#siparisler"; } }));
    links.body.append(row);
    body.append(links.card);

    // Plan + malzeme listesi
    const plan = pdCard("Plan ve malzeme listesi", w.status === "OPEN" ? "İş emri bazında malzeme listesi (reçete / ürün ağacı yok). Üretime geçmeden düzenlenir." : null);
    const depoSel = el("select", { "aria-label": "Depo", disabled: w.status !== "OPEN" }, el("option", { value: "", text: "— tüm depolar —" }));
    const ps = el("input", { type: "date", value: w.planned_start || "", disabled: w.status !== "OPEN" }), pe = el("input", { type: "date", value: w.planned_end || "", disabled: w.status !== "OPEN" });
    const pnote = el("input", { maxlength: "1000", value: w.note || "", placeholder: "Plan notu", disabled: w.status !== "OPEN" });
    pdDepots().then((names) => { for (const n of names) depoSel.append(el("option", { value: n, text: n })); depoSel.value = w.depo || ""; });
    const mats = d.materials.map((m) => ({ stock_code: m.stock_code, name: m.name, unit: m.unit, required: m.required }));
    const matBox = el("div", {});
    const renderMats = () => {
      clear(matBox);
      if (!mats.length) matBox.append(el("div", { class: "list-empty", text: "Malzeme eklenmedi." }));
      for (const [i, m] of mats.entries()) matBox.append(el("div", { class: "dc-line" }, el("div", { class: "dc-line-main" }, el("strong", { text: m.name }), el("small", { class: "muted", text: m.stock_code + (m.unit ? " · " + m.unit : "") })),
        el("div", { class: "dc-line-fields" }, (() => { const inp = el("input", { class: "dc-num", inputmode: "decimal", value: String(m.required).replace(".", ","), disabled: w.status !== "OPEN", "aria-label": "Gereken miktar" }); inp.addEventListener("input", () => { m.required = parseTr(inp.value); }); return el("label", {}, el("span", { class: "lbl", text: "Gereken" }), inp); })(),
          w.status === "OPEN" ? el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Kaldır", onclick: () => { mats.splice(i, 1); renderMats(); } }, icon("x")) : null)));
    };
    renderMats();
    plan.body.append(el("div", { class: "form-grid" }, pdIn("Üretim deposu (stok kontrolü)", depoSel).wrap, pdIn("Planlanan başlangıç", ps).wrap, pdIn("Planlanan bitiş", pe).wrap, pdIn("Not", pnote).wrap));
    if (w.status === "OPEN") {
      plan.body.append(el("div", { class: "field-block" }, el("span", { class: "field-label", text: "Hammadde / sarf malzeme ekle" }), pdStockPicker("Stok kodu, ad ya da barkod", (s) => { if (!mats.some((m) => m.stock_code === s.code)) mats.push({ stock_code: s.code, name: s.name, unit: s.unit, required: 1 }); renderMats(); })), matBox,
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Planı kaydet", onclick: async () => {
          const x = await pdPost("work-orders", w.id, "plan", { depo: depoSel.value || null, planned_start: ps.value || null, planned_end: pe.value || null, note: pnote.value, materials: mats.map((m) => ({ stock_code: m.stock_code, required: m.required })) }); if (x) { await pdAfter(w.id, x); pdDMsg(["Plan kaydedildi."], "alert-ok"); }
        } })));
    } else plan.body.append(matBox);
    body.append(plan.card);

    // Stok durumu
    if (d.materials.length) {
      const st = pdCard("Malzeme / stok durumu", "Kullanılabilir = WOLVOX bakiyesi + üretim defteri − diğer üretimdeki iş emirlerinin rezervi. Üretime geçişte ve tüketimde sunucu yeniden doğrular.");
      st.body.append(el("div", { class: "pd-table-wrap" }, el("table", { class: "pd-table" },
        el("thead", {}, el("tr", {}, ["Malzeme", "Gereken", "Tüketilen", "Kalan ihtiyaç", "WOLVOX bakiye", "Kullanılabilir", "Eksik", "Siparişte", "Kabul edilen"].map((h) => el("th", { text: h })))),
        el("tbody", {}, d.materials.map((m) => el("tr", { class: m.missing > 0 ? "pd-short" : "" }, el("td", {}, el("strong", { text: m.name }), el("br"), el("small", { class: "muted", text: m.stock_code + (m.unit ? " · " + m.unit : "") })),
          [m.required, m.consumed, m.remaining, m.wolvox_balance, m.available].map((v) => el("td", { class: "r", text: pdQ(v) })),
          el("td", { class: "r" }, m.missing > 0 ? badge(pdQ(m.missing), "badge-warn") : badge("yeterli", "badge-ok")), el("td", { class: "r", text: pdQ(m.on_order) }), el("td", { class: "r", text: pdQ(m.received) })))))));
      if (w.status === "OPEN") st.body.append(el("div", { class: "form-actions" }, el("button", { class: "btn btn-success btn-lg", type: "button", text: "Üretimi başlat", onclick: async () => {
        const x = await pdPost("work-orders", w.id, "start", {}); if (x) { await pdAfter(w.id, x); pdDMsg(["Üretim başladı."], "alert-ok"); }
      } })));
      body.append(st.card);
    }

    // Satın alma ve kabul
    if (["OPEN", "IN_PRODUCTION"].includes(w.status) && (d.materials.length || d.purchases.length)) {
      const pc = pdCard("Satın alma ve malzeme kabulü", "Eksik kalemler için satın alma açın; kısmi kabul girilebilir, her kabulden sonra eksikler yeniden hesaplanır.");
      const short = d.materials.filter((m) => m.missing > 0), sel = el("select", { "aria-label": "Malzeme" }, d.materials.map((m) => el("option", { value: m.stock_code, text: m.name + " (" + m.stock_code + ")" + (m.missing > 0 ? " — eksik " + pdQ(m.missing) : "") })));
      if (short.length) sel.value = short[0].stock_code;
      const pq = el("input", { inputmode: "decimal", placeholder: "0", value: short.length ? String(short[0].missing).replace(".", ",") : "" });
      sel.addEventListener("change", () => { const m = d.materials.find((x) => x.stock_code === sel.value); pq.value = m && m.missing > 0 ? String(m.missing).replace(".", ",") : ""; });
      const sup = el("input", { maxlength: "30", placeholder: "Tedarikçi cari kodu (isteğe bağlı)" }), pn = el("input", { maxlength: "500", placeholder: "Not" });
      pc.body.append(el("div", { class: "form-grid" }, pdIn("Malzeme", sel, "span2").wrap, pdIn("Sipariş miktarı", pq).wrap, pdIn("Tedarikçi", sup).wrap, pdIn("Not", pn, "span-all").wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Satın alma kaydı aç", onclick: async () => {
          const x = await pdPost("work-orders", w.id, "purchase", { client_id: pdCid("purchase"), stock_code: sel.value, qty: parseTr(pq.value), supplier_code: sup.value || null, note: pn.value }, "purchase"); if (x) await pdAfter(w.id, x);
        } })));
      for (const p of d.purchases) {
        const recs = d.receipts.filter((x) => x.purchase_id === p.id);
        const rq = el("input", { inputmode: "decimal", class: "dc-num", placeholder: "Kabul adedi", value: String(Math.max(p.qty_ordered - p.received, 0)).replace(".", ",") }), wol = el("input", { type: "checkbox" }), rn = el("input", { maxlength: "500", placeholder: "Kabul notu" });
        pc.body.append(el("div", { class: "pd-sub" }, el("div", { class: "ct-sess-main" }, el("strong", { text: p.name + " · sipariş " + pdQ(p.qty_ordered) + " " + (p.unit || "") }),
          el("small", { class: "muted", text: ["kabul edilen " + pdQ(p.received), p.supplier_name, ctWhen(p.created_at), pdWho(p.created_by)].filter(Boolean).join(" · ") }), badge(p.status === "RECEIVED" ? "Tamamen kabul" : "Açık", p.status === "RECEIVED" ? "badge-ok" : "badge-info")),
          recs.length ? el("ul", { class: "pd-list" }, recs.map((x) => el("li", { text: ctWhen(x.at) + " · " + pdQ(x.qty) + " kabul · " + pdWho(x.by) + (x.in_wolvox ? " · WOLVOX alışıyla" : "") + (x.note ? " · " + x.note : "") }))) : null,
          p.status === "OPEN" ? el("div", { class: "dc-line-fields" }, el("label", {}, el("span", { class: "lbl", text: "Kabul" }), rq), el("label", { class: "check-line" }, wol, el("span", { text: "Bu kabul WOLVOX stoğuna alış faturasıyla girilecek (stokta ayrıca sayılmaz)" })), rn,
            el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Kabulü kaydet", onclick: async () => {
              const x = await pdPost("work-orders", w.id, "receipt", { client_id: pdCid("receipt:" + p.id), purchase_id: p.id, qty: parseTr(rq.value), in_wolvox: wol.checked, note: rn.value }, "receipt:" + p.id); if (x) { await pdAfter(w.id, x); pdDMsg(["Kabul kaydedildi; eksikler yeniden hesaplandı."], "alert-ok"); }
            } })) : null));
      }
      body.append(pc.card);
    }

    // Üretim
    if (w.status === "IN_PRODUCTION") {
      const pr = pdCard("Üretim", "Fiili hammadde / sarf tüketimi ve üretilen miktar iş emrine bağlı stok hareketi olarak kaydedilir.");
      const csel = el("select", { "aria-label": "Malzeme" }, d.materials.map((m) => el("option", { value: m.stock_code, text: m.name + " — kalan ihtiyaç " + pdQ(m.remaining) })));
      const cq = el("input", { inputmode: "decimal", placeholder: "Tüketilen adet" }), cn = el("input", { maxlength: "500", placeholder: "Not" }), oq = el("input", { inputmode: "decimal", placeholder: "Üretilen adet" }), on = el("input", { maxlength: "500", placeholder: "Not" });
      pr.body.append(el("h3", { class: "sk-sub", text: "Hammadde / sarf tüketimi" }), el("div", { class: "form-grid" }, pdIn("Malzeme", csel, "span2").wrap, pdIn("Tüketim", cq).wrap, pdIn("Not", cn).wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Tüketimi kaydet", onclick: async () => {
          const x = await pdPost("work-orders", w.id, "consume", { client_id: pdCid("consume"), stock_code: csel.value, qty: parseTr(cq.value), note: cn.value }, "consume"); if (x) { await pdAfter(w.id, x); pdDMsg(["Tüketim kaydedildi."], "alert-ok"); }
        } })),
        el("h3", { class: "sk-sub", text: "Üretilen miktar" }), el("div", { class: "form-grid" }, pdIn("Üretilen (" + (w.unit || "adet") + ")", oq).wrap, pdIn("Not", on).wrap),
        el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Üretilen miktarı kaydet", onclick: async () => {
          const x = await pdPost("work-orders", w.id, "output", { client_id: pdCid("output"), qty: parseTr(oq.value), note: on.value }, "output"); if (x) { await pdAfter(w.id, x); pdDMsg(["Üretilen miktar kaydedildi."], "alert-ok"); }
        } }), el("button", { class: "btn btn-success", type: "button", text: "Üretimi tamamla", onclick: async () => {
          const x = await pdPost("work-orders", w.id, "complete", {}); if (x) { await pdAfter(w.id, x); pdDMsg(["Üretim tamamlandı."], "alert-ok"); }
        } })));
      body.append(pr.card);
    }

    // Kalite
    if (["IN_PRODUCTION", "PRODUCED", "CLOSED"].includes(w.status) || d.quality.length) {
      const qc = pdCard("Kalite kontrol", "Ara kontroller üretim sırasında, final kontrol üretim bitince ayrı kayıtlar olarak tutulur. Uygunsuz miktar sevkiyata kapanır (otomatik işlem başlatılmaz).");
      if (d.quality.length) qc.body.append(el("div", { class: "ct-sessions" }, d.quality.map((x) => el("div", { class: "ct-sess" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: (x.kind === "FINAL" ? "Final kontrol" : "Ara kontrol") + " · uygun " + pdQ(x.qty_ok) + " · uygunsuz " + pdQ(x.qty_nok) }), el("small", { class: "muted", text: [ctWhen(x.at), pdWho(x.by), x.note].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, badge(x.qty_nok > 0 ? "Uygunsuz" : "Uygun", x.qty_nok > 0 ? "badge-warn" : "badge-ok"))))));
      if (["IN_PRODUCTION", "PRODUCED"].includes(w.status)) {
        const final = w.status === "PRODUCED", ok = el("input", { inputmode: "decimal", placeholder: "0" }), nok = el("input", { inputmode: "decimal", placeholder: "0" }), qn = el("input", { maxlength: "1000", placeholder: "Açıklama (uygunsuzlukta neden zorunlu)" });
        qc.body.append(el("h3", { class: "sk-sub", text: final ? "Final kalite kontrolü ekle" : "Ara kalite kontrolü ekle" }), el("div", { class: "form-grid" }, pdIn("Uygun miktar", ok).wrap, pdIn("Uygunsuz miktar", nok).wrap, pdIn("Açıklama", qn, "span-all").wrap),
          el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Kontrolü kaydet", onclick: async () => {
            const x = await pdPost("work-orders", w.id, "quality", { client_id: pdCid("quality"), final, qty_ok: parseTr(ok.value) || 0, qty_nok: parseTr(nok.value) || 0, note: qn.value }, "quality"); if (x) { await pdAfter(w.id, x); pdDMsg(["Kalite kaydı eklendi."], "alert-ok"); }
          } })));
      }
      body.append(qc.card);
    }

    // Sevkiyat
    if (["PRODUCED", "CLOSED"].includes(w.status) || d.shipments.length) {
      const t = d.totals, sc = pdCard("Sevkiyat onayı ve sevkiyat", "Zincir: üretilen ≥ kalitede uygun ≥ onaylı ≥ sevk edilen. Onay yetkili kullanıcıya aittir.");
      sc.body.append(pdKv([["Üretilen", pdQ(t.produced)], ["Final kalite: uygun", pdQ(t.final_ok)], ["Final kalite: uygunsuz (sevkiyata kapalı)", pdQ(t.final_nok)], ["Sevkiyat onaylı", pdQ(t.approved)], ["Sevk edilen", pdQ(t.shipped)],
        ["Onay bekleyen", pdQ(t.to_approve)], ["Sevk edilecek", pdQ(t.to_ship)]]));
      if (w.status === "PRODUCED") {
        const aq = el("input", { inputmode: "decimal", value: String(t.to_approve).replace(".", ","), disabled: !auth || t.to_approve <= 0 }), an = el("input", { maxlength: "500", placeholder: "Onay notu", disabled: !auth });
        pdAdd(sc.body, el("h3", { class: "sk-sub", text: "Sevkiyat onayı" }), auth ? null : el("div", { class: "alert alert-warn" }, el("div", { text: "Sevkiyat onayı yetkili kullanıcı gerektirir." })),
          el("div", { class: "form-grid" }, pdIn("Onaylanan miktar", aq).wrap, pdIn("Not", an).wrap), el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Sevkiyatı onayla", disabled: !auth || t.to_approve <= 0, onclick: async () => {
            const x = await pdPost("work-orders", w.id, "approve-shipment", { client_id: pdCid("approve"), qty: parseTr(aq.value), note: an.value }, "approve"); if (x) { await pdAfter(w.id, x); pdDMsg(["Sevkiyat onaylandı."], "alert-ok"); }
          } })));
        const sq = el("input", { inputmode: "decimal", value: String(t.to_ship).replace(".", ","), disabled: t.to_ship <= 0 }), sp = el("input", { maxlength: "200", placeholder: "Paketleme (ör. 2 koli, 1 palet)", disabled: t.to_ship <= 0 }), sca = el("input", { maxlength: "200", placeholder: "Taşıyıcı / irsaliye no", disabled: t.to_ship <= 0 }), sn = el("input", { maxlength: "500", placeholder: "Not", disabled: t.to_ship <= 0 });
        sc.body.append(el("h3", { class: "sk-sub", text: "Paketleme ve sevkiyat" }), el("div", { class: "form-grid" }, pdIn("Sevk edilen miktar", sq).wrap, pdIn("Paketleme", sp).wrap, pdIn("Taşıyıcı", sca).wrap, pdIn("Not", sn).wrap),
          el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "Sevkiyatı kaydet", disabled: t.to_ship <= 0, onclick: async () => {
            const x = await pdPost("work-orders", w.id, "ship", { client_id: pdCid("ship"), qty: parseTr(sq.value), packages: sp.value, carrier: sca.value, note: sn.value }, "ship"); if (x) { await pdAfter(w.id, x); pdDMsg(["Sevkiyat kaydedildi."], "alert-ok"); }
          } })));
      }
      if (d.ship_approvals.length) sc.body.append(el("h3", { class: "sk-sub", text: "Onaylar" }), pdHistory(d.ship_approvals.map((x) => ({ action: "SHIP_APPROVED", reason: pdQ(x.qty) + (x.note ? " · " + x.note : ""), by: x.by, at: x.at }))));
      if (d.shipments.length) sc.body.append(el("h3", { class: "sk-sub", text: "Sevkiyatlar" }), pdHistory(d.shipments.map((x) => ({ action: "SHIPPED", reason: [pdQ(x.qty), x.packages, x.carrier, x.note].filter(Boolean).join(" · "), by: x.by, at: x.at }))));
      body.append(sc.card);
    }

    // Fatura ve tahsilat
    if (["PRODUCED", "CLOSED"].includes(w.status)) {
      const fc = pdCard("Fatura ve tahsilat", "Fatura mevcut fatura akışından kesilir (sipariş belgesi). Tahsilat Tahsilat sayfasında işlenir, buradan iş emrine bağlanır; bu ekran fatura ya da tahsilat kaydı oluşturmaz.");
      const pay = d.payment, o = d.order, payLabel = { PAID: ["Tam tahsil edildi", "badge-ok"], PARTIAL: ["Kısmi tahsilat", "badge-warn"], UNPAID: ["Tahsilat yok", "badge-warn"], UNKNOWN: ["Fatura yok", ""] }[pay.payment_status] || ["—", ""];
      fc.body.append(pdKv([["Sipariş", o ? o.no : null], ["Fatura", o && o.invoice_no ? o.invoice_no : o && o.status === "INVOICED" ? "kesildi" : "kesilmedi"], ["Fatura tutarı (KDV dahil)", pay.payable !== null && pay.payable !== undefined ? AMT(pay.payable, pay.currency) : null],
        ["Tahsil edilen", AMT(pay.collected, pay.currency)]]), el("div", { class: "pd-stage" }, badge(payLabel[0], payLabel[1])));
      if (o && o.status !== "INVOICED" && w.status === "PRODUCED") {
        const shipped = d.totals.shipped, partial = shipped > 0 && shipped < w.quantity;
        // sipariş tek fatura ile kapanır (kısmi faturalama yok): sevk edilecek miktar kalmışsa son sevkiyattan sonra faturalanmalı; kısmi sevkiyatta fatura sevk edilen miktarla dolar
        if (d.totals.to_ship > 0) fc.body.append(el("div", { class: "alert alert-warn" }, el("div", { text: "Sevk edilecek " + pdQ(d.totals.to_ship) + " adet daha var. Sipariş tek faturayla kapanır; faturayı son sevkiyattan sonra kesin." })));
        if (partial) fc.body.append(el("div", { class: "alert alert-info" }, el("div", { text: "Sevk edilen miktar (" + pdQ(shipped) + ") sipariş miktarından (" + pdQ(w.quantity) + ") az: fatura sihirbazı sevk edilen miktarla dolar; kontrol edin." })));
        fc.body.append(el("div", { class: "form-actions" }, el("button", { class: "btn btn-success", type: "button", text: "Siparişi faturaya aktar", onclick: async (ev) => {
          ev.currentTarget.disabled = true;
          let r; try { r = await api("/documents/" + o.id); } catch (e) { pdDMsg([e.message], "alert-error"); ev.currentTarget.disabled = false; return; }
          if (r.error_code) { pdDMsg(r.errors, "alert-error"); ev.currentTarget.disabled = false; return; }
          if (partial) r.item.lines = r.item.lines.map((l) => ({ ...l, quantity: shipped }));
          const okInv = await invoiceDocument(r.item, (m) => pdDMsg(m, "alert-error")); if (!okInv) ev.currentTarget.disabled = false;
        } })));
      }
      if (pay.linked.length) fc.body.append(el("h3", { class: "sk-sub", text: "Bağlı tahsilatlar" }), pdHistory(pay.linked.map((c) => ({ action: "COLLECTION_LINKED", reason: [AMT(c.amount_tl, "TRY"), c.amount_fx ? num.format(c.amount_fx) + " " + (c.symbol || "") : null, c.evrak_no, c.description].filter(Boolean).join(" · "), at: c.entry_date, by: "" }))));
      if (w.status === "PRODUCED" && pay.candidates.length) fc.body.append(el("h3", { class: "sk-sub", text: "Bu müşterinin bağlanmamış tahsilatları" }), el("div", { class: "ct-sessions" }, pay.candidates.map((c) => el("div", { class: "ct-sess" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: AMT(c.amount_tl, "TRY") + (c.amount_fx ? " · " + num.format(c.amount_fx) + " " + (c.symbol || "") : "") }), el("small", { class: "muted", text: [ctWhen(c.entry_date), c.evrak_no, c.description].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "İş emrine bağla", onclick: async () => { const x = await pdPost("work-orders", w.id, "link-collection", { collection_client_id: c.client_id }); if (x) await pdAfter(w.id, x); } }))))));
      body.append(fc.card);

      // Kapanış (yetkili)
      const cl = pdCard("İşin kapatılması", "Yetkili kullanıcının açık işlemidir. Fatura ve tahsilat durumu yukarıda gösterilir.");
      if (w.status === "CLOSED") cl.body.append(el("div", { class: "alert alert-ok" }, el("div", { text: "Kapatıldı: " + ctWhen(w.closed_at) + " · " + pdWho(w.closed_by) + (w.close_note ? " — " + w.close_note : "") })));
      else {
        if (d.close.blockers.length) cl.body.append(el("div", { class: "alert alert-warn" }, el("ul", { class: "pd-list" }, d.close.blockers.map((b) => el("li", { text: b })))));
        const ack = el("input", { type: "checkbox", disabled: !auth }), why = el("input", { maxlength: "500", placeholder: d.close.needs_partial_ack ? "Gerekçe (zorunlu)" : "Kapanış notu", disabled: !auth });
        if (d.close.needs_partial_ack) cl.body.append(el("div", { class: "alert alert-warn" }, el("div", { text: "Tahsilat tamamlanmadı (" + payLabel[0] + "). Kapatmak için yetkili onayı ve gerekçe gerekir. Tam tahsilat şartı açık bir iş kararıdır." })), el("label", { class: "check-line" }, ack, el("span", { text: "Tahsilat tamamlanmadan kapatmayı onaylıyorum" })));
        pdAdd(cl.body, auth ? null : el("div", { class: "alert alert-warn" }, el("div", { text: "İşi kapatma yetkili kullanıcı gerektirir." })), el("div", { class: "form-grid" }, pdIn("Gerekçe / not", why, "span-all").wrap),
          el("div", { class: "form-actions" }, el("button", { class: "btn btn-primary", type: "button", text: "İşi kapat", disabled: !auth || !d.close.allowed, onclick: async () => {
            const x = await pdPost("work-orders", w.id, "close", { acknowledge_partial: ack.checked, reason: why.value }); if (x) { await pdAfter(w.id, x); pdDMsg(["İş kapatıldı."], "alert-ok"); }
          } })));
      }
      body.append(cl.card);
    }

    // İptal (yalnızca açık)
    if (w.status === "OPEN") {
      const cc = pdCard("İş emrini iptal et", null), why = el("input", { maxlength: "500", placeholder: "İptal gerekçesi" });
      cc.body.append(el("div", { class: "form-grid" }, pdIn("Gerekçe", why, "span-all").wrap), el("div", { class: "form-actions" }, el("button", { class: "btn btn-ghost", type: "button", text: "İş emrini iptal et", onclick: async () => { const x = await pdPost("work-orders", w.id, "cancel", { reason: why.value }); if (x) await pdAfter(w.id, x); } })));
      body.append(cc.card);
    }

    // Stok hareketleri
    if (d.moves.length) {
      const mv = pdCard("Stok hareketleri (iş emrine bağlı)", "Üretim defteri: WOLVOX stoğuna yazılmaz.");
      const KIND = { RECEIPT: "Malzeme kabulü", RECEIPT_WOLVOX: "Malzeme kabulü (WOLVOX alışıyla)", CONSUMPTION: "Tüketim", OUTPUT: "Üretilen" };
      mv.body.append(el("div", { class: "ct-sessions" }, d.moves.map((x) => el("div", { class: "ct-sess" }, el("div", { class: "ct-sess-main" }, el("strong", { text: (KIND[x.kind] || x.kind) + " · " + x.stock_code + " · " + pdQ(x.qty) }), el("small", { class: "muted", text: ctWhen(x.at) + " · " + pdWho(x.by) }))))));
      body.append(mv.card);
    }
  }

  function initProduction() {
    $("pd-new").addEventListener("click", pdNewRequest);
    $("pd-back").addEventListener("click", () => { pdShow(false); pdLoadList(); });
    $("pd-q").addEventListener("input", debounce((e) => { pd.q = e.target.value.trim(); pdLoadList(); }, 300));
    $("pd-status").addEventListener("click", (e) => { const b = e.target.closest("button[data-v]"); if (!b) return; if (pd.tab === "shop") shop.state = b.dataset.v; else pd.status = b.dataset.v; for (const x of $("pd-status").children) x.classList.toggle("active", x === b); pdLoadList(); });
  }
  initProduction();

  // ---------- Cari listesi → Düzenle: WOLVOX cari kartında sınırlı düzenleme ----------
  // GET /cards/customers/{id} (kartın güncel hali) · POST /cards/customers/{id}/update (ünvan/ad-soyad, vergi dairesi, adres, il, ilçe, telefon, e-posta).
  // Yazım sunucuda WOLVOX_ALLOW_CUSTOMER_UPDATE ister (şirket başına; kapalıysa Kaydet pasif). Kod, VKN/TCKN, döviz, e-belge türü ve bakiye değişmez.
  const cu = { card: null, busy: false, seq: 0, onSaved: null };
  const CU_FIELDS = ["cu-trade", "cu-first", "cu-last", "cu-taxoffice", "cu-address", "cu-city", "cu-district", "cu-phone", "cu-email", "cu-save"];

  async function cuOpen(item) {
    cu.card = null;
    const seq = ++cu.seq;
    clear($("cu-msg")); $("cu-note").hidden = true;
    $("cu-code").textContent = item.code + " · kod ve VKN/TCKN değişmez; kesilmiş belgeler değişmez.";
    for (const id of CU_FIELDS) { if (id !== "cu-save") $(id).value = ""; $(id).disabled = true; }
    $("cu-company-wrap").hidden = false; $("cu-first-wrap").hidden = true; $("cu-last-wrap").hidden = true;
    $("cu-dialog").showModal();
    let r;
    try { r = await api("/cards/customers/" + item.id); }
    catch (e) { if (seq === cu.seq) alerts($("cu-msg"), [e.message], "alert-error"); return; }
    if (seq !== cu.seq) return;
    if (r.error_code) { alerts($("cu-msg"), r.errors, "alert-error"); return; }
    const c = r.item;
    cu.card = c;
    $("cu-company-wrap").hidden = !c.is_company; $("cu-first-wrap").hidden = c.is_company; $("cu-last-wrap").hidden = c.is_company;
    $("cu-trade").value = c.trade_name || ""; $("cu-first").value = c.first_name || ""; $("cu-last").value = c.last_name || "";
    $("cu-taxoffice").value = c.tax_office || ""; $("cu-address").value = c.address || ""; $("cu-city").value = c.city || "";
    $("cu-district").value = c.district || ""; $("cu-phone").value = c.phone || ""; $("cu-email").value = c.email || "";
    for (const id of CU_FIELDS) $(id).disabled = false;
    if (!r.edit_flag) {
      $("cu-note").textContent = "WOLVOX'ta cari kartı düzenleme bu şirkette kapalı (WOLVOX_ALLOW_CUSTOMER_UPDATE). Alanlar görülebilir, kaydedilemez.";
      $("cu-note").hidden = false; $("cu-save").disabled = true;
    } else if (!r.editable) {
      $("cu-note").textContent = "Prova modu: Kaydet WOLVOX'u değiştirmez, yalnızca yapılacak farkı gösterir.";
      $("cu-note").hidden = false;
    }
    (c.is_company ? $("cu-trade") : $("cu-first")).focus();
  }

  async function cuSave(ev) {
    ev.preventDefault();
    if (cu.busy || !cu.card) return;
    const box = clear($("cu-msg")), btn = $("cu-save");
    cu.busy = true; btn.disabled = true;
    let r;
    try {
      r = await api("/cards/customers/" + cu.card.id + "/update", { method: "POST", body: {
        trade_name: $("cu-trade").value, first_name: $("cu-first").value, last_name: $("cu-last").value, tax_office: $("cu-taxoffice").value,
        address: $("cu-address").value, city: $("cu-city").value, district: $("cu-district").value, phone: $("cu-phone").value, email: $("cu-email").value } });
    } catch (e) { cu.busy = false; btn.disabled = false; alerts(box, [e.message], "alert-error"); return; }
    cu.busy = false; btn.disabled = false;
    if (r.error_code) { alerts(box, (r.errors || []).concat(r.warnings || []), r.error_code === "NOTHING_TO_CHANGE" ? "alert-info" : "alert-error"); return; }
    const changes = (r.card && r.card.changes) || [];
    if (r.dry_run) { alerts(box, ["Prova: WOLVOX'ta değişiklik yapılmadı. Yapılacak fark:"].concat(changes, r.warnings || []), "alert-info"); return; }
    const saved = cu.onSaved; cu.onSaved = null;
    $("cu-dialog").close();
    if (saved) await saved([r.code + " cari kartı güncellendi."].concat(changes, r.warnings || []));
  }

  function initCustomerEdit() {
    $("cu-form").addEventListener("submit", cuSave);
    for (const id of ["cu-x", "cu-cancel"]) $(id).addEventListener("click", () => $("cu-dialog").close());
    $("cu-dialog").addEventListener("close", () => { cu.seq++; cu.onSaved = null; });
  }

  // ---------- Cari listesi / Stok listesi (salt okunur liste; stokta düzenleme mevcut stok kartı düzenleme penceresiyle) ----------
  // GET /customers/list · /stocks/list ?q=&page=&size=(20|50|100). Aktif kartlar; arama Türkçe harf duyarsız. Sayfa boyutu tarayıcıda hatırlanır.
  const LIST_SIZE_KEY = "kf-list-size";
  const lst = {
    cari: { pre: "cl", path: "/customers/list", page: 1, q: "", seq: 0, data: null },
    stok: { pre: "sl", path: "/stocks/list", page: 1, q: "", seq: 0, data: null },
  };
  let listSize = 20;
  try { const v = Number(localStorage.getItem(LIST_SIZE_KEY)); if ([20, 50, 100].includes(v)) listSize = v; } catch { /* gizli pencere */ }

  // Cari veri temizliği süzgeçleri: numara durumu tek seçilir, eksik bilgiler birlikte (hepsi sağlanmalı). Sayılar aramaya uyan kartlardandır.
  const CL_NUMBER = [["", "Tümü"], ["none", "Yok"], ["bad", "Hatalı"], ["placeholder", "11111111111"], ["duplicate", "Mükerrer"], ["valid", "Düzgün"]];
  const CL_MISSING = [["name", "Ünvan"], ["office", "Vergi dairesi"], ["address", "Adres"], ["city", "İl / ilçe"], ["phone", "Telefon"], ["email", "E-posta"]];
  const clSel = { number: "", missing: new Set() };
  const clFiltered = () => !!clSel.number || clSel.missing.size > 0;
  const clQuery = () => (clSel.number ? "&number=" + clSel.number : "") + (clSel.missing.size ? "&missing=" + [...clSel.missing].join(",") : "");

  function clRenderFilters(counts) {
    if (!counts) return;   // eski sunucu
    const chip = (group, key, label, on, pick) => el("button", {
      type: "button", class: "cl-chip" + (on ? " active" : ""), "aria-pressed": on ? "true" : "false", "data-k": group + ":" + key,
      onclick: () => { pick(); lst.cari.page = 1; loadList("cari"); },
    }, label, key ? el("b", { text: String(counts[key] ?? 0) }) : null);
    const focused = document.activeElement && document.activeElement.getAttribute("data-k");
    clear($("cl-number")).append(...CL_NUMBER.map(([k, label]) => chip("number", k, label, clSel.number === k,
      () => { clSel.number = clSel.number === k ? "" : k; })));
    clear($("cl-missing")).append(...CL_MISSING.map(([k, label]) => chip("missing", k, label, clSel.missing.has(k),
      () => { if (!clSel.missing.delete(k)) clSel.missing.add(k); })));
    $("cl-clear").hidden = !clFiltered();
    if (focused) { const b = document.querySelector('#customer-list-view [data-k="' + focused + '"]'); if (b) b.focus(); }
  }

  /** Satır etiketleri: numara sorunu ve boş ünvan her zaman; diğer eksikler yalnız o filtre seçiliyken. */
  function clIssueTags(it) {
    const has = (k) => (it.issues || []).includes(k);
    const tags = [];
    if (has("name")) tags.push(badge("Ünvan yok", "badge-danger"));
    if (has("none")) tags.push(badge("Numara yok", "badge-warn"));
    else if (has("placeholder")) tags.push(badge("Geçici numara", "badge-danger"));
    else if (has("bad")) tags.push(badge("Hatalı numara", "badge-danger"));
    if (has("duplicate")) tags.push(badge("Mükerrer numara", "badge-warn"));
    for (const [k, label] of CL_MISSING) if (k !== "name" && clSel.missing.has(k) && has(k)) tags.push(badge(label + " yok", ""));
    return tags;
  }

  // Pasife al: satır altında iki adımlı onay (confirm() gömülü tarayıcıda görünmez). Sunucu durumu ve izni yeniden denetler.
  async function clAskPassive(it, row) {
    for (const old of document.querySelectorAll("#cl-list .cl-confirm")) old.remove();
    const box = el("div", { class: "cl-confirm" }, el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Kart kontrol ediliyor…"));
    row.append(box);
    const close = el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Vazgeç", onclick: () => box.remove() });
    const fail = (list) => { clear(box); alerts(box, list, "alert-error"); box.append(el("div", { class: "cl-confirm-actions" }, close)); };
    let d;
    try { d = await api("/cards/customers/" + it.id + "/status"); } catch (e) { fail([e.message]); return; }
    if (!box.isConnected) return;
    if (d.error_code || !d.item) { fail(d.errors && d.errors.length ? d.errors : ["Kart okunamadı."]); return; }
    const s = d.item, label = s.code + " · " + (s.name || "ünvansız");
    if (!s.active) { fail([s.passive ? "Bu cari zaten pasif." : "Bu cari WOLVOX'ta farklı bir durumda; WOLVOX'tan değiştirin."]); return; }
    const yes = el("button", { class: "btn btn-danger-solid btn-sm", type: "button", text: d.dry_run ? "Evet, prova et" : "Evet, pasife al",
      disabled: d.blocked ? "disabled" : null, onclick: () => clSetActive(it.id, label, false, box) });
    clear(box).append(...[
      el("strong", { text: label + " pasife alınsın mı?" }),
      el("div", { class: "muted", text: "Kart silinmez; faturaları ve geçmişi durur. Listeden ve fatura aramasından çıkar, gerekirse geri alınır." }),
      Math.abs(s.balance) >= 0.01 ? el("div", { class: "alert alert-warn" }, el("div", { text: "Açık bakiyesi var: " + TL(Math.abs(s.balance)) + (s.balance > 0 ? " borçlu." : " alacaklı.") })) : null,
      d.blocked ? el("div", { class: "alert alert-warn" }, el("div", { text: d.blocked })) : null,
      el("div", { class: "cl-confirm-actions" }, yes, close),
    ].filter(Boolean));
  }

  /** Pasife al (active=false) ya da geri al (active=true); sonuç liste üstünde gösterilir. */
  async function clSetActive(id, label, active, box) {
    for (const b of box.querySelectorAll("button")) b.disabled = true;
    let r;
    try { r = await api("/cards/customers/" + id + "/status", { method: "POST", body: { active } }); }
    catch (e) { r = { error_code: "NETWORK", errors: [e.message + " Sonucu listeyi yenileyip kontrol edin."] }; }
    if (r.error_code) {
      clear(box); alerts(box, r.errors && r.errors.length ? r.errors : ["İşlem yapılamadı."], "alert-error");
      box.append(el("div", { class: "cl-confirm-actions" }, el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Kapat",
        onclick: () => { box.remove(); loadList("cari"); } })));
      return;
    }
    await loadList("cari");
    const msg = clear($("cl-msg"));
    alerts(msg, r.written ? [label + (active ? " yeniden aktife alındı." : " pasife alındı.")] : [], "alert-ok");
    alerts(msg, r.warnings, "alert-warn");
    if (r.written && !active) {
      const undo = el("div", { class: "cl-undo" });
      undo.append(el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Geri al",
        onclick: () => clSetActive(id, label, true, undo) }));
      msg.append(undo);
    }
    msg.scrollIntoView({ block: "nearest" });
  }

  function listRow(kind, it) {
    if (kind === "cari") {
      const tags = clIssueTags(it);
      if (it.e_invoice) tags.push(badge(it.e_invoice, "badge-info"));
      if (it.public_institution) tags.push(badge("Kamu", "badge-warn"));
      if (it.currency) tags.push(badge("Döviz " + it.currency, ""));
      return el("div", { class: "ct-sess" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: it.name || it.code }),
          el("small", { class: "muted", text: [it.code, it.tax_number ? "VKN " + it.tax_number : it.tc_number ? "TCKN " + it.tc_number : null, it.city].filter(Boolean).join(" · ") })),
        el("div", { class: "ct-sess-end" }, ...tags,
          el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Cari kartını düzenle (ünvan, adres, telefon, e-posta…)", text: "Düzenle",
            onclick: () => { cu.onSaved = async (msgs) => { await loadList("cari"); alerts(clear($("cl-msg")), msgs, "alert-ok"); }; cuOpen(it); } }),
          el("button", { class: "btn btn-ghost btn-sm cl-passive", type: "button", title: "Cariyi pasife al (kart silinmez)", text: "Pasife al",
            onclick: (ev) => clAskPassive(it, ev.currentTarget.closest(".ct-sess")) })));
    }
    return el("div", { class: "ct-sess" },
      el("div", { class: "ct-sess-main" }, el("strong", { text: it.name || it.code }),
        el("small", { class: "muted", text: [it.code, it.barcode ? "Barkod " + it.barcode : null, it.unit, it.vat_rate !== null && it.vat_rate !== undefined ? "KDV %" + it.vat_rate : null].filter(Boolean).join(" · ") })),
      el("div", { class: "ct-sess-end" },
        el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Stok kartını düzenle (ad, barkod, KDV, satış fiyatı)", text: "Düzenle",
          onclick: () => { ce.onSaved = async (msgs) => { await loadList("stok"); alerts(clear($("sl-msg")), msgs, "alert-ok"); };
            ceOpen({ stock_id: it.id, stock_code: it.code, stock_name: it.name, barcode: it.barcode }); } })));
  }

  function listRender(kind) {
    const L = lst[kind], p = L.pre, d = L.data;
    const list = clear($(p + "-list"));
    if (!d) return;
    const all = kind === "cari" && clFiltered() && d.counts ? " (" + d.counts.all + " içinde)" : "";
    $(p + "-count").textContent = d.total + (kind === "cari" ? " cari" : " stok") + all;
    if (kind === "cari") clRenderFilters(d.counts);
    const from = d.total ? (d.page - 1) * d.size + 1 : 0;
    $(p + "-range").textContent = d.total ? from + "–" + Math.min(d.total, d.page * d.size) + " arası gösteriliyor" + (L.q ? " (arama: " + L.q + ")" : "") : "";
    if (!d.items.length) list.append(el("div", { class: "list-empty",
      text: kind === "cari" && clFiltered() ? "Bu filtrelere uyan cari yok." : L.q ? "Aramayla eşleşen kayıt yok." : "Kayıt yok." }));
    else list.append(el("div", { class: "ct-sessions" }, d.items.map((it) => listRow(kind, it))));
    $(p + "-pager").hidden = d.pages <= 1;
    $(p + "-page").textContent = "Sayfa " + d.page + " / " + d.pages;
    $(p + "-prev").disabled = d.page <= 1;
    $(p + "-next").disabled = d.page >= d.pages;
  }

  async function loadList(kind) {
    const L = lst[kind], seq = ++L.seq, msg = clear($(L.pre + "-msg"));
    let r;
    try { r = await api(L.path + "?q=" + encodeURIComponent(L.q) + "&page=" + L.page + "&size=" + listSize + (kind === "cari" ? clQuery() : "")); }
    catch (e) { if (seq === L.seq) alerts(msg, [e.message], "alert-error"); return; }
    if (seq !== L.seq) return;
    if (r.error_code) { alerts(msg, r.errors, "alert-error"); return; }
    L.data = r; L.page = r.page;
    listRender(kind);
  }

  function initLists() {
    for (const [kind, L] of Object.entries(lst)) {
      const p = L.pre;
      $(p + "-size").addEventListener("click", (e) => {
        const b = e.target.closest("button[data-v]");
        if (!b) return;
        listSize = Number(b.dataset.v);
        try { localStorage.setItem(LIST_SIZE_KEY, String(listSize)); } catch { /* gizli pencere */ }
        for (const [k, X] of Object.entries(lst)) { segSet(X.pre + "-size", String(listSize)); X.page = 1; }
        loadList(kind);
      });
      $(p + "-q").addEventListener("input", debounce((e) => { L.q = e.target.value.trim(); L.page = 1; loadList(kind); }, 300));
      $(p + "-prev").addEventListener("click", () => { L.page = Math.max(1, L.page - 1); loadList(kind); });
      $(p + "-next").addEventListener("click", () => { L.page += 1; loadList(kind); });
      segSet(p + "-size", String(listSize));
    }
  }
  initLists();
  $("cl-clear").addEventListener("click", () => { clSel.number = ""; clSel.missing.clear(); lst.cari.page = 1; loadList("cari"); });
  initCustomerEdit();

  // ---------- Banka hareketleri (Faz 1): ekstreyi tarayıcıda oku → içeri al → karşı tarafı cariye eşle (WOLVOX'a yazmaz) ----------
  const BK_MODE_KEY = "kf-bank-mode";
  const bk = { accounts: null, accountMap: {}, mode: "bank", confirm: null, parsed: null, rows: [], filter: "NEW", open: null, shown: 200, busy: false, seq: 0 };
  const bkMsg = (list, cls) => alerts(clear($("bk-warnings")), list, cls);

  const bkModeText = {
    bank: "Banka: hareket banka hesabına ve cariye işlenir (banka hesabı hareketi + cari hareketi).",
    cari: "Cari: yalnızca cariye işlenir; açıklamada banka ve tarih bilgisi olur (tahsilat / tediye gibi), banka hesabına dokunulmaz.",
  };
  function bkSetMode(m, save = true) {
    bk.mode = m === "cari" ? "cari" : "bank"; bk.confirm = null;
    bkRenderAccounts();
    segSet("bk-mode", bk.mode); $("bk-mode-hint").textContent = bkModeText[bk.mode];
    if (save) { try { localStorage.setItem(BK_MODE_KEY, bk.mode); } catch { /* özel pencere */ } }
    bkRender();
  }

  async function bkPost(row) {
    if (bk.busy) return;
    bk.busy = true;
    let r;
    try { r = await api("/bank/" + row.id + "/post", { method: "POST", body: { mode: bk.mode } }); } catch (e) { bk.busy = false; bkMsg([e.message], "alert-error"); return; }
    bk.busy = false; bk.confirm = null;
    if (r.error_code) { bkMsg(r.errors, r.error_code === "BANK_MODEL_UNVERIFIED" ? "alert-warn" : "alert-error"); bkRender(); return; }
    if (r.dry_run) { bkMsg(["Prova modu: WOLVOX'a hiçbir şey yazılmadı (" + (r.summary.mode === "bank" ? "banka" : "cari") + " hareketi planlandı)."], "alert-warn"); return bkRender(); }
    bkMsg(["Hareket WOLVOX'a işlendi · evrak " + r.evrak_no + (r.verification && !r.verification.clean ? " (geri okumada fark var, WOLVOX'ta kontrol edin)" : "") + "."], "alert-ok");
    await loadBank(false);
  }

  async function bkReadFile(file) {
    clear($("bk-summary")); $("bk-import").hidden = true; bk.parsed = null; bkMsg([], "");
    if (!file) return;
    if (file.size > 5 * 1024 * 1024) { bkMsg(["Dosya çok büyük (en çok 5 MB)."], "alert-error"); return; }
    let parsed;
    try {
      const wb = window.KfXls.read(await file.arrayBuffer());
      parsed = window.KfBankStatement.parse(wb.sheets[0].rows);
    } catch (e) { bkMsg([e.message || "Dosya okunamadı."], "alert-error"); return; }
    if (!parsed.rows.length) { bkMsg(["Dosyada hareket bulunamadı."], "alert-warn"); return; }
    if (!/^TR\d{24}$/.test(parsed.info.iban || "")) { bkMsg(["Dosyada IBAN bulunamadı; Garanti'den indirilen hesap hareketleri dosyasını seçin."], "alert-error"); return; }
    if (parsed.rows.length > 2000) { bkMsg(["Dosyada 2000'den fazla hareket var; tarih aralığını daraltıp tekrar indirin."], "alert-error"); return; }
    bk.parsed = parsed;
    // Bakiye zinciri: her satırın bakiyesi bir sonraki (eski) satırın bakiyesi + bu satırın tutarı olmalı → eksik / bozuk satır yakalanır
    let chainBad = 0;
    for (let i = 0; i + 1 < parsed.rows.length; i++) {
      const a = parsed.rows[i], n = parsed.rows[i + 1];
      if (a.balance !== null && n.balance !== null && Math.abs(n.balance + a.amount - a.balance) > 0.005) chainBad++;
    }
    const inc = parsed.rows.filter((r) => r.amount > 0).reduce((s, r) => s + r.amount, 0);
    const out = parsed.rows.filter((r) => r.amount < 0).reduce((s, r) => s + r.amount, 0);
    const info = parsed.info;
    const box = clear($("bk-summary"));
    box.append(el("div", { class: "alert alert-info" },
      el("div", { text: [info.holder, info.account, info.branch && info.branch + " şubesi", info.from && info.to && shortDate(info.from) + " – " + shortDate(info.to)].filter(Boolean).join(" · ") }),
      el("div", { text: parsed.rows.length + " hareket · giriş " + money.format(inc) + " ₺ · çıkış " + money.format(-out) + " ₺" })));
    if (parsed.info.currency && parsed.info.currency !== "TL") bkMsg(["Bu dosya TL hesabı değil (" + parsed.info.currency + "); yalnızca TL hesap desteklenir."], "alert-error");
    else {
      if (chainBad) bkMsg([chainBad + " satırda bakiye zinciri tutmuyor; dosya eksik ya da düzenlenmiş olabilir. İçeri almadan önce kontrol edin."], "alert-warn");
      if (parsed.skipped.length) bkMsg([parsed.skipped.length + " satır (tarih/tutar okunamadı) atlandı."], "alert-warn");
      $("bk-import").hidden = false;
    }
  }

  async function bkImport() {
    if (bk.busy || !bk.parsed) return;
    bk.busy = true; $("bk-import").disabled = true;
    const p = bk.parsed;
    let r;
    try { r = await api("/bank/import", { method: "POST", body: { iban: p.info.iban, account: p.info.account, rows: p.rows } }); }
    catch (e) { bk.busy = false; $("bk-import").disabled = false; bkMsg([e.message], "alert-error"); return; }
    bk.busy = false; $("bk-import").disabled = false;
    if (r.error_code) { bkMsg(r.errors, "alert-error"); return; }
    bkMsg([r.added + " yeni hareket alındı" + (r.duplicates ? ", " + r.duplicates + " tanesi zaten içeridedi" : "") + (r.auto_assigned ? "; " + r.auto_assigned + " tanesi hatırlanan eşlemeyle cariye eşlendi" : "") + "."], "alert-ok");
    if (r.errors && r.errors.length) bkMsg(r.errors.slice(0, 5), "alert-warn");
    $("bk-file").value = ""; clear($("bk-summary")); $("bk-import").hidden = true; bk.parsed = null;
    bk.filter = "NEW"; segSet("bk-filter", "NEW");
    await loadBank(false);
  }

  async function loadBank(resetMsg = true) {
    const seq = ++bk.seq;
    if (resetMsg) bkMsg([], "");
    let r;
    try { r = await api("/bank"); } catch (e) { bkMsg([e.message], "alert-error"); return; }
    if (seq !== bk.seq) return;
    if (r.error_code) { bkMsg(r.errors, "alert-error"); return; }
    bk.rows = r.rows || [];
    bk.accountMap = r.account_map || {};
    $("bk-counts").textContent = r.counts.new + " eşlenmemiş · " + r.counts.assigned + " eşlenen · " + r.counts.posted + " işlenen · " + r.counts.skipped + " atlanan"
      + (r.truncated ? " (en yeni 2000 hareket gösterilir)" : "");
    bkRender();
    bkRenderAccounts();
  }

  // Ekstre IBAN → WOLVOX banka hesabı (yalnızca "Banka" biçiminde gerekir)
  async function bkRenderAccounts() {
    const ibans = [...new Set(bk.rows.map((x) => x.iban))];
    const card = $("bk-account-card");
    card.hidden = bk.mode !== "bank" || !ibans.length;
    if (card.hidden) return;
    if (!bk.accounts) {
      try { const r = await api("/bank/accounts"); bk.accounts = r.error_code ? [] : r.accounts || []; bk.accountMap = r.map || bk.accountMap; }
      catch (e) { bkMsg([e.message], "alert-error"); return; }
    }
    const box = clear($("bk-accounts"));
    for (const iban of ibans) {
      const cur = bk.accountMap[iban];
      const sel = el("select", { "aria-label": "WOLVOX banka hesabı" }, el("option", { value: "", text: "— hesap seçin —" }),
        ...bk.accounts.map((a) => el("option", { value: String(a.id), text: a.label + (a.iban ? " · " + a.iban : ""), selected: cur && cur.id === a.id })));
      const label = (bk.rows.find((x) => x.iban === iban) || {}).account_label;
      box.append(el("div", { class: "ct-sess" },
        el("div", { class: "ct-sess-main" }, el("strong", { text: iban }), el("small", { class: "muted", text: label || "" })),
        el("div", { class: "ct-sess-end" }, sel,
          el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Kaydet", onclick: async () => {
            if (!sel.value) { bkMsg(["Önce bir banka hesabı seçin."], "alert-warn"); return; }
            let r;
            try { r = await api("/bank/accounts/map", { method: "POST", body: { iban, account_id: Number(sel.value) } }); } catch (e) { bkMsg([e.message], "alert-error"); return; }
            if (r.error_code) { bkMsg(r.errors, "alert-error"); return; }
            bk.accountMap[iban] = { id: r.account_id, label: r.label }; bkMsg(["Banka hesabı eşlendi: " + r.label], "alert-ok");
          } }))));
    }
  }

  async function bkAct(path, body, doneMsg) {
    if (bk.busy) return;
    bk.busy = true;
    let r;
    try { r = await api(path, { method: "POST", body: body || {} }); } catch (e) { bk.busy = false; bkMsg([e.message], "alert-error"); return; }
    bk.busy = false;
    if (r.error_code) { bkMsg(r.errors, "alert-error"); return; }
    bk.open = null;
    bkMsg(doneMsg ? [doneMsg(r)] : [], "alert-ok");
    await loadBank(false);
  }

  const bkAssign = (row, c, remember) => bkAct("/bank/" + row.id + "/assign", { customer_code: c.code, customer_name: c.name, remember },
    (r) => c.name + " carisine eşlendi" + (r.also_assigned ? "; aynı karşı tarafın " + r.also_assigned + " hareketi daha eşlendi" : "") + ".");

  function bkRowEl(row) {
    const incoming = row.amount > 0;
    const open = bk.open === row.id;
    const end = [badge(incoming ? "Giriş" : "Çıkış", incoming ? "badge-ok" : "badge-warn"),
      el("strong", { class: "num", text: (incoming ? "+" : "") + money.format(row.amount) + " ₺" })];
    if (row.status === "ASSIGNED") end.push(badge((row.customer_name || row.customer_code) + " · " + row.customer_code, "badge-info", "user"),
      el("button", { class: "btn btn-success btn-sm", type: "button", text: "WOLVOX'a işle (" + (bk.mode === "bank" ? "Banka" : "Cari") + ")", onclick: () => { bk.confirm = row.id; bkRender(); } }),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Geri al", onclick: () => bkAct("/bank/" + row.id + "/reset") }));
    else if (row.status === "POSTED" || row.status === "POSTING") end.push(
      row.status === "POSTED" ? badge("WOLVOX'a işlendi · " + (row.post_mode === "cari" ? "Cari" : "Banka") + " · " + (row.evrak_no || ""), "badge-ok", "check")
        : badge("Yazım yarıda — WOLVOX'ta kontrol edin", "badge-warn"));
    else if (row.status === "SKIPPED") end.push(badge("Atlandı", ""),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Geri al", onclick: () => bkAct("/bank/" + row.id + "/reset") }));
    else end.push(
      el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Cariye eşle", onclick: () => { bk.open = open ? null : row.id; bkRender(); } }),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Masraf, kart ödemesi, hesaplar arası aktarım gibi cariyle ilgisiz hareket", text: "Cari değil", onclick: () => bkAct("/bank/" + row.id + "/skip") }));
    const main = el("div", { class: "ct-sess-main" },
      el("strong", { text: row.party || row.label || "Karşı taraf yok" }),
      el("small", { class: "muted", text: [shortDate(row.date), row.label, row.description].filter(Boolean).join(" · ") }));
    const wrap = el("div", { class: "ct-sess" }, main, el("div", { class: "ct-sess-end" }, ...end));
    if (bk.confirm === row.id) {
      const bank = bk.mode === "bank", what = incoming ? "tahsilat" : "tediye";
      wrap.append(el("div", { class: "alert alert-warn span-all" },
        el("div", { text: (bank ? "Banka hesabına ve cariye" : "Yalnızca cariye") + " " + what + " olarak işlensin mi? " + (row.customer_name || row.customer_code) + " · "
          + shortDate(row.date) + " · " + money.format(Math.abs(row.amount)) + " ₺" }),
        el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Evet, işle", onclick: () => bkPost(row) }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Vazgeç", onclick: () => { bk.confirm = null; bkRender(); } })));
    }
    if (!open) return wrap;
    // Cari arama (karşı taraf adıyla başlar); sonuca tıklayınca eşlenir
    const remember = el("input", { type: "checkbox", id: "bk-remember", checked: !!row.party });
    const results = el("div", { class: "results" });
    const input = el("input", { placeholder: "Cari adı, kodu ya da VKN ile arayın", "aria-label": "Cari ara", value: row.party || "" });
    const search = async (q) => {
      clear(results);
      if (q.trim().length < 2) return;
      let list;
      try { list = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { results.append(empty(e.message)); return; }
      if (!Array.isArray(list) || !list.length) { results.append(empty("Eşleşen cari bulunamadı.")); return; }
      results.append(...[suggestHint(list), ...list.map((c) => el("button", { class: "result", type: "button", onclick: () => bkAssign(row, c, remember.checked) },
        el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.tax_number || c.tc_number, c.city].filter(Boolean).join(" · ") }))))].filter(Boolean));
    };
    const deb = debounce(search, 250);
    input.addEventListener("input", () => deb(input.value));
    setTimeout(() => { input.focus(); search(input.value); }, 0);
    wrap.append(el("div", { class: "span-all" }, input,
      row.party ? el("label", { class: "check-line" }, remember, el("span", { text: "Bu karşı tarafı hatırla (\"" + row.party + "\" sonraki ekstrelerde de bu cariye eşlensin)" })) : null,
      results));
    return wrap;
  }

  // Eşlenmemiş dökümü temizle: yalnızca Kolay Fatura deposundaki NEW hareketler; aynı Excel yeniden yüklenebilir
  function bkClearUi() {
    const n = bk.rows.filter((r) => r.status === "NEW").length;
    $("bk-clear-box").hidden = n === 0 || bk.filter !== "NEW";
    $("bk-clear-confirm").hidden = true;
    return n;
  }
  async function bkClear() {
    if (bk.busy) return;
    bk.busy = true;
    let r;
    try { r = await api("/bank/clear", { method: "POST", body: {} }); } catch (e) { bk.busy = false; bkMsg([e.message], "alert-error"); return; }
    bk.busy = false;
    if (r.error_code) { bkMsg(r.errors, "alert-error"); return; }
    bk.open = null; bk.confirm = null;
    bkMsg([r.cleared + " eşlenmemiş hareket temizlendi. Gerekirse aynı Excel'i yeniden yükleyebilirsiniz."], "alert-ok");
    await loadBank(false);
  }

  function bkRender() {
    const f = bk.filter;
    bkClearUi();
    const rows = bk.rows.filter((r) => f === "ALL" || r.status === f);
    const list = clear($("bk-list"));
    if (!rows.length) { list.append(el("div", { class: "list-empty", text: f === "NEW" ? "Eşlenmemiş hareket yok." : "Bu durumda hareket yok." })); return; }
    list.append(el("div", { class: "ct-sessions" }, rows.slice(0, bk.shown).map(bkRowEl)));
    if (rows.length > bk.shown) list.append(el("button", { class: "btn btn-ghost", type: "button", text: "Daha fazla göster (" + (rows.length - bk.shown) + ")", onclick: () => { bk.shown += 200; bkRender(); } }));
  }

  function initBank() {
    $("bk-mode").addEventListener("click", (e) => { const b = e.target.closest("button[data-v]"); if (b) bkSetMode(b.dataset.v); });
    let saved = "bank";
    try { saved = localStorage.getItem(BK_MODE_KEY) || "bank"; } catch { /* özel pencere */ }
    bkSetMode(saved, false);
    $("bk-file").addEventListener("change", (e) => bkReadFile(e.target.files && e.target.files[0]));
    $("bk-import").addEventListener("click", bkImport);
    $("bk-clear").addEventListener("click", () => {
      const n = bkClearUi();
      $("bk-clear-text").textContent = n + " eşlenmemiş hareket silinsin mi? Eşlenen, atlanan ve WOLVOX'a işlenen hareketler kalır. Aynı Excel'i yeniden yükleyerek geri getirebilirsiniz.";
      $("bk-clear-confirm").hidden = false;
    });
    $("bk-clear-yes").addEventListener("click", bkClear);
    $("bk-clear-no").addEventListener("click", () => { $("bk-clear-confirm").hidden = true; });
    $("bk-filter").addEventListener("click", (e) => {
      const b = e.target.closest("button[data-v]");
      if (!b) return;
      bk.filter = b.dataset.v; bk.shown = 200; bk.open = null; segSet("bk-filter", bk.filter); bkRender();
    });
  }
  initBank();

  // ---------- Cari tahsilat / tediye (kasa; TL ve döviz) ----------
  // Önizleme WOLVOX'u salt okur; "WOLVOX'a işle" yalnızca sunucuda yazma bayrağı açıksa yazar (DRY_RUN'da prova). Her form bir istemci kimliği taşır:
  // aynı kimlikle ikinci yazım yapılmaz (çift tık / yeniden deneme). Onay sayfa içinde (gömülü tarayıcıda confirm() görünmez).
  const co = { customer: null, info: null, items: [], confirmDel: null, preview: null, clientId: newClientId(), rate: null, busy: false, seq: 0 };
  const coKind = () => segValue("co-kind") || "collection";
  const coTracked = () => !!(co.customer && co.customer.currency);   // döviz takipli cari: para, hesap ve kur sorulur
  const coFx = () => segValue("co-cur") === "FX" && !$("co-cur-wrap").hidden;
  const coMsg = (list, cls) => alerts(clear($("co-warnings")), list, cls);

  function coBody() {
    const tracked = coTracked();
    return {
      client_id: co.clientId, kind: coKind(), customer_code: co.customer && co.customer.code, amount: parseTr($("co-amount").value),
      currency: coFx() ? "FX" : "TRY", account: tracked ? segValue("co-acc") : null, rate: tracked ? parseTr($("co-rate").value) : null,
      date: $("co-date").value || null, description: $("co-desc").value.trim() || null,
    };
  }

  function coInvalidate() {
    co.preview = null;
    $("co-save").hidden = true;
    $("co-confirm").hidden = true;
    clear($("co-preview"));
  }

  function coRenderCustomer() {
    const box = clear($("co-customer"));
    $("co-customer-q").hidden = !!co.customer;
    clear($("co-customer-results"));
    const fxOk = coTracked();
    $("co-cur-wrap").hidden = !fxOk;
    $("co-acc-wrap").hidden = !fxOk;
    if (!fxOk) segSet("co-cur", "TRY");
    $("co-fx-btn").textContent = fxOk ? co.customer.currency + " Döviz" : "$ Döviz";
    $("co-acc-fx-btn").textContent = (fxOk ? co.customer.currency : "$") + " hesabı";
    coRenderCurrency();
    if (!co.customer) return;
    box.append(badge(co.customer.name + " · " + co.customer.code, "badge-info", "user"),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Değiştir", onclick: () => { co.customer = null; coInvalidate(); coRenderCustomer(); $("co-customer-q").focus(); } }));
  }

  async function coLoadRate() {
    if (co.rate || co.rateTried) return;
    co.rateTried = true;   // başarısızsa döngü olmasın; sayfaya her gelişte yeniden denenir
    try { const r = await api("/rate"); co.rate = r.tcmb && r.tcmb.sell > 0 ? r.tcmb : null; } catch { co.rate = null; }
    coRenderCurrency();
  }

  function coRenderCurrency() {
    const tracked = coTracked();
    $("co-rate-wrap").hidden = !tracked;
    $("co-cur-label").textContent = coKind() === "payment" ? "Verilen para" : "Alınan para";
    $("co-amount-unit").textContent = coFx() ? "(" + ((co.customer && co.customer.currency) || "$") + ")" : "(₺)";
    if (!tracked) return;
    if (!co.rate && !$("co-rate").value) { coLoadRate(); }
    const tc = co.rate && co.rate.sell > 0 ? co.rate : null;
    if (tc && !$("co-rate").value) $("co-rate").value = rate4.format(tc.sell);
    $("co-rate-hint").textContent = tc ? "TCMB döviz satış" + (tc.date ? ", " + shortDate(tc.date) : "") + " — düzeltebilirsiniz (alış = satış = kur olarak yazılır)." : "Kuru elle girin (TCMB okunamadı).";
  }

  const coSearch = debounce(async (q) => {
    const box = clear($("co-customer-results"));
    if (q.trim().length < 2) return;
    let list;
    try { list = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { box.append(empty(e.message)); return; }
    if (!Array.isArray(list) || !list.length) { box.append(empty("Eşleşen cari bulunamadı.")); return; }
    box.append(...[suggestHint(list), ...list.map((c) => el("button", { class: "result", type: "button",
      // Yeni cari: para ve hesap seçimi önceki cariden kalmasın
      onclick: () => { co.customer = { code: c.code, name: c.name, currency: c.currency || null }; $("co-customer-q").value = ""; $("co-rate").value = ""; segSet("co-cur", "TRY"); segSet("co-acc", null); coInvalidate(); coRenderCustomer(); $("co-amount").focus(); } },
      el("div", { class: "result-main" }, el("strong", { text: c.name }),
        el("small", { text: [c.code, c.tax_number || c.tc_number, c.city, c.currency ? "döviz takipli (" + c.currency + ")" : null].filter(Boolean).join(" · ") }))))].filter(Boolean));
  }, 250);

  async function loadCollection() {
    const seq = ++co.seq;
    let r;
    try { r = await api("/collections"); } catch (e) { coMsg([e.message], "alert-error"); return; }
    if (seq !== co.seq) return;
    if (r.error_code) { coMsg(r.errors, "alert-error"); return; }
    co.info = r;
    co.rateTried = false; co.rate = null;   // kur her sayfa girişinde yeniden okunur
    $("co-kasa").value = r.kasa || "";
    if (!$("co-date").value) $("co-date").value = r.today;
    $("co-date").max = r.today;
    $("co-mode").textContent = r.mode === "WRITE" ? "İşlenen hareket doğrudan WOLVOX'a yazılır."
      : r.mode === "DRY_RUN" ? "Prova modu: önizleme çalışır, WOLVOX'a hiçbir şey yazılmaz."
      : "WOLVOX'a yazım kapalı (sunucu ayarı): yalnızca önizleme.";
    coMsg(r.kasa ? [] : ["Kasa adı tanımlı değil (sunucu .env WOLVOX_CASH_NAME); hareket işlenemez."], "alert-warn");
    coRenderCustomer();
    coRenderList(r.recent || []);
  }

  function coRenderList(items) {
    co.items = items;
    const list = clear($("co-list"));
    if (!items.length) { list.append(el("div", { class: "list-empty", text: "Bu ekrandan işlenmiş hareket yok." })); return; }
    list.append(el("div", { class: "ct-sessions" }, items.map((e) => {
      const deleted = !!e.deleted_at, posted = e.status === "POSTED";
      const pay = e.kind === "payment";
      const confirming = co.confirmDel === e.client_id;
      const actions = [];
      if (posted && !deleted && !confirming)
        actions.push(el("button", { class: "btn btn-ghost btn-sm", type: "button", title: "Hareketi WOLVOX'tan sil (cari ve kasa hareketi silinir)",
          onclick: () => { co.confirmDel = e.client_id; coRenderList(co.items); } }, icon("x"), el("span", { text: "Sil" })));
      return el("div", { class: "ct-sess" + (deleted ? " closed" : "") },
        el("div", { class: "ct-sess-main" },
          el("strong", { text: (pay ? "Tediye · " : "Tahsilat · ") + (e.customer_name || e.customer_code) }),
          el("small", { class: "muted", text: [e.evrak_no, trDate(String(e.entry_date).slice(0, 10)), ctWho(e.created_by), e.description].filter(Boolean).join(" · ") }),
          confirming ? el("div", { class: "alert alert-warn" },
            el("div", { text: "Bu hareket WOLVOX'tan silinsin mi? " + (e.evrak_no || "") + " · " + money.format(e.amount_tl) + " ₺ — cari bakiye ve kasa eski haline döner." }),
            el("button", { class: "btn btn-danger-solid btn-sm", type: "button", text: "Evet, sil", onclick: () => coDelete(e.client_id) }),
            el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Vazgeç", onclick: () => { co.confirmDel = null; coRenderList(co.items); } })) : null),
        el("div", { class: "ct-sess-end" },
          deleted ? badge("Silindi", "badge-warn")
            : posted ? badge(pay ? "Tediye" : "Tahsilat", pay ? "badge-warn" : "badge-ok") : badge("Yazım yarıda — kontrol edin", "badge-warn"),
          el("strong", { class: "num", text: money.format(e.amount_tl) + " ₺" }),
          e.amount_fx ? el("small", { class: "muted", text: num.format(e.amount_fx) + " " + (e.symbol || "") }) : null,
          e.account_foreign !== null && e.account_foreign !== undefined && e.symbol
            ? el("small", { class: "muted", text: (e.money_foreign ? e.symbol : "TL") + (pay ? " verildi" : " alındı") + " · " + (e.account_foreign ? e.symbol : "TL") + " hesabı" }) : null,
          ...actions));
    })));
  }

  async function coDelete(clientId) {
    if (co.busy) return;
    co.busy = true;
    let r;
    try { r = await api("/collections/" + encodeURIComponent(clientId) + "/delete", { method: "POST", body: {} }); }
    catch (err) { co.busy = false; coMsg([err.message], "alert-error"); return; }
    co.busy = false;
    co.confirmDel = null;
    if (r.error_code) { coMsg(r.errors, "alert-error"); coRenderList(co.items); return; }
    coMsg([r.already_deleted_in_wolvox ? "Hareket WOLVOX'ta zaten silinmişti; kayıt silinmiş olarak işaretlendi (" + r.evrak_no + ")."
      : "Hareket WOLVOX'tan silindi: " + r.evrak_no + "."], "alert-ok");
    loadCollection();
  }
  // "Kasaya 100 $ girer · carinin TL hesabından 4.500 ₺ düşer": para birimi ile cari hesabı ayrı ayrı yazılır
  function coEffect(s) {
    const pay = s.kind === "payment";
    const fxText = () => num.format(s.amount_fx) + " " + s.customer.currency;
    const cash = s.money_foreign ? fxText() : money.format(s.amount_tl) + " ₺";
    const account = s.account_foreign ? s.customer.currency + " hesabı: " + fxText() : "TL hesabı: " + money.format(s.amount_tl) + " ₺";
    return "Kasa " + s.kasa + (pay ? " çıkışı: " : " girişi: ") + cash + " · carinin " + account + (pay ? " borç yazılır" : " alacak yazılır");
  }

  function coRenderPreview(r) {
    const box = clear($("co-preview"));
    const s = r.summary, pay = s.kind === "payment";
    box.append(el("div", { class: "alert alert-ok" }, el("div", {},
      el("strong", { text: (pay ? "Tediye: " : "Tahsilat: ") + s.customer.name + " (" + s.customer.code + ")" }),
      el("div", { text: coEffect(s) }),
      el("div", { class: "muted", text: [s.amount_fx ? money.format(s.amount_tl) + " ₺ = " + num.format(s.amount_fx) + " " + s.customer.currency + " × " + rate4.format(s.rate) : null, trDate(s.date)].filter(Boolean).join(" · ") }))));
    if (r.warnings && r.warnings.length) alerts(box, r.warnings, "alert-warn");
  }

  async function coPreview(e) {
    e.preventDefault();
    const btn = $("co-preview-btn");
    coInvalidate();
    coMsg([], "");
    const body = coBody();
    if (!co.customer) { coMsg(["Önce cari seçin."], "alert-error"); return; }
    if (body.amount === null || !(body.amount > 0)) { coMsg(["Geçerli bir tutar girin."], "alert-error"); return; }
    if (coTracked() && !body.account) { coMsg(["Carinin hangi hesabına işleneceğini seçin."], "alert-error"); return; }
    if (coTracked() && !(body.rate > 0)) { coMsg(["Kur girin."], "alert-error"); return; }
    btn.disabled = true;
    let r;
    try { r = await api("/collections/preview", { method: "POST", body }); } catch (err) { btn.disabled = false; coMsg([err.message], "alert-error"); return; }
    btn.disabled = false;
    if (r.error_code) { coMsg(r.errors, "alert-error"); return; }
    if (!r.can_write) { coMsg(r.errors, "alert-error"); return; }
    co.preview = r;
    coRenderPreview(r);
    $("co-save").hidden = false;
    $("co-save").querySelector("span").textContent = r.mode === "DRY_RUN" ? "Prova işle (yazmaz)" : "WOLVOX'a işle";
    $("co-save").disabled = r.mode === "DISABLED";
  }

  async function coCommit() {
    if (co.busy || !co.preview) return;
    co.busy = true;
    $("co-confirm").hidden = true;
    $("co-save").disabled = true;
    let r;
    try { r = await api("/collections", { method: "POST", body: coBody() }); }
    catch (err) { co.busy = false; $("co-save").disabled = false; coMsg([err.message], "alert-error"); return; }
    co.busy = false;
    $("co-save").disabled = false;
    if (r.error_code) {
      coMsg(r.errors, "alert-error");
      if (r.error_code === "ALREADY_POSTED") { co.clientId = newClientId(); coInvalidate(); loadCollection(); }
      return;
    }
    if (r.dry_run) { coMsg(r.warnings, "alert-warn"); return; }
    const box = clear($("co-warnings"));
    alerts(box, ["Hareket WOLVOX'a işlendi: evrak " + r.evrak_no + " · " + money.format(r.summary.amount_tl) + " ₺ (" + r.summary.customer.name + ")."], "alert-ok");
    if (r.verification && !r.verification.clean) alerts(box, ["Geri okuma kontrolünde fark var; WOLVOX'ta cari hareketi kontrol edin."].concat(r.verification.issues || []), "alert-warn");
    for (const id of ["co-amount", "co-desc"]) $(id).value = "";
    $("co-rate").value = "";
    segSet("co-cur", "TRY"); segSet("co-acc", null);
    co.customer = null; co.clientId = newClientId();
    coInvalidate(); coRenderCustomer();
    loadCollection();
  }

  function initCollection() {
    $("co-customer-q").addEventListener("input", (e) => coSearch(e.target.value));
    $("co-form").addEventListener("submit", coPreview);
    $("co-form").addEventListener("input", coInvalidate);
    $("co-form").addEventListener("change", coInvalidate);
    for (const b of document.querySelectorAll("#co-kind button, #co-cur button, #co-acc button")) b.addEventListener("click", () => {
      segSet(b.parentElement.id, b.dataset.v);
      coInvalidate();
      coRenderCurrency();
    });
    $("co-save").addEventListener("click", () => {
      const s = co.preview && co.preview.summary;
      if (!s) return;
      $("co-confirm-text").textContent = (s.kind === "payment" ? "Tediye" : "Tahsilat") + " işlensin mi? " + s.customer.name + " · " + coEffect(s)
        + ". Yanlışsa “Son hareketler”den Sil ile silinir.";
      $("co-confirm").hidden = false;
    });
    $("co-confirm-yes").addEventListener("click", coCommit);
    $("co-confirm-no").addEventListener("click", () => { $("co-confirm").hidden = true; });
  }
  initCollection();

  // ---------- Fiyat gör ----------
  // Barkod / stok kodu okut (kamera, USB okuyucu, el terminali: "yaz + Enter"), stok kartının satış fiyatı 1'i KDV hariç ve dahil göster.
  // Dövizli kartta döviz tutarı + TL karşılığı (TCMB döviz satış). WOLVOX salt okunur; hiçbir şey yazılmaz.
  const pr = { rate: null, rateTried: false, history: [], busy: false, queue: [], cam: { stream: null, timer: null, detector: null, lastCode: "", lastAt: 0, interval: 180 } };
  const PR_NOKBD = "kf-price-nokbd";
  const prFx = new Intl.NumberFormat("tr-TR", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
  const prMsg = (list, cls) => alerts(clear($("pr-warnings")), list, cls);

  async function prLoadRate() {
    if (pr.rate || pr.rateTried) return;
    pr.rateTried = true;
    // Varsayılan kur: İş Bankası satış (kullanıcı kararı 2026-10-24); okunamazsa TCMB döviz satış
    try {
      const r = await api("/rate");
      pr.rate = r.isbank && r.isbank.sell > 0 ? { sell: r.isbank.sell, date: r.isbank.at, source: "İş Bankası satış" }
        : r.tcmb && r.tcmb.sell > 0 ? { sell: r.tcmb.sell, date: r.tcmb.date, source: "TCMB döviz satış (İş Bankası kuru okunamadı)" } : null;
    } catch { pr.rate = null; }
  }

  const prRateDate = (d) => { const x = new Date(d); return isNaN(x) ? String(d) : (String(d).length > 10 ? x.toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit" }) : shortDate(String(d).slice(0, 10))); };

  function prPriceBoxes(it) {
    const fx = it.currency !== "TL";
    const rate = pr.rate && pr.rate.sell > 0 ? pr.rate.sell : null;
    const mk = (label, value, cls) => {
      const main = fx ? prFx.format(value) + " " + it.currency : money.format(value) + " ₺";
      const tl = fx ? (rate ? el("div", { class: "pr-sub", text: "≈ " + money.format(round(value * rate, 2)) + " ₺" }) : el("div", { class: "pr-sub muted", text: "TL karşılığı için kur okunamadı" })) : null;
      return el("div", { class: "pr-box " + cls }, el("span", { class: "pr-lbl", text: label }), el("strong", { class: "pr-main", text: main }), tl);
    };
    return [mk("KDV hariç", it.price_excl, ""), mk("KDV dahil (%" + num.format(it.vat_percent) + ")", it.price_incl, "pr-incl")];
  }

  function prShow(it, remember) {
    const box = clear($("pr-result"));
    const hasPrice = it.price_excl !== null && it.price_excl !== undefined && it.price_excl > 0;
    const note = it.currency !== "TL" && hasPrice
      ? el("div", { class: "pr-note", text: pr.rate
        ? "Kart fiyatı " + it.currency + " cinsinden; TL karşılığı " + pr.rate.source + " kuruyla (" + rate4.format(pr.rate.sell) + (pr.rate.date ? ", " + prRateDate(pr.rate.date) : "") + ")."
        : "Kart fiyatı " + it.currency + " cinsinden; döviz kuru okunamadığı için TL karşılığı gösterilemiyor." }) : null;
    const body = el("div", { class: "pr-item" },
      el("div", {}, el("h2", { text: it.name || it.code }),
        el("div", { class: "pr-meta" }, el("span", { text: it.code }), it.barcode ? el("span", { text: "Barkod " + it.barcode }) : null, it.unit ? el("span", { text: it.unit }) : null)),
      hasPrice ? el("div", { class: "pr-prices" }, prPriceBoxes(it)) : el("div", { class: "alert alert-warn" }, el("div", { text: "Bu stokta satış fiyatı 1 tanımlı değil (0 ya da boş)." })),
      note);
    box.append(el("section", { class: "card" }, body));
    if (remember) {
      pr.history = [it, ...pr.history.filter((h) => h.code !== it.code)].slice(0, 8);
      prRenderHistory();
    }
    box.scrollIntoView({ behavior: "smooth", block: "nearest" });
  }

  function prRenderHistory() {
    $("pr-history-card").hidden = !pr.history.length;
    const list = clear($("pr-history"));
    list.append(el("div", { class: "ct-sessions" }, pr.history.map((h) => el("div", { class: "ct-sess" },
      el("button", { class: "btn btn-ghost pr-hist", type: "button", onclick: () => prShow(h, false) },
        el("span", {}, el("strong", { text: h.name || h.code }), el("small", { class: "muted", text: " " + h.code })),
        el("strong", { class: "num", text: h.price_excl > 0 ? (h.currency === "TL" ? money.format(h.price_incl) + " ₺" : prFx.format(h.price_incl) + " " + h.currency) + " (KDV dahil)" : "fiyat yok" }))))));
  }

  async function prSearchByName(text) {
    let list;
    try { list = await api("/stocks?q=" + encodeURIComponent(text)); } catch (e) { prMsg([e.message], "alert-error"); return; }
    const box = clear($("pr-result"));
    beep(false);
    if (!Array.isArray(list) || !list.length) { prMsg(["Stok bulunamadı: " + text], "alert-error"); return; }
    box.append(el("section", { class: "card" }, el("div", { class: "card-head" }, el("div", {}, el("h2", { text: "“" + text + "” için bulunanlar" }), el("p", { text: "Birini seçin." }))),
      el("div", { class: "results" }, [suggestHint(list), ...list.map((s) => el("button", { class: "result", type: "button", onclick: () => prLookup(s.code, true) },
        el("div", { class: "result-main" }, el("strong", { text: s.name }), el("small", { text: [s.code, s.barcode].filter(Boolean).join(" · ") }))))].filter(Boolean))));
  }

  async function prLookup(raw, exact) {
    const code = String(raw || "").trim();
    if (!code) return;
    if (pr.busy) { pr.queue.push(code); return; }   // okuyucu hızlı okutursa sıraya al
    pr.busy = true;
    try {
      prMsg([], "");
      await prLoadRate();
      let r;
      try { r = await api("/prices/lookup?code=" + encodeURIComponent(code)); } catch (e) { prMsg([e.message], "alert-error"); return; }
      if (r.error_code === "STOCK_NOT_FOUND" && !exact && code.length >= 2) { await prSearchByName(code); return; }   // kesin eşleşme yok: ada göre ara
      if (r.error_code === "AMBIGUOUS_STOCK") {
        beep(false);
        clear($("pr-result")).append(el("section", { class: "card" }, el("div", { class: "alert alert-warn" }, el("div", { text: "Bu barkod/kod birden fazla stoğa ait; birini seçin:" })),
          el("div", { class: "results" }, (r.candidates || []).map((c) => el("button", { class: "result", type: "button", onclick: () => prLookup(c.code, true) },
            el("div", { class: "result-main" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.barcode].filter(Boolean).join(" · ") })))))));
        return;
      }
      if (r.error_code) { beep(false); clear($("pr-result")); prMsg(r.errors, "alert-error"); return; }
      beep(true);
      prShow(r.item, true);
    } finally {
      pr.busy = false;
      const next = pr.queue.shift();
      if (next) prLookup(next);
    }
  }

  // ---- kamera (sayımdaki ile aynı okuyucular: BarcodeDetector, yoksa ZXing) ----
  function prCamMsg(text, isError) { const m = $("pr-cam-msg"); m.textContent = text; m.className = isError ? "ct-neg" : "muted"; }

  async function prStartCamera() {
    $("pr-cam-box").hidden = false;
    $("pr-video").hidden = true;
    if (!window.isSecureContext || !navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) { prCamMsg("Kamera yalnızca güvenli bağlantıda (https) açılır.", true); return; }
    try {
      if ("BarcodeDetector" in window) {
        const supported = await window.BarcodeDetector.getSupportedFormats();
        const want = ["ean_13", "ean_8", "upc_a", "upc_e", "code_128", "code_39", "itf", "codabar", "qr_code", "data_matrix"].filter((f) => supported.includes(f));
        pr.cam.detector = new window.BarcodeDetector(want.length ? { formats: want } : undefined);
        pr.cam.interval = 180;
      } else {
        prCamMsg("Barkod okuyucu hazırlanıyor…", false);
        await loadZxing();
        pr.cam.detector = makeZxingDetector();
        pr.cam.interval = 250;
      }
      pr.cam.stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" } }, audio: false });
    } catch (e) {
      prStopCamera(true);
      prCamMsg(e && e.name === "NotAllowedError" ? "Kamera izni verilmedi. Tarayıcı ayarlarından bu site için kamerayı açın." : "Kamera açılamadı: " + (e && e.message ? e.message : "bilinmeyen hata"), true);
      return;
    }
    const v = $("pr-video");
    v.hidden = false;
    v.srcObject = pr.cam.stream;
    try { await v.play(); } catch { /* kullanıcı hareketi gerekebilir */ }
    prCamMsg("Barkodu çerçeveye tutun; okununca fiyat görünür.", false);
    const tick = async () => {
      if (!pr.cam.stream) return;
      try {
        if (v.readyState >= 2) {
          const found = await pr.cam.detector.detect(v);
          const code = found && found[0] && found[0].rawValue;
          const now = Date.now();
          if (code && !(code === pr.cam.lastCode && now - pr.cam.lastAt < 2500)) { pr.cam.lastCode = code; pr.cam.lastAt = now; await prLookup(code, true); }
          else if (code) pr.cam.lastAt = now;
        }
      } catch { /* kare okunamadı: bir sonrakinde dener */ }
      if (pr.cam.stream) pr.cam.timer = setTimeout(tick, pr.cam.interval || 180);
    };
    pr.cam.timer = setTimeout(tick, 300);
  }

  function prStopCamera(keepBox) {
    clearTimeout(pr.cam.timer); pr.cam.timer = null;
    if (pr.cam.stream) for (const t of pr.cam.stream.getTracks()) t.stop();
    pr.cam.stream = null; pr.cam.lastCode = "";
    const v = $("pr-video"); if (v) v.srcObject = null;
    if (!keepBox) $("pr-cam-box").hidden = true;
  }

  function initPrice() {
    let nokbd = false;
    try { nokbd = localStorage.getItem(PR_NOKBD) === "1"; } catch { /* gizli pencere */ }
    $("pr-nokbd").checked = nokbd;
    $("pr-code").inputMode = nokbd ? "none" : "text";
    $("pr-nokbd").addEventListener("change", (e) => {
      $("pr-code").inputMode = e.target.checked ? "none" : "text";
      try { localStorage.setItem(PR_NOKBD, e.target.checked ? "1" : "0"); } catch { /* gizli pencere */ }
      $("pr-code").focus();
    });
    $("pr-form").addEventListener("submit", (e) => {
      e.preventDefault();
      const code = $("pr-code").value;
      $("pr-code").value = "";
      prLookup(code);
      $("pr-code").focus();
    });
    $("pr-cam").addEventListener("click", () => (pr.cam.stream ? prStopCamera() : prStartCamera()));
    $("pr-cam-stop").addEventListener("click", () => prStopCamera());
    document.addEventListener("visibilitychange", () => { if (document.hidden) prStopCamera(); });   // arka plana geçince kamera kapanır
  }
  initPrice();

  // ---------- görünüm: sihirbaz / Faturalar / Cari ekle / Stok ekle ----------
  const VIEWS = { "#fiyat": "price-view", "#hizli-satis": "pos-view", "#tahsilat": "collection-view", "#banka": "bank-view","#faturalar": "invoices-view", "#uzaktan-destek": "uzd-view", "#satis-kapisi": "sales-view", "#gelen-faturalar": "incoming-view", "#periyodik": "recurring-view", "#ayarlar": "settings-view", "#rapor": "report-view", "#cari-ekle": "customer-card-view", "#cari-listesi": "customer-list-view", "#teklifler": "dc-view", "#uretim": "pd-view", "#siparisler": "dc-view", "#stok-listesi": "stock-list-view", "#stok-ekle": "stock-card-view", "#irsaliye": "despatch-view", "#irsaliyeler": "despatches-view", "#sayim": "count-view", "#sayim-silinenler": "count-deleted-view" };
  /** Geçerli adresin modül rotası: kayıtlı görünüm adresi ya da (bilinmeyen adreste sihirbaz açıldığından) ana sayfa (""). */
  const routeKey = () => (VIEWS[location.hash] ? location.hash : "");

  /** Pasif modülün adresi açıldı (menüden kalkmıştır; adres elle yazılsa da): açıklama paneli. Veriler silinmedi, sunucu uçları da kapalı. */
  function showModuleOff(m) {
    const admin = !!(state.me && state.me.settings);
    $("module-off-text").textContent = (m.name || "Bu") + " modülü şu anda pasif: menüden kaldırıldı ve erişilemez. Verileriniz silinmedi; modül açılınca olduğu gibi geri gelir. "
      + (admin ? "Yöneticinizden Ayarlar → Modül Ayarları sayfasından açmasını isteyin." : "Modül ayarlarını yönetici, Kolay Fatura web sitesindeki Ayarlar sayfasından değiştirir.");
    const next = firstActiveRoute(), home = $("module-off-home");
    home.hidden = next === "#ayarlar";
    home.setAttribute("href", next);
    const label = document.querySelector('a.nav-btn[href="' + next + '"] span');
    $("module-off-home-text").textContent = label ? label.textContent + " sayfasına git" : "Başka sayfaya git";
    $("module-off-settings").hidden = !admin;
  }

  function route() {
    let view = VIEWS[location.hash] || "wizard-view";
    const off = moduleOfRoute(routeKey());
    if (off && off.active === false) {
      const next = firstActiveRoute();
      if (!location.hash && next) { location.replace(next); return; }   // ana sayfa (Fatura) pasif: açılışta ilk aktif modüle geç (hashchange yeniden çağırır)
      view = "module-off-view";
      showModuleOff(off);
    }
    for (const id of ["wizard-view", "module-off-view", ...Object.values(VIEWS)]) $(id).hidden = id !== view;
    $("nav-invoices").classList.toggle("active", view === "invoices-view");
    $("nav-incoming").classList.toggle("active", view === "incoming-view");
    $("nav-uzd").classList.toggle("active", view === "uzd-view");
    $("nav-sales").classList.toggle("active", view === "sales-view");
    if (view === "sales-view") window.__kfSales?.enter();
    if (view === "uzd-view") { uz.open = null; uz.sig = null; uz.dirty = false; $("uz-detail").hidden = true; loadUzd(); }   // her gelişte güncel liste
    $("nav-report").classList.toggle("active", view === "report-view");
    $("nav-recurring").classList.toggle("active", view === "recurring-view");
    $("nav-count").classList.toggle("active", view === "count-view" || view === "count-deleted-view");
    if (view === "count-deleted-view") loadDeletedCounts();
    $("nav-collection").classList.toggle("active", view === "collection-view");
    $("nav-bank").classList.toggle("active", view === "bank-view");
    $("nav-customer-list").classList.toggle("active", view === "customer-list-view");
    $("nav-quotes").classList.toggle("active", location.hash === "#teklifler");
    $("nav-orders").classList.toggle("active", location.hash === "#siparisler");
    $("nav-production").classList.toggle("active", view === "pd-view");
    if (view === "pd-view") {
      pdSetTab(pd.tab);
      if (pd.pendingOpen) { const p = pd.pendingOpen; pd.pendingOpen = null; (p.kind === "requests" ? pdOpenRequest(p.id) : pdOpenOrder(p.id)); }
      else { pdShow(false); pdLoadList(); }
    }
    if (view === "dc-view") {
      dcSetType(location.hash === "#siparisler" ? "order" : "quote");
      window.__dcLeave = false;
      if (dc.pendingOpen) { const id = dc.pendingOpen; dc.pendingOpen = null; deOpen(id).then(() => { if (dc.pendingMsg) { deMsg([dc.pendingMsg], "alert-ok"); dc.pendingMsg = null; } }); }
      else { deShow(false); dcLoadList(); }
    }
    $("nav-stock-list").classList.toggle("active", view === "stock-list-view");
    if (view === "customer-list-view") loadList("cari");   // her gelişte güncel liste
    if (view === "stock-list-view") loadList("stok");
    $("nav-price").classList.toggle("active", view === "price-view");
    $("nav-pos").classList.toggle("active", view === "pos-view");
    $("nav-despatches").classList.toggle("active", view === "despatches-view" || view === "despatch-view");
    if (view === "despatch-view" || view === "despatches-view") window.__kfDespatch?.enter(view);
    if (view === "pos-view") window.__kfPos?.enter?.(); else window.__kfPos?.leave?.();
    if (view === "price-view") { prLoadRate(); $("pr-code").focus(); } else prStopCamera();
    if (view !== "stock-card-view") scCamStop();   // etiket kamerası yalnızca Stok ekle sayfasında açık kalır   // fiyat sayfasında kur hazır, alan odakta; başka sayfada kamera kapalı
    if (view === "bank-view") loadBank();   // her gelişte güncel hareket listesi
    if (view === "collection-view") loadCollection();   // her gelişte güncel yazma durumu ve son hareketler
    if (view === "count-view") loadCount(); else stopCamera();   // sayıma her gelişte güncel liste; başka sayfada kamera kapalı
    $("user-link").classList.toggle("active", view === "settings-view");
    if (view !== "settings-view") revertThemePreview();   // kaydedilmemiş tema önizlemesi sayfadan çıkınca geri alınır
    if (view === "settings-view") loadSettings();
    else for (const id of ["st-admin-pw", "st-co-admin-pw", "st-md-admin-pw"]) $(id).value = "";   // yönetici şifreleri başka sayfaya geçince silinir
    if (view === "recurring-view") loadRecurring();   // her gelişte güncel liste ve hatırlatma sayısı
    if (view === "report-view") {
      if (!$("r-from").value || !$("r-to").value) setReportRange("month");
      else loadReport();
    }
    if (view === "incoming-view") {
      if (!$("g-from").value || !$("g-to").value) setIncomingRange("30");
      else loadIncoming({ reuse: true });   // her gelişte güncel liste (uzun aralıkta 2 dk içinde yeniden okunmaz)
      if (purchase.uuid) loadPurchase(false);   // Cari ekle / Stok ekle'den dönünce yeni kart eşlemeye girsin
    }
    $("nav-customer").classList.toggle("active", view === "customer-card-view");
    $("nav-stock").classList.toggle("active", view === "stock-card-view");
    if (view === "stock-card-view") renderCountBanner();   // açık sayım varsa "Sayıma devam"
    if (view === "customer-card-view" || view === "stock-card-view") renderCardDraftBanners();   // devam eden fatura varsa "Faturaya dön"
    if (view === "stock-card-view") scLoadRate();   // $ seçili açılır: TL'den çevirme kuru hazır olsun
    const invoices = view === "invoices-view";
    if (invoices) {
      if (!$("f-from").value || !$("f-to").value) { setRange("30"); }
      else loadInvoices();   // sayfaya her gelişte güncel liste (yeni kesilen fatura görünsün)
    }
    window.scrollTo({ top: 0 });
    uzPoll();   // panel bağlantılı şirkette otomatik yenileme (hemen bir denetim; zamanlayıcı yeniden kurulur)
  }

  // ---------- olaylar ----------
  $("customer-q").addEventListener("input", (e) => searchCustomers(e.target.value));
  $("stock-q").addEventListener("input", (e) => searchStocks(e.target.value));
  $("inv-date").addEventListener("change", (e) => { state.date = e.target.value || null; state.preview = null; renderSteps(); });
  $("inv-note").addEventListener("input", (e) => { state.note = e.target.value; state.preview = null; saveDraftSoon(); });
  // Logo sayfayı yenilemez (devam eden fatura kaybolmasın); sihirbaza döner
  document.querySelector(".brand-logo").addEventListener("click", (e) => { e.preventDefault(); if (location.hash) location.hash = ""; else window.scrollTo({ top: 0, behavior: "smooth" }); });
  // Fatura sırasında kart bulunamazsa: aranan metinle Yeni cari / Yeni stok formunu aç (fatura bilgileri korunur, kartı ekleyince faturaya dönülür)
  $("add-customer-link").addEventListener("click", () => {
    const q = $("customer-q").value.trim();
    if ($("cc-form").hidden) resetCard("cc");
    prefillCard("#cari-ekle", /^\d{10,11}$/.test(q) ? { "cc-tax": q } : q ? { "cc-name": q } : {});
  });
  $("add-stock-link").addEventListener("click", () => {
    const q = $("stock-q").value.trim();
    if ($("sc-form").hidden) resetCard("sc");
    prefillCard("#stok-ekle", q ? { "sc-name": q } : {});
  });
  $("draft-discard").addEventListener("click", reset);
  $("inv-closed").addEventListener("change", (e) => { state.closed = e.target.checked; state.preview = null; renderSummary(); saveDraftSoon(); });
  $("prev-btn").addEventListener("click", () => goto(Math.max(1, state.step - 1)));
  $("next-btn").addEventListener("click", () => goto(Math.min(4, state.step + 1)));
  $("save-draft-btn").addEventListener("click", saveCurrentAsDraft);
  $("submit-btn").addEventListener("click", submit);
  $("ai-btn").addEventListener("click", fillFromMessage);
  $("ai-dictate-btn").addEventListener("click", toggleDictation);

  // ---------- mobil açılır menü (hamburger) ----------
  const navToggle = $("nav-toggle");
  const topNav = $("top-nav");
  function setMobileNavOpen(open) {
    if (!topNav || !navToggle) return;
    topNav.classList.toggle("open", open);
    navToggle.setAttribute("aria-expanded", open ? "true" : "false");
    const use = navToggle.querySelector("use");
    if (use) use.setAttribute("href", open ? "#i-x" : "#i-menu");
  }
  if (navToggle && topNav) {
    navToggle.addEventListener("click", (e) => {
      e.stopPropagation();
      setMobileNavOpen(!topNav.classList.contains("open"));
    });
    topNav.addEventListener("click", (e) => {
      if (e.target.closest("a.nav-btn")) setMobileNavOpen(false);
    });
    document.addEventListener("click", (e) => {
      if (topNav.classList.contains("open") && !e.target.closest(".topbar-inner")) {
        setMobileNavOpen(false);
      }
    });
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && topNav.classList.contains("open")) {
        setMobileNavOpen(false);
      }
    });
    window.addEventListener("hashchange", () => setMobileNavOpen(false));
  }
  $("recent-btn").addEventListener("click", loadRecent);
  // "Son kesilenler" açılır panel: ok düğmesi (ya da başlığa tıklama) açar/kapatır; seçim tarayıcıda hatırlanır, varsayılan kapalı
  const RECENT_KEY = "kf-recent-open";
  function setRecentOpen(open, remember) {
    $("recent-body").hidden = !open;
    $("recent-btn").hidden = !open;
    $("recent-toggle").setAttribute("aria-expanded", open ? "true" : "false");
    $("recent-card").classList.toggle("open", open);
    if (remember) { try { localStorage.setItem(RECENT_KEY, open ? "1" : "0"); } catch { /* gizli pencere */ } }
  }
  (() => { let open = false; try { open = localStorage.getItem(RECENT_KEY) === "1"; } catch { /* gizli pencere */ } setRecentOpen(open, false); })();
  $("recent-toggle").addEventListener("click", () => setRecentOpen($("recent-body").hidden, true));
  $("recent-head").addEventListener("click", (e) => { if (!e.target.closest("button")) setRecentOpen($("recent-body").hidden, true); });
  $("new-btn").addEventListener("click", reset);
  for (const b of document.querySelectorAll("#price-cur button")) b.addEventListener("click", () => setPriceCurrency(b.dataset.cur));
  for (const b of document.querySelectorAll("#doc-cur button")) b.addEventListener("click", () => setDocCurrency(b.dataset.cur));
  for (const b of document.querySelectorAll("#stepper button")) b.addEventListener("click", () => goto(Number(b.dataset.step)));
  for (const b of document.querySelectorAll("#inv-cur button")) b.addEventListener("click", () => setInvoiceCurrency(b.dataset.cur));
  $("opt-edm").addEventListener("change", (e) => setSendToEdm(e.target.checked));
  $("pdf-view-btn").addEventListener("click", (e) => state.lastInvoice && previewPdf(state.lastInvoice.externalId, state.lastInvoice.name, e.currentTarget));
  $("pdf-dl-btn").addEventListener("click", (e) => state.lastInvoice && downloadPdf(state.lastInvoice.externalId, state.lastInvoice.name, e.currentTarget));
  $("pdf-dialog-close").addEventListener("click", closePdf);
  window.addEventListener("hashchange", () => { if (state.me) route(); });
  document.addEventListener("visibilitychange", () => { if (document.hidden) clearTimeout(uzLive.timer); else uzPoll(); });
  $("inv-filter").addEventListener("submit", (e) => { e.preventDefault(); markPreset(); loadInvoices(); });
  let searchTimer = null;
  $("f-q").addEventListener("input", () => {   // arama: sunucuya gitmez, listelenmiş taslak ve faturaları süzer
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => { drawSavedDrafts(); if (lastInvoices && !invListBusy()) drawInvoices(lastInvoices); }, 150);
  });
  for (const b of document.querySelectorAll("#f-view button")) b.addEventListener("click", () => setView(b.dataset.v));
  $("uz-refresh").addEventListener("click", () => { uz.open = null; $("uz-detail").hidden = true; loadUzd(); });
  for (const b of document.querySelectorAll("#uz-filter button")) b.addEventListener("click", () => {
    uz.filter = b.dataset.v;
    for (const o of document.querySelectorAll("#uz-filter button")) o.classList.toggle("active", o === b);
    renderUzdList();
  });
  $("g-filter").addEventListener("submit", (e) => { e.preventDefault(); markIncomingPreset(); loadIncoming(); });
  for (const b of document.querySelectorAll("#g-presets button")) b.addEventListener("click", () => setIncomingRange(b.dataset.range));
  for (const id of ["g-from", "g-to"]) $(id).addEventListener("change", () => { markIncomingPreset(); loadIncoming(); });   // Listele düğmesi yok: tarih değişince liste yenilenir
  let incomingSearchTimer = null;
  $("g-q").addEventListener("input", () => {   // arama: sunucuya gitmez, okunmuş listeyi süzer
    clearTimeout(incomingSearchTimer);
    incomingSearchTimer = setTimeout(drawIncoming, 150);
  });
  for (const b of document.querySelectorAll("#g-view button")) b.addEventListener("click", () => { inc.view = b.dataset.v; renderIncomingView(); drawIncoming(); });
  $("gp-close").addEventListener("click", closePurchase);
  $("r-filter").addEventListener("submit", (e) => { e.preventDefault(); markReportPreset(); loadReport(); });
  for (const b of document.querySelectorAll("#r-presets button")) b.addEventListener("click", () => setReportRange(b.dataset.range));
  for (const id of ["r-from", "r-to"]) $(id).addEventListener("change", markReportPreset);
  for (const b of document.querySelectorAll("#r-kind button")) b.addEventListener("click", () => {
    for (const o of document.querySelectorAll("#r-kind button")) o.classList.toggle("active", o === b);
    loadReport();
  });
  $("r-zirve").addEventListener("click", (e) => downloadZirve(e.currentTarget));
  for (const b of document.querySelectorAll("#f-presets button")) b.addEventListener("click", () => setRange(b.dataset.range));
  for (const id of ["f-from", "f-to"]) $(id).addEventListener("change", () => { markPreset(); loadInvoices(); });   // Listele düğmesi yok: tarih değişince liste yenilenir
  $("pdf-dialog").addEventListener("close", () => {
    $("pdf-frame").removeAttribute("src");
    if (pdfUrl) { URL.revokeObjectURL(pdfUrl); pdfUrl = null; }
  });
  $("sc-image").addEventListener("change", (e) => scLoadImage(e.target.files && e.target.files[0]));
  $("sc-image-clear").addEventListener("click", () => { scClearImage(); $("sc-image-hint").textContent = SC_IMAGE_HINT; cardChanged("sc"); });
  for (const kind of ["cc", "sc"]) {
    $(kind + "-form").addEventListener("input", () => cardChanged(kind));
    $(kind + "-form").addEventListener("change", () => cardChanged(kind));
    $(kind + "-form").addEventListener("submit", (e) => { e.preventDefault(); saveCard(kind); });
    $(kind + "-preview").addEventListener("click", () => checkCard(kind));
  }
  for (const id of ["cc-einv", "sc-vatmode"])
    for (const b of document.querySelectorAll("#" + id + " button"))
      b.addEventListener("click", () => { segSet(id, b.dataset.v); cardChanged(id.slice(0, 2)); });
  for (const b of document.querySelectorAll("#sc-cur button")) b.addEventListener("click", () => scSetCurrency(b.dataset.v));
  $("sc-rate").addEventListener("change", scRateChanged);
  $("st-mail-form").addEventListener("submit", saveMail);
  for (const b of document.querySelectorAll("#st-tabs button")) b.addEventListener("click", () => setSettingsTab(b.dataset.v));
  $("st-acc-form").addEventListener("submit", saveAccountant);
  $("st-co-form").addEventListener("submit", saveCompany);
  $("st-logo-pick").addEventListener("click", () => $("st-logo-file").click());
  $("st-logo-file").addEventListener("change", (e) => pickLogo(e.target.files && e.target.files[0]));
  $("st-logo-remove").addEventListener("click", undoLogo);
  $("st-md-save").addEventListener("click", mdSave);
  $("st-md-reset").addEventListener("click", mdReset);
  $("st-acc-delete").addEventListener("click", deleteAccountant);
  $("st-mail-test").addEventListener("click", testMail);
  for (const b of document.querySelectorAll("#st-mail-transport button")) b.addEventListener("click", () => setTransport(b.dataset.v));
  $("st-user-form").addEventListener("submit", createUser);
  $("st-u-gen").addEventListener("click", () => { const f = $("st-u-pw"); f.type = "text"; f.value = randomPassword(); });
  $("rc-new").addEventListener("click", () => openRecurringForm(null));
  $("rc-cancel").addEventListener("click", closeRecurringForm);
  $("rc-form").addEventListener("submit", saveRecurring);
  $("rc-customer-q").addEventListener("input", (e) => searchRcCustomers(e.target.value));
  $("rc-stock-q").addEventListener("input", (e) => searchRcStocks(e.target.value));
  $("rc-title").addEventListener("input", () => { rc.titleTouched = true; });
  $("rc-note").addEventListener("input", () => { rc.noteTouched = true; });
  for (const b of document.querySelectorAll("#rc-cat button")) b.addEventListener("click", () => { segSet("rc-cat", b.dataset.v); applyRcPreset(b.dataset.v); });
  for (const b of document.querySelectorAll("#rc-cur button")) b.addEventListener("click", () => { segSet("rc-cur", b.dataset.v); renderRcLines(); });
  for (const b of document.querySelectorAll("#rc-basis button")) b.addEventListener("click", () => { segSet("rc-basis", b.dataset.v); updateRcPeriodHint(); });
  $("rc-due").addEventListener("input", updateRcPeriodHint);
  $("rc-months").addEventListener("change", updateRcPeriodHint);
  for (const b of document.querySelectorAll("#rc-filter button")) b.addEventListener("click", () => { rc.filter = b.dataset.v; segSet("rc-filter", b.dataset.v); renderRecurring(); });
  $("recurring-detach").addEventListener("click", () => { state.recurring = null; renderRecurringBanner(); });
  $("source-doc-detach").addEventListener("click", () => { state.sourceDoc = null; renderRecurringBanner(); saveDraftSoon(); });
  $("despatch-detach").addEventListener("click", () => { state.despatches = null; renderRecurringBanner(); saveDraftSoon(); });
  $("logout-btn").addEventListener("click", async () => {
    try { await api("/logout", { method: "POST" }); } finally { location.replace(CFG.login); }
  });

  async function transferPosToInvoice(payload, errFn) {
    try {
      let customer = null;
      if (payload.customer_code) {
        const cs = await api("/customers?q=" + encodeURIComponent(payload.customer_code));
        customer = Array.isArray(cs) ? cs.find((c) => c.code === payload.customer_code) : null;
      }
      const stocks = {};
      for (const code of new Set(payload.lines.map((l) => l.stock_code))) {
        const ss = await api("/stocks?q=" + encodeURIComponent(code));
        const s = Array.isArray(ss) ? ss.find((x) => x.code === code) : null;
        if (!s) { errFn(["Stok WOLVOX'ta bulunamadı ya da pasif: " + code]); return false; }
        stocks[code] = s;
      }
      reset();
      state.customer = customer;
      state.docCurrency = null;
      state.lines = payload.lines.map((l) => newLine(stocks[l.stock_code], {
        quantity: l.quantity,
        price: l.price,
        includesVat: true,
        vatRate: l.vat_rate,
      }));
      state.priceCurrency = "TRY";
      state.note = payload.note || ""; $("inv-note").value = state.note;
      if (tracksUsd() || usesUsd()) await ensureRate();
      state.preview = null;
      state.step = !customer ? 1 : (stepError(2) ? 2 : 4);
      renderAll();
      location.hash = "";
      if (state.step === 4) loadPreview();
      return true;
    } catch (e) { errFn([e.message]); return false; }
  }

  /** İrsaliye(ler)i fatura sihirbazına aktarır (aynı cari): aynı ürünler toplanır, fiyat 2. adımda girilir; kesilince irsaliyeler faturaya bağlanır. */
  async function transferDespatchToInvoice(payload, errFn) {
    try {
      const cs = await api("/customers?q=" + encodeURIComponent(payload.customer_code));
      const customer = Array.isArray(cs) ? cs.find((c) => c.code === payload.customer_code) : null;
      if (!customer) { errFn(["Cari WOLVOX'ta bulunamadı ya da pasif: " + payload.customer_code]); return false; }
      const merged = new Map();
      for (const l of payload.lines) {
        const key = l.stock_code + "\u0000" + (l.name !== l.stock_name ? l.name : "");
        const have = merged.get(key);
        if (have) have.quantity = round(have.quantity + Number(l.quantity), 3);
        else merged.set(key, { stock_code: l.stock_code, quantity: Number(l.quantity), description: l.name !== l.stock_name ? l.name : null });
      }
      const stocks = {};
      for (const code of new Set(payload.lines.map((l) => l.stock_code))) {
        const ss = await api("/stocks?q=" + encodeURIComponent(code));
        const s = Array.isArray(ss) ? ss.find((x) => x.code === code) : null;
        if (!s) { errFn(["Stok WOLVOX'ta bulunamadı ya da pasif: " + code]); return false; }
        stocks[code] = s;
      }
      reset();
      state.customer = customer; state.docCurrency = null;
      state.lines = [...merged.values()].map((l) => newLine(stocks[l.stock_code], { quantity: l.quantity, description: l.description }));
      state.priceCurrency = "TRY";
      state.despatches = payload.despatches;
      state.note = payload.note; $("inv-note").value = state.note;
      if (tracksUsd() || usesUsd()) await ensureRate();
      state.preview = null;
      state.step = stepError(2) ? 2 : 4;
      renderAll();
      location.hash = "";
      if (state.step === 4) loadPreview();
      return true;
    } catch (e) { errFn([e.message]); return false; }
  }

  window.__kfHost = { api, $, el, clear, alerts, money, num, price4, TL, rate4, state, newClientId, transferPosToInvoice,
    apiUrl, withCompany, saveBlob, loadPdfLib, parseTr, debounce, transferDespatchToInvoice };

  init().catch((e) => {
    if (!e || !e.backend) { location.replace(CFG.login); return; }
    const backToDefault = () => { try { localStorage.removeItem(COMPANY_KEY); } catch { /* yoksay */ } location.reload(); };
    document.body.append(el("div", { class: "login-card fatal" },
      el("h1", { text: e.company ? "Şirket kullanılamıyor" : "Fatura servisine ulaşılamadı" }),
      el("p", { class: "alert alert-error", text: e.message }),
      e.company && companyCode ? el("button", { class: "btn btn-primary", type: "button", text: "Varsayılan şirkete dön", onclick: backToDefault }) : null,
      el("button", { class: "btn btn-ghost", type: "button", text: "Tekrar dene", onclick: () => location.reload() })));
  });
})();
