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
  };

  // ---------- para birimi ----------
  const tracksUsd = () => !!(state.customer && state.customer.currency === "$");
  const docCur = () => tracksUsd() ? (state.docCurrency || state.customer.default_document_currency || "TRY") : "TRY";
  const usesUsd = () => state.priceCurrency === "USD" || docCur() === "USD";
  // Kesilen e-belge EDM'ye taslak yüklenecek mi: sunucu ayarı (WOLVOX_EBELGE + EDM_SEND_ENABLED) ve kullanıcının anahtarı
  const edmUpload = () => !!(state.me && state.me.edm_upload) && state.sendToEdm;
  // Dolar takipli cari: kur girilmediyse WOLVOX kuru kullanılır. Sunucu kuru şüpheli bulursa (eski, ani düşüş, ileri tarihli kayıt)
  // fatura ancak elle kur ya da "bu kurla devam et" onayıyla kesilir.
  const rateWarnings = () => (state.rateInfo && Array.isArray(state.rateInfo.warnings)) ? state.rateInfo.warnings : [];
  const manualRate = () => state.rate > 0 && !(state.rateInfo && state.rate === state.rateInfo.sell);
  const rateBlocked = () => tracksUsd() && rateWarnings().length > 0 && !manualRate() && !state.rateAccepted;

  async function ensureRate() {
    if (!state.rateInfo) {
      try { state.rateInfo = await api("/rate"); } catch { state.rateInfo = null; }
    }
    if (!(state.rate > 0) && state.rateInfo && state.rateInfo.sell > 0) state.rate = state.rateInfo.sell;
    renderCurrency();
  }

  function rateBox() {
    const info = state.rateInfo;
    const input = el("input", { inputmode: "decimal", value: state.rate > 0 ? rate4.format(state.rate) : "", "aria-label": "Kur",
      onchange: (e) => { state.rate = parseTr(e.target.value); state.rateAccepted = false; state.preview = null; renderCurrency(); updateTotals(); } });
    let meta = null;
    if (info && info.sell > 0) {
      const d = new Date(info.date);
      const warn = rateWarnings();
      const onWolvoxRate = state.rate === info.sell;
      meta = el("div", { class: "rate-meta" },
        el("span", {}, "WOLVOX son kuru: ", el("strong", { text: rate4.format(info.sell) }), " (" + d.toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit" }) + ")"),
        warn.map((w) => el("span", { class: "stale", text: w })),
        onWolvoxRate && warn.length ? (state.rateAccepted
          ? el("span", { class: "muted", text: "WOLVOX kuruyla devam edilecek (onaylandı)." })
          : el("span", {}, "Güncel kuru yukarıya girin ya da ",
              el("button", { class: "btn-link", type: "button", text: "bu kurla devam et",
                onclick: () => { state.rateAccepted = true; state.preview = null; renderCurrency(); } }))) : null,
        !onWolvoxRate ? el("button", { class: "btn-link", type: "button", text: "WOLVOX kurunu kullan",
          onclick: () => { state.rate = info.sell; state.rateAccepted = false; state.preview = null; renderCurrency(); updateTotals(); } }) : null);
    }
    return el("div", { class: "rate-box" },
      el("label", {}, usesUsd() ? "Dolar kuru (1 $ = ₺)" : "Dolar kuru (carinin $ karşılığı için, 1 $ = ₺)",
        el("span", { class: "rate-input" }, input, el("span", { class: "muted", text: "₺" }))),
      meta || el("div", { class: "rate-meta", text: "WOLVOX kuru okunamadı; kuru elle girin." }));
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

  async function api(path, opts = {}, retried = false) {
    const init = { method: opts.method || "GET", credentials: "same-origin", headers: {} };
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
    if (!r.ok && !j.error_code) throw new Error("Sunucu hatası (" + r.status + ").");
    return j;
  }

  /** EDM'deki fatura PDF'i (taslak dahil). Son alınan saklanır: önizle + indir EDM'yi iki kez çağırmaz. */
  let pdfCache = null;   // {externalId, blob}
  async function fetchPdf(externalId) {
    if (pdfCache && pdfCache.externalId === externalId) return pdfCache.blob;
    const r = await fetch(apiUrl("/invoices/" + encodeURIComponent(externalId) + "/pdf"), { credentials: "same-origin" });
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
  function previewPdf(externalId, name, btn) {
    return withPdf(externalId, btn, (blob) => {
      if (pdfUrl) URL.revokeObjectURL(pdfUrl);
      pdfUrl = URL.createObjectURL(blob);
      $("pdf-title").textContent = (name || "Fatura") + " · EDM görüntüsü";
      $("pdf-frame").src = pdfUrl;
      $("pdf-dialog-dl").onclick = () => saveBlob(blob, pdfName(externalId, name));
      $("pdf-dialog").showModal();
    });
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
  async function init() {
    state.me = await api("/me");
    if (state.me.error_code) {
      // Oturum var ama fatura servisine ulaşılamıyor (PHP sürümü: geçit kapalı/erişilemez) → girişe döndürme, hatayı göster
      const e = new Error((state.me.errors && state.me.errors[0]) || "Fatura servisine ulaşılamadı.");
      e.backend = true;
      throw e;
    }
    await refreshCsrf();
    const name = state.me.display_name || state.me.username;
    $("user-name").textContent = name;
    $("user-avatar").textContent = initials(name);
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
    renderAll();
    loadRecent();
    route();
  }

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
    if (step >= 3 && usesUsd() && !(state.rate > 0)) return "Dolar kurunu girin.";
    if (step >= 3 && rateBlocked()) return "WOLVOX dolar kuru şüpheli: 3. adımda güncel kuru girin ya da \"bu kurla devam et\" deyin.";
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
    window.scrollTo({ top: 0, behavior: "smooth" });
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
    $("submit-btn").hidden = state.step !== 4 || state.submitted;
    renderSummary();
    renderOptions();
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

  function renderAll() { renderCustomer(); renderLines(); renderCurrency(); renderSteps(); }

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
    state.rateAccepted = false;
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
            el("button", { class: "btn-link", type: "button", text: "Ürünü değiştir", onclick: () => { l.candidates = []; l.stock = null; renderLines(); renderSteps(); } }))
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
        stock_code: l.stock ? l.stock.code : "", quantity: l.quantity, price: l.price, price_includes_vat: l.includesVat, vat_rate: l.vatRate,
      })),
      expected_grand_total: withSubmit && state.preview ? state.preview.grand_total : null,
      price_currency: state.priceCurrency,
      document_currency: tracksUsd() ? docCur() : null,
      // Dolar fiyat / USD belge: kur zorunlu. Dolar takipli TL faturada: yalnızca WOLVOX kurundan farklı girildiyse (elle kur)
      exchange_rate: usesUsd() ? state.rate : (tracksUsd() && manualRate() ? state.rate : null),
      accept_rate: !!state.rateAccepted,
      send_to_edm: state.sendToEdm,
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
      const names = Object.fromEntries(state.lines.filter((l) => l.stock).map((l) => [l.stock.code, l.stock.name]));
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
        doc.append(el("table", { class: "table" },
          el("thead", {}, el("tr", {},
            el("th", { text: "Ürün" }), el("th", { class: "num", text: "Miktar" }), el("th", { class: "num", text: "Birim fiyat (KDV hariç)" }),
            el("th", { class: "num", text: "KDV" }), el("th", { class: "num", text: "Tutar" }))),
          el("tbody", {}, p.lines.map((l) => {
            const tl = round(l.quantity * l.unit_price_excl_vat, 2);
            const usdFirst = showUsd && l.usd_price !== null && l.usd_price !== undefined;
            return el("tr", {},
              el("td", {}, el("strong", { text: names[l.stock_code] || l.stock_code }), el("small", { text: l.stock_code })),
              el("td", { class: "num", text: num.format(l.quantity) + " " + (l.unit || "") }),
              el("td", { class: "num" }, usdFirst ? price4.format(l.usd_price) + " $" : price4.format(l.unit_price_excl_vat) + " ₺",
                usdFirst ? el("span", { class: "sub-amount", text: price4.format(l.unit_price_excl_vat) + " ₺" }) : null),
              el("td", { class: "num", text: "%" + l.vat_rate }),
              el("td", { class: "num" }, usdFirst ? AMT(l.usd_total, "USD") : TL(tl), usdFirst ? el("span", { class: "sub-amount", text: TL(tl) }) : null));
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
    if (rateBlocked()) { $("step-error").textContent = stepError(3); return; }
    const kur = tracksUsd() ? "\nDolar kuru: " + (state.rate > 0 ? rate4.format(state.rate) : "WOLVOX kuru") + (manualRate() ? " (elle girildi)" : "") : "";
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
    }
    alerts(box, r.warnings, "alert-warn");
    loadRecent();
  }

  function reset() {
    Object.assign(state, { step: 1, clientId: newClientId(), customer: null, customerCandidates: [], lines: [], note: "", closed: false, preview: null, submitted: false, date: state.me.today,
      priceCurrency: "TRY", docCurrency: null, rate: null, rateInfo: null, rateAccepted: false,   // yeni faturada WOLVOX kuru yeniden okunur
      sendToEdm: true, lastInvoice: null });
    $("inv-date").value = state.date; $("inv-note").value = ""; $("inv-closed").checked = false; $("ai-message").value = "";
    $("customer-q").value = ""; $("stock-q").value = "";
    clear($("preview")); clear($("result")); clear($("ai-warnings")); clear($("stock-results")); $("ai-status").textContent = ""; $("step-error").textContent = "";
    $("ai-status").className = "ai-status"; $("doc-chip").hidden = true;
    renderAll();
    window.scrollTo({ top: 0, behavior: "smooth" });
  }

  // ---------- mesajdan doldur ----------
  async function fillFromMessage() {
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
      state.rateAccepted = false;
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
  function invoiceStatus(x) {
    if (x.in_wolvox === false) return ["WOLVOX'ta silinmiş", "badge-danger"];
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

  let listSeq = 0;
  async function loadInvoices() {
    const from = $("f-from").value, to = $("f-to").value;
    $("f-error").textContent = "";
    if (!from || !to) { $("f-error").textContent = "Başlangıç ve bitiş tarihini seçin."; return; }
    if (from > to) { $("f-error").textContent = "Başlangıç tarihi bitiş tarihinden sonra olamaz."; return; }
    const seq = ++listSeq;   // hızlı ardışık filtrede eski yanıt yenisinin üzerine yazmasın
    const list = clear($("inv-list")), head = clear($("inv-summary")), warn = clear($("inv-warnings"));
    list.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Faturalar yükleniyor…"));
    let r;
    try { r = await api("/invoices?from=" + encodeURIComponent(from) + "&to=" + encodeURIComponent(to)); }
    catch (e) { if (seq === listSeq) { clear(list); alerts(warn, [e.message], "alert-error"); } return; }
    if (seq !== listSeq) return;
    clear(list);
    if (r.error_code) { alerts(warn, r.errors, "alert-error"); return; }
    alerts(warn, r.warnings, "alert-warn");
    head.append(
      el("div", {}, el("h2", { text: r.count + " fatura" }),
        el("span", { class: "muted", text: shortDate(r.from) + " – " + shortDate(r.to) + " · fatura tarihine göre" })),
      el("div", { class: "list-total", title: "KDV dahil, TL (WOLVOX'ta silinenler hariç)", text: TL(r.total_tl || 0) }));
    if (!r.items.length) { list.append(el("div", { class: "list-empty", text: "Bu aralıkta Kolay Fatura'dan kesilen fatura yok." })); return; }
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table inv-table" },
      el("thead", {}, el("tr", {},
        el("th", { text: "Tarih" }), el("th", { text: "Fatura no" }), el("th", { text: "Cari" }),
        el("th", { class: "num", text: "Tutar (KDV dahil)" }), el("th", { text: "Durum" }), el("th"))),
      el("tbody", {}, r.items.map((x) => {
        const [label, cls] = invoiceStatus(x);
        return el("tr", { class: x.in_wolvox === false ? "deleted" : null },
          el("td", { class: "date" }, el("strong", { text: shortDate(x.invoice_date) }),
            el("small", { text: "Kesim " + shortTime(x.cut_at), title: "Kesim zamanı" }),
            el("small", { text: "Kesen " + (x.username || "-") })),
          el("td", { class: "no" }, el("strong", { text: x.invoice_no || "Numarasız" }),
            x.edm_no && x.wolvox_no && x.wolvox_no !== x.edm_no ? el("small", { text: "WOLVOX " + x.wolvox_no }) : null),
          el("td", { class: "cust" }, el("strong", { text: x.customer_name || x.customer_code || "-" }),
            x.customer_name && x.customer_code ? el("small", { text: x.customer_code }) : null),
          el("td", { class: "num amount" }, el("strong", { text: x.total !== null && x.total !== undefined ? TL(x.total) : "-" }),
            x.document_currency === "USD" ? el("small", { text: "USD belge" }) : null),
          el("td", { class: "status" }, badge(label, cls)),
          el("td", { class: "actions" }, pdfButton(x)));
      })))));
  }

  // ---------- görünüm: sihirbaz / Faturalar (#faturalar) ----------
  function route() {
    const invoices = location.hash === "#faturalar";
    $("wizard-view").hidden = invoices;
    $("invoices-view").hidden = !invoices;
    $("nav-invoices").classList.toggle("active", invoices);
    if (invoices) {
      if (!$("f-from").value || !$("f-to").value) { setRange("30"); }
      else loadInvoices();   // sayfaya her gelişte güncel liste (yeni kesilen fatura görünsün)
    }
    window.scrollTo({ top: 0 });
  }

  // ---------- olaylar ----------
  $("customer-q").addEventListener("input", (e) => searchCustomers(e.target.value));
  $("stock-q").addEventListener("input", (e) => searchStocks(e.target.value));
  $("inv-date").addEventListener("change", (e) => { state.date = e.target.value || null; state.preview = null; renderSteps(); });
  $("inv-note").addEventListener("input", (e) => { state.note = e.target.value; state.preview = null; });
  $("inv-closed").addEventListener("change", (e) => { state.closed = e.target.checked; state.preview = null; renderSummary(); });
  $("prev-btn").addEventListener("click", () => goto(Math.max(1, state.step - 1)));
  $("next-btn").addEventListener("click", () => goto(Math.min(4, state.step + 1)));
  $("submit-btn").addEventListener("click", submit);
  $("ai-btn").addEventListener("click", fillFromMessage);
  $("recent-btn").addEventListener("click", loadRecent);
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
  $("inv-filter").addEventListener("submit", (e) => { e.preventDefault(); markPreset(); loadInvoices(); });
  for (const b of document.querySelectorAll("#f-presets button")) b.addEventListener("click", () => setRange(b.dataset.range));
  for (const id of ["f-from", "f-to"]) $(id).addEventListener("change", markPreset);
  $("pdf-dialog").addEventListener("close", () => {
    $("pdf-frame").removeAttribute("src");
    if (pdfUrl) { URL.revokeObjectURL(pdfUrl); pdfUrl = null; }
  });
  $("logout-btn").addEventListener("click", async () => {
    try { await api("/logout", { method: "POST" }); } finally { location.replace(CFG.login); }
  });

  init().catch((e) => {
    if (!e || !e.backend) { location.replace(CFG.login); return; }
    document.body.append(el("div", { class: "login-card fatal" },
      el("h1", { text: "Fatura servisine ulaşılamadı" }),
      el("p", { class: "alert alert-error", text: e.message }),
      el("button", { class: "btn btn-primary", type: "button", text: "Tekrar dene", onclick: () => location.reload() })));
  });
})();
