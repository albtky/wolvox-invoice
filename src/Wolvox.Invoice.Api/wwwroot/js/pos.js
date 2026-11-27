"use strict";
// Hızlı Satış (POS) modülü — tüm metinler textContent ile yazılır (CSP uyumlu).
(() => {
  const HELD_KEY = "kf-pos-held";
  const PINNED_KEY = "kf-pos-pinned-v2";
  const SETTINGS_KEY = "kf-pos-settings";

  const DEFAULT_SETTINGS = {
    vatMode: "incl",     // incl (KDV Dahil) | excl (KDV Hariç: üzerine KDV ekler)
    autoPrint: false,    // işlem sonrası otomatik fiş yazdır
    defaultCustomer: null, // { code, name } | null (otomatik Peşin Satışlar)
    paperFormat: "80mm", // 80mm | A5 | A4
    fontSize: "normal",  // small | normal | large
    printerMode: "browser", // browser | network | usb
    defaultNetworkId: "",
    defaultUsbId: "",
    networkPrinters: [], // [{ id, name, ip, port, bridgeUrl }]
    usbPrinters: [],     // [{ id, name, vendorId, productId }]
    receipt: {
      title: "MilaERP",
      subtitle: "business solutions",
      footer: "Teşekkür ederiz. Yine bekleriz.",
      showDate: true,
      showDocNo: true,
      showCustomer: true,
      showPayment: true,
      showVat: true,
      showChange: true,
    },
  };

  function normalizeSettings(s) {
    if (!s || typeof s !== "object") return JSON.parse(JSON.stringify(DEFAULT_SETTINGS));
    return {
      ...DEFAULT_SETTINGS,
      ...s,
      networkPrinters: Array.isArray(s.networkPrinters) ? s.networkPrinters : [],
      usbPrinters: Array.isArray(s.usbPrinters) ? s.usbPrinters : [],
      receipt: { ...DEFAULT_SETTINGS.receipt, ...(s.receipt || {}) },
    };
  }

  let settingsCache = null;
  let heldCache = null;
  let syncTimer = null;
  let pendingSync = {};

  function syncPosState(patch) {
    Object.assign(pendingSync, patch);
    clearTimeout(syncTimer);
    syncTimer = setTimeout(async () => {
      const payload = pendingSync;
      pendingSync = {};
      try { await host()?.api("/pos/state", { method: "POST", body: payload }); } catch {}
    }, 150);
  }

  function getSettings() {
    if (settingsCache) return settingsCache;
    try {
      const s = JSON.parse(localStorage.getItem(SETTINGS_KEY) || "null");
      settingsCache = normalizeSettings(s);
    } catch {
      settingsCache = normalizeSettings(null);
    }
    return settingsCache;
  }

  function saveSettings(s) {
    settingsCache = normalizeSettings(s);
    try { localStorage.setItem(SETTINGS_KEY, JSON.stringify(settingsCache)); } catch {}
    syncPosState({ settings: settingsCache });
  }

  const pos = {
    initialized: false,
    kasa: "",
    collectionWrite: false,
    usdRate: 0,
    eurRate: 0,
    customer: { code: "", name: "Peşin Satışlar", isDefault: true },
    invoiceNo: "",
    sendToEdm: false,
    lines: [], // { code, name, unit, vatRate, qty, priceIncl }
    discount: { type: "none", value: 0 }, // none | pct | amt
    receivedStr: "",
    paidSplits: { cash: 0, card: 0, bank: 0 },
    filterText: "",
    page: 1,
    designMode: false,
    pinned: [], // [{ code, name, unit, vatRate, priceIncl, bgColor?, textColor? }]
    busy: false,
    camActive: false,
    camReader: null,
    camStream: null,
  };

  function host() { return window.__kfHost; }
  function parseTr(s) {
    if (typeof s === "number") return Number.isFinite(s) ? s : null;
    const t = String(s || "").trim().replace(/\s+/g, "").replace(/\./g, "").replace(",", ".");
    if (!t) return null;
    const n = Number(t);
    return Number.isFinite(n) ? n : null;
  }
  function round2(n) { return Math.round((Number(n) || 0) * 100) / 100; }
  function loadJson(key, fallback) {
    if (key === HELD_KEY && Array.isArray(heldCache)) return heldCache;
    try { const v = JSON.parse(localStorage.getItem(key) || ""); return Array.isArray(v) ? v : fallback; }
    catch { return fallback; }
  }
  function saveJson(key, val) {
    try { localStorage.setItem(key, JSON.stringify(val)); } catch {}
    if (key === PINNED_KEY) syncPosState({ pinned: val });
    else if (key === HELD_KEY) { heldCache = val; syncPosState({ held: val }); }
  }
  function nextAutoInvoiceNo() {
    const d = new Date();
    const pad = (x) => String(x).padStart(2, "0");
    return `HS-${d.getFullYear()}${pad(d.getMonth() + 1)}${pad(d.getDate())}-${pad(d.getHours())}${pad(d.getMinutes())}${pad(d.getSeconds())}`;
  }

  function lineGrossUnit(l, cfg = getSettings()) {
    const p = Number(l.priceIncl || 0);
    return cfg.vatMode === "excl" ? round2(p * (1 + (Number(l.vatRate) || 0) / 100)) : round2(p);
  }

  function calcTotals() {
    const cfg = getSettings();
    const sub = round2(pos.lines.reduce((a, l) => a + l.qty * lineGrossUnit(l, cfg), 0));
    let disc = 0;
    if (pos.discount.type === "pct" && pos.discount.value > 0) disc = round2(sub * (pos.discount.value / 100));
    else if (pos.discount.type === "amt" && pos.discount.value > 0) disc = round2(Math.min(sub, pos.discount.value));
    const grand = round2(Math.max(0, sub - disc));
    const paid = round2(pos.paidSplits.cash + pos.paidSplits.card + pos.paidSplits.bank);
    const remaining = round2(Math.max(0, grand - paid));
    const received = Math.max(0, parseTr(pos.receivedStr) ?? 0);
    const change = round2(Math.max(0, received - (remaining > 0 ? remaining : grand)));
    return { sub, disc, grand, paid, remaining, received, change };
  }

  function fxLine(tlAmount) {
    const { money } = host();
    const usd = pos.usdRate > 0 ? tlAmount / pos.usdRate : 0;
    const eur = pos.eurRate > 0 ? tlAmount / pos.eurRate : 0;
    return `Dolar $${money.format(usd)}   Euro ${money.format(eur)} €`;
  }

  function buildShell() {
    const { $, el } = host();
    const root = $("pos-view");
    root.textContent = "";

    const ico = (id) => {
      const s = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      s.setAttribute("class", "i");
      const u = document.createElementNS("http://www.w3.org/2000/svg", "use");
      u.setAttribute("href", "#" + id);
      s.appendChild(u);
      return s;
    };

    // Üst başlık
    const fsBtn = el("button", { id: "pos-fs-btn", class: "btn btn-icon btn-ghost", type: "button", title: "Tam ekran aç / kapat" }, ico("i-external"));
    fsBtn.addEventListener("click", () => document.body.classList.toggle("pos-fullscreen"));

    const kasaPill = el("span", { class: "pos-kasa-pill", id: "pos-kasa-pill" }, "Kasa: ", el("strong", { id: "pos-kasa-name", text: "Yükleniyor…" }));
    const heldBtn = el("button", { id: "pos-held-btn", class: "btn btn-soft btn-sm", type: "button", hidden: true });
    heldBtn.addEventListener("click", openHeldDialog);

    const toInvoiceBtn = el("button", { id: "pos-to-invoice-btn", class: "btn btn-primary btn-sm", type: "button", title: "Sepeti proje fatura ekranına aktar ve fatura oluştur" }, ico("i-doc"), el("span", { text: "Faturaya Aktar" }));
    toInvoiceBtn.addEventListener("click", transferToInvoice);

    const settingsBtn = el("button", { id: "pos-settings-btn", class: "btn btn-ghost btn-sm", type: "button", title: "Hızlı Satış Yazıcı ve Fiş Tasarımı Ayarları" }, ico("i-sparkles"), el("span", { text: "Ayarlar" }));
    settingsBtn.addEventListener("click", openPosSettingsDialog);

    const topbar = el("div", { class: "pos-topbar" },
      el("div", { class: "pos-title-wrap" }, el("h1", { text: "Hızlı Satış" }), fsBtn, kasaPill),
      el("div", { class: "pos-top-actions" }, heldBtn, toInvoiceBtn, settingsBtn)
    );

    // Cari & Fatura No çubuğu
    const custInput = el("input", { id: "pos-cust-input", type: "text", placeholder: "Cari ara veya Peşin Satışlar...", autocomplete: "off" });
    const custDd = el("div", { id: "pos-cust-dd", class: "pos-dropdown", hidden: true });
    const custAddBtn = el("button", { id: "pos-cust-add", class: "pos-plus-btn", type: "button", title: "Yeni cari kartı ekle" }, ico("i-plus"));
    custAddBtn.addEventListener("click", openNewCustomerDialog);

    const invInput = el("input", { id: "pos-inv-no", type: "text", placeholder: "Fatura No", maxlength: "40" });
    invInput.addEventListener("input", () => { pos.invoiceNo = invInput.value.trim(); });
    const invGenBtn = el("button", { id: "pos-inv-gen", class: "pos-plus-btn", type: "button", title: "Otomatik Fatura / Fiş No üret" }, ico("i-plus"));
    invGenBtn.addEventListener("click", () => { pos.invoiceNo = nextAutoInvoiceNo(); invInput.value = pos.invoiceNo; });

    const metaBar = el("div", { class: "pos-meta-bar" },
      el("div", { class: "pos-combo" },
        el("div", { class: "pos-combo-input-wrap" }, custInput, custDd),
        custAddBtn
      ),
      el("div", { class: "pos-combo" },
        el("div", { class: "pos-combo-input-wrap" }, invInput),
        invGenBtn
      )
    );

    const alertsBox = el("div", { id: "pos-alerts" });

    // Sol sütun: Sepet + Ödeme
    const btnClear = el("button", { class: "pos-btn-amber", type: "button" }, ico("i-trash"), el("span", { text: "Sepeti Temizle" }));
    btnClear.addEventListener("click", () => { pos.lines = []; pos.discount = { type: "none", value: 0 }; renderAll(); });

    const btnHold = el("button", { class: "pos-btn-amber", type: "button" }, ico("i-clock"), el("span", { text: "Beklemeye Al" }));
    btnHold.addEventListener("click", holdCurrentSale);

    const btnDisc = el("button", { class: "pos-btn-indigo", type: "button" }, el("span", { text: "% Toplu İskonto Uygula" }));
    btnDisc.addEventListener("click", openDiscountDialog);

    const btnNew = el("button", { class: "btn btn-primary", type: "button" }, ico("i-plus"), el("span", { text: "Yeni Satış" }));
    btnNew.addEventListener("click", resetSale);

    const camBtn = el("button", { id: "pos-cam-btn", class: "pos-cam-btn", type: "button", title: "Kamerayla barkod okut" }, ico("i-barcode"));
    camBtn.addEventListener("click", toggleCamera);

    const searchIn = el("input", { id: "pos-search", type: "text", placeholder: "Barkod, ürün, stok ara...", autocomplete: "off" });
    const searchDd = el("div", { id: "pos-search-dd", class: "pos-dropdown", hidden: true });
    const findBtn = el("button", { id: "pos-find-btn", class: "pos-find-btn", type: "button" }, ico("i-search"), el("span", { text: "Ürün Bul" }));
    findBtn.addEventListener("click", openCatalogDialog);

    const camBox = el("div", { id: "pos-cam-box", class: "pos-cam-box", hidden: true },
      el("video", { id: "pos-cam-video", playsinline: true, muted: true }),
      el("div", { class: "pos-cam-bar" },
        el("span", { id: "pos-cam-msg", text: "Barkodu kameraya gösterin…" }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Kapat", onclick: stopCamera })
      )
    );

    const discBar = el("div", { id: "pos-disc-bar", class: "pos-disc-bar", hidden: true });
    const cartBody = el("div", { id: "pos-cart-body", class: "pos-cart-body" });

    const cartCard = el("section", { class: "card pos-cart-card" },
      el("div", { class: "pos-toolbar" }, btnClear, btnHold, btnDisc, btnNew),
      el("div", { class: "pos-search-row" },
        camBtn,
        el("div", { class: "pos-search-wrap" }, ico("i-search"), searchIn, searchDd),
        findBtn
      ),
      camBox,
      discBar,
      cartBody
    );

    // Ödeme kartı
    const statBox = (idVal, label, idFx) => el("div", { class: "pos-stat" },
      el("div", { class: "pos-stat-val", id: idVal, text: "₺0,00" }),
      el("div", { class: "pos-stat-lbl", text: label }),
      el("div", { class: "pos-stat-fx", id: idFx, text: "Dolar $0,00   Euro 0,00 €" })
    );

    const rcvInput = el("input", { id: "pos-received", type: "text", inputmode: "decimal", placeholder: "0,00" });
    rcvInput.addEventListener("input", () => { pos.receivedStr = rcvInput.value; renderSummaryOnly(); });

    const denoms = [5, 10, 20, 50, 100, 200].map((v) => {
      const b = el("button", { class: "pos-denom", type: "button", text: "+" + v });
      b.addEventListener("click", () => {
        const cur = Math.max(0, parseTr(pos.receivedStr) ?? 0);
        pos.receivedStr = host().money.format(cur + v);
        rcvInput.value = pos.receivedStr;
        renderSummaryOnly();
      });
      return b;
    });

    const paySummary = el("div", { class: "pos-pay-summary" },
      el("div", { class: "pos-stat-boxes" },
        statBox("pos-tot-grand", "Genel Toplam", "pos-fx-grand"),
        statBox("pos-tot-rem", "Kalan Toplam", "pos-fx-rem"),
        statBox("pos-tot-paid", "Ödenen Toplam", "pos-fx-paid")
      ),
      el("div", { class: "pos-cash-calc" },
        el("label", {}, "Alınan Tutar", rcvInput),
        el("div", { class: "pos-change-row" }, el("span", { text: "Para Üstü" }), el("strong", { id: "pos-change", text: "₺0,00" })),
        el("div", { class: "pos-denoms" }, ...denoms)
      )
    );

    const payBtn = (cls, iconId, label, handler) => {
      const b = el("button", { class: "pos-pay-btn " + cls, type: "button" }, ico(iconId), el("span", { text: label }));
      b.addEventListener("click", handler);
      return b;
    };

    const autoPrintBtn = el("button", { id: "pos-autoprint-btn", class: "pos-autoprint-btn", type: "button" }, ico("i-print"));
    const syncAutoPrintBtn = () => {
      const on = !!getSettings().autoPrint;
      autoPrintBtn.classList.toggle("active", on);
      autoPrintBtn.setAttribute("aria-pressed", on ? "true" : "false");
      autoPrintBtn.title = on ? "İşlem sonrası otomatik yazdır: AÇIK (kapatmak için tıklayın)" : "İşlem sonrası otomatik yazdır: KAPALI (açmak için tıklayın)";
    };
    syncAutoPrintBtn();
    autoPrintBtn.addEventListener("click", () => {
      const cfg = getSettings();
      cfg.autoPrint = !cfg.autoPrint;
      saveSettings(cfg);
      syncAutoPrintBtn();
    });

    const payBtns = el("div", { class: "pos-pay-btns" },
      payBtn("is-bank", "i-bank", "Havale", () => openSaleConfirmDialog("Havale", true)),
      payBtn("is-split", "i-coins", "Çoklu Ödeme", openSplitPaymentDialog),
      payBtn("is-card", "i-doc", "Tek Çekim", () => openSaleConfirmDialog("Tek Çekim", true)),
      payBtn("is-cash", "i-coins", "Nakit", () => openSaleConfirmDialog("Nakit", true)),
      payBtn("is-credit", "i-clock", "Veresiye", () => openSaleConfirmDialog("Veresiye", false)),
      autoPrintBtn
    );

    const payCard = el("section", { class: "card pos-pay-card" }, paySummary, payBtns);

    // Sağ sütun: Ürünler
    const prodFilter = el("input", { id: "pos-prod-filter", class: "pos-prod-quickfilter", type: "search", placeholder: "Hızlı ürün süz..." });
    prodFilter.addEventListener("input", () => { pos.filterText = prodFilter.value.trim().toLowerCase(); pos.page = 1; renderProductGrid(); });

    const newStockBtn = el("button", { id: "pos-new-stock", class: "pos-plus-btn", type: "button", title: "Yeni stok kartı ekle (WOLVOX)" }, ico("i-plus"));
    newStockBtn.addEventListener("click", openNewStockDialog);

    const designBanner = el("div", { id: "pos-design-banner", class: "pos-design-banner", hidden: true, text: "Dizayn Modu Açık: Renklendirmek için karta tıklayın veya sürükleyip bırakarak sıralayın. Kaydetmek için sağ alttaki ikona tekrar basın." });
    const assignBtn = el("button", { class: "pos-assign-card", type: "button", onclick: openAssignDialog },
      el("span", { class: "pos-assign-plus", text: "+" }),
      el("span", { text: "Ürün Ata" })
    );
    const pagerBox = el("div", { id: "pos-pager", class: "pos-pager" });
    const designBtn = el("button", { id: "pos-design-btn", class: "pos-design-btn", type: "button", title: "Dizayn Modu: Ürün butonlarını ve metinlerini renklendir" },
      ico("i-sparkles"),
      el("span", { id: "pos-design-lbl", text: "Dizayn Modu" })
    );
    designBtn.addEventListener("click", () => {
      pos.designMode = !pos.designMode;
      if (!pos.designMode) saveJson(PINNED_KEY, pos.pinned);
      renderProductGrid();
    });

    const prodCard = el("section", { class: "card pos-products-card" },
      el("div", { class: "pos-prod-head" },
        el("div", { class: "pos-prod-title" }, el("h2", { text: "Ürünler" }), el("span", { id: "pos-prod-count", class: "pos-count-pill", text: "0 Ürün" })),
        newStockBtn
      ),
      el("div", { class: "pos-prod-filter" },
        el("button", { class: "pos-cat-pill", type: "button", text: "Tümü", onclick: () => { pos.filterText = ""; pos.page = 1; prodFilter.value = ""; renderProductGrid(); } }),
        prodFilter
      ),
      designBanner,
      el("div", { id: "pos-prod-grid", class: "pos-prod-grid" }),
      assignBtn,
      el("div", { class: "pos-prod-footer" }, pagerBox, designBtn)
    );

    const grid = el("div", { class: "pos-grid" },
      el("div", { class: "pos-left" }, cartCard, payCard),
      prodCard
    );

    root.append(topbar, metaBar, alertsBox, grid);

    // Cari arama olayları
    let custTimer = null;
    custInput.addEventListener("input", () => {
      clearTimeout(custTimer);
      const q = custInput.value.trim();
      if (!q) { custTimer = setTimeout(() => searchCustomers(""), 150); return; }
      custTimer = setTimeout(() => searchCustomers(q), 220);
    });
    custInput.addEventListener("focus", () => {
      if (custInput.value === pos.customer.name && pos.customer.isDefault) custInput.select();
      searchCustomers("");
    });

    // Stok / barkod arama olayları
    let stkTimer = null;
    searchIn.addEventListener("input", () => {
      clearTimeout(stkTimer);
      const q = searchIn.value.trim();
      stkTimer = setTimeout(() => searchStocksDd(q), q.length >= 2 ? 200 : 120);
    });
    searchIn.addEventListener("focus", () => {
      searchStocksDd(searchIn.value.trim());
    });
    searchIn.addEventListener("keydown", async (e) => {
      if (e.key !== "Enter") return;
      e.preventDefault();
      const q = searchIn.value.trim();
      if (!q) return;
      searchDd.hidden = true;
      await addByBarcodeOrQuery(q);
      searchIn.value = "";
    });

    document.addEventListener("click", (e) => {
      if (!e.target.closest("#pos-cust-dd") && !e.target.closest(".pos-combo-input-wrap")) custDd.hidden = true;
      if (!e.target.closest("#pos-search-dd") && !e.target.closest(".pos-search-wrap")) searchDd.hidden = true;
    });

    pos.initialized = true;
  }

  let custSearchSeq = 0;
  async function searchCustomers(q) {
    const { $, el, api } = host();
    const dd = $("pos-cust-dd");
    const seq = ++custSearchSeq;
    try {
      const r = q.length >= 2
        ? await api("/customers?q=" + encodeURIComponent(q))
        : await api("/customers/list?page=1&size=15" + (q ? "&q=" + encodeURIComponent(q) : ""));
      if (seq !== custSearchSeq) return;
      const items = Array.isArray(r) ? r : (r.items || []);
      dd.textContent = "";
      if (!items.length) {
        dd.append(el("div", { class: "pos-dd-item" }, el("small", { text: "Cari bulunamadı. Sağdaki + ile yeni cari açabilirsiniz." })));
      } else {
        for (const c of items.slice(0, 15)) {
          const btn = el("button", { class: "pos-dd-item", type: "button" },
            el("span", { text: c.name || c.code }),
            el("small", { text: [c.code, c.tax_number].filter(Boolean).join(" · ") })
          );
          btn.addEventListener("click", () => {
            pos.customer = { code: c.code, name: c.name || c.code, isDefault: false };
            $("pos-cust-input").value = c.name || c.code;
            dd.hidden = true;
          });
          dd.append(btn);
        }
      }
      dd.hidden = false;
    } catch (e) {
      if (seq !== custSearchSeq) return;
      dd.textContent = "";
      dd.append(el("div", { class: "pos-dd-item" }, el("small", { text: e.message || "Cari listesi alınamadı." })));
      dd.hidden = false;
    }
  }

  let stockSearchSeq = 0;
  async function searchStocksDd(q) {
    const { $, el, api, money } = host();
    const dd = $("pos-search-dd");
    const seq = ++stockSearchSeq;
    try {
      const r = q.length >= 2
        ? await api("/stocks?q=" + encodeURIComponent(q))
        : await api("/stocks/list?page=1&size=15" + (q ? "&q=" + encodeURIComponent(q) : ""));
      if (seq !== stockSearchSeq) return;
      const items = Array.isArray(r) ? r : (r.items || []);
      dd.textContent = "";
      if (!items.length) {
        dd.append(el("div", { class: "pos-dd-item" }, el("small", { text: "Stok bulunamadı." })));
      } else {
        for (const s of items.slice(0, 15)) {
          const vat = s.vat_rate ?? 20;
          const pIncl = s.price_incl ?? (s.price_excl ? round2(s.price_excl * (1 + vat / 100)) : 0);
          const btn = el("button", { class: "pos-dd-item", type: "button" },
            el("span", { text: (s.name || s.code) + " (" + s.code + ")" }),
            el("small", { text: pIncl > 0 ? money.format(pIncl) + " ₺" : s.unit || "ADET" })
          );
          btn.addEventListener("click", async () => {
            dd.hidden = true;
            $("pos-search").value = "";
            await addStockToCart(s);
          });
          dd.append(btn);
        }
      }
      dd.hidden = false;
    } catch {}
  }

  async function addByBarcodeOrQuery(code) {
    const { api, alerts, clear, $ } = host();
    const box = clear($("pos-alerts"));
    try {
      const pr = await api("/prices/lookup?code=" + encodeURIComponent(code));
      const it = pr && pr.item ? pr.item : (pr.items && pr.items[0] ? pr.items[0] : null);
      if (it && !pr.error_code) {
        let priceIncl = Number(it.price_incl || 0);
        if (it.currency && it.currency !== "TL" && it.currency !== "TRY" && pos.usdRate > 0) {
          priceIncl = round2(priceIncl * pos.usdRate);
        }
        addCartLine({ code: it.code, name: it.name, unit: it.unit || "ADET", vatRate: it.vat_percent ?? it.vat_rate ?? 20, priceIncl });
        return;
      }
    } catch {}
    try {
      const sr = await api("/stocks?q=" + encodeURIComponent(code));
      const sItems = Array.isArray(sr) ? sr : (sr.items || []);
      if (sItems.length > 0) {
        await addStockToCart(sItems[0]);
        return;
      }
    } catch {}
    alerts(box, [`"${code}" için ürün/barkod bulunamadı.`], "alert-warn");
  }

  async function addStockToCart(s) {
    const { api } = host();
    let vatRate = s.vat_rate ?? 20;
    let priceIncl = s.price_incl ?? 0;
    if (!priceIncl) {
      try {
        const pr = await api("/prices/lookup?code=" + encodeURIComponent(s.code));
        const it = pr && pr.item ? pr.item : (pr.items && pr.items[0] ? pr.items[0] : null);
        if (it && !pr.error_code) {
          vatRate = it.vat_percent ?? it.vat_rate ?? vatRate;
          priceIncl = Number(it.price_incl || 0);
          if (it.currency && it.currency !== "TL" && it.currency !== "TRY" && pos.usdRate > 0) {
            priceIncl = round2(priceIncl * pos.usdRate);
          }
        }
      } catch {}
    }
    addCartLine({ code: s.code, name: s.name, unit: s.unit || "ADET", vatRate, priceIncl: round2(priceIncl) });
  }

  function addCartLine(item) {
    const existing = pos.lines.find((l) => l.code === item.code);
    if (existing) existing.qty = round2(existing.qty + 1);
    else pos.lines.push({ code: item.code, name: item.name, unit: item.unit || "ADET", vatRate: item.vatRate ?? 20, qty: 1, priceIncl: round2(item.priceIncl || 0) });
    renderAll();
  }

  function renderCart() {
    const { $, el, money } = host();
    const body = $("pos-cart-body");
    body.textContent = "";

    const discBar = $("pos-disc-bar");
    if (pos.discount.type !== "none" && pos.discount.value > 0) {
      const t = calcTotals();
      discBar.hidden = false;
      discBar.textContent = "";
      discBar.append(
        el("span", { text: `Toplu İskonto: ${pos.discount.type === "pct" ? "%" + pos.discount.value : money.format(pos.discount.value) + " ₺"} (-${money.format(t.disc)} ₺)` }),
        el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Kaldır", onclick: () => { pos.discount = { type: "none", value: 0 }; renderAll(); } })
      );
    } else {
      discBar.hidden = true;
    }

    if (!pos.lines.length) {
      const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      svg.setAttribute("viewBox", "0 0 120 96");
      svg.innerHTML = '<rect x="18" y="26" width="44" height="52" rx="8" fill="#cbd5e1" transform="rotate(-10 40 52)"/><rect x="54" y="24" width="44" height="52" rx="8" fill="#94a3b8" transform="rotate(10 76 50)"/><circle cx="40" cy="52" r="9" fill="#fff"/><circle cx="76" cy="50" r="9" fill="#fff"/><path d="M52 10l4 8M64 8v9M76 12l-4 7" stroke="#94a3b8" stroke-width="3" stroke-linecap="round"/>';
      body.append(el("div", { class: "pos-empty" },
        svg,
        el("strong", { text: "Sepet şu an boş" }),
        el("span", { text: "Barkod okutun, ürün arayın veya sağdaki listeden ürüne tıklayın." })
      ));
      return;
    }

    const cfg = getSettings();
    const list = el("div", { class: "pos-cart-list" });
    pos.lines.forEach((l, idx) => {
      const qtyIn = el("input", { type: "text", inputmode: "decimal", value: String(l.qty) });
      qtyIn.addEventListener("change", () => {
        const v = parseTr(qtyIn.value);
        if (v !== null && v > 0) l.qty = round2(v);
        renderAll();
      });
      const minus = el("button", { type: "button", text: "−", onclick: () => { if (l.qty > 1) { l.qty = round2(l.qty - 1); renderAll(); } else { pos.lines.splice(idx, 1); renderAll(); } } });
      const plus = el("button", { type: "button", text: "+", onclick: () => { l.qty = round2(l.qty + 1); renderAll(); } });

      const pIn = el("input", { class: "pos-price-in", type: "text", inputmode: "decimal", value: money.format(l.priceIncl), title: cfg.vatMode === "excl" ? "Birim fiyat (KDV hariç)" : "Birim fiyat (KDV dahil)" });
      pIn.addEventListener("change", () => {
        const v = parseTr(pIn.value);
        if (v !== null && v >= 0) l.priceIncl = round2(v);
        renderAll();
      });

      const del = el("button", { class: "pos-del-btn", type: "button", title: "Satırı sil", text: "×", onclick: () => { pos.lines.splice(idx, 1); renderAll(); } });
      const lineTotal = round2(l.qty * lineGrossUnit(l, cfg));

      list.append(el("div", { class: "pos-cart-row" },
        el("div", { class: "pos-cart-name" }, el("strong", { text: l.name }), el("small", { text: `${l.code} · ${cfg.vatMode === "excl" ? "+KDV %" : "KDV %"}` + l.vatRate })),
        el("div", { class: "pos-qty-ctrl" }, minus, qtyIn, plus),
        pIn,
        el("div", { class: "pos-line-total", text: "₺" + money.format(lineTotal) }),
        del
      ));
    });
    body.append(list);
  }

  function renderSummaryOnly() {
    const { $, money } = host();
    const t = calcTotals();
    $("pos-tot-grand").textContent = "₺" + money.format(t.grand);
    $("pos-tot-rem").textContent = "₺" + money.format(t.remaining);
    $("pos-tot-paid").textContent = "₺" + money.format(t.paid);
    $("pos-fx-grand").textContent = fxLine(t.grand);
    $("pos-fx-rem").textContent = fxLine(t.remaining);
    $("pos-fx-paid").textContent = fxLine(t.paid);
    $("pos-change").textContent = "₺" + money.format(t.change);
  }

  function renderHeldBadge() {
    const { $ } = host();
    const held = loadJson(HELD_KEY, []);
    const btn = $("pos-held-btn");
    btn.hidden = held.length === 0;
    btn.textContent = `Bekleyenler (${held.length})`;
  }

  function openProductColorDialog(p) {
    const { el } = host();
    const bgPresets = ["#FFFFFF", "#F50924", "#24262B", "#16A34A", "#2563EB", "#EA580C", "#7C3AED", "#CA8A04", "#0F766E"];
    const txtPresets = ["#0F172A", "#FFFFFF", "#F50924", "#64748B", "#FEF08A"];
    let bg = p.bgColor || "#FFFFFF";
    let fg = p.textColor || "#0F172A";

    openModal(`Ürün Tasarımı: ${p.name || p.code}`, (body) => {
      const bgInput = el("input", { type: "color", value: bg });
      const fgInput = el("input", { type: "color", value: fg });
      const bgSwatches = el("div", { class: "pos-swatches" });
      const fgSwatches = el("div", { class: "pos-swatches" });

      const preview = el("div", { class: "pos-prod-item" },
        el("div", { class: "pos-prod-top" },
          el("div", { class: "pos-prod-thumb", text: "📦" }),
          el("div", {}, el("div", { class: "pos-prod-name", text: p.name || p.code }), el("div", { class: "pos-prod-code", text: p.code }))
        ),
        el("div", { class: "pos-prod-bottom" },
          el("span", { class: "pos-prod-code", text: p.unit || "ADET" }),
          el("span", { class: "pos-prod-price", text: "₺" + host().money.format(p.priceIncl || 0) })
        )
      );
      preview.style.pointerEvents = "none";
      preview.style.backgroundColor = bg;
      preview.style.color = fg;

      const syncPreview = () => {
        preview.style.backgroundColor = bg;
        preview.style.color = fg;
        bgInput.value = bg;
        fgInput.value = fg;
        renderSwatches();
      };

      const renderSwatches = () => {
        bgSwatches.textContent = "";
        for (const c of bgPresets) {
          const b = el("button", { type: "button", title: c, class: "pos-swatch-dot" + (bg.toUpperCase() === c ? " selected" : ""), onclick: () => { bg = c; syncPreview(); } });
          b.style.backgroundColor = c;
          bgSwatches.append(b);
        }
        bgSwatches.append(bgInput);
        fgSwatches.textContent = "";
        for (const c of txtPresets) {
          const b = el("button", { type: "button", title: c, class: "pos-swatch-dot" + (fg.toUpperCase() === c ? " selected" : ""), onclick: () => { fg = c; syncPreview(); } });
          b.style.backgroundColor = c;
          fgSwatches.append(b);
        }
        fgSwatches.append(fgInput);
      };
      bgInput.addEventListener("input", () => { bg = bgInput.value; syncPreview(); });
      fgInput.addEventListener("input", () => { fg = fgInput.value; syncPreview(); });
      renderSwatches();

      body.append(
        el("strong", { text: "Önizleme" }),
        preview,
        el("strong", { text: "Buton Rengi" }),
        bgSwatches,
        el("strong", { text: "Yazı Rengi" }),
        fgSwatches
      );
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Varsayılana Sıfırla", onclick: () => {
          delete p.bgColor; delete p.textColor;
          saveJson(PINNED_KEY, pos.pinned);
          renderProductGrid();
          close();
        } }),
        el("button", { class: "btn btn-primary", type: "button", text: "Uygula", onclick: () => {
          p.bgColor = bg; p.textColor = fg;
          saveJson(PINNED_KEY, pos.pinned);
          renderProductGrid();
          close();
        } })
      );
    });
  }

  function renderProductGrid() {
    const { $, el, money } = host();
    const PAGE_SIZE = 8;
    const grid = $("pos-prod-grid");
    grid.textContent = "";
    const filtered = pos.pinned.filter((p) => !pos.filterText || p.name.toLowerCase().includes(pos.filterText) || p.code.toLowerCase().includes(pos.filterText));
    const totalPages = Math.max(1, Math.ceil(filtered.length / PAGE_SIZE));
    if (pos.page > totalPages) pos.page = totalPages;
    if (pos.page < 1) pos.page = 1;

    $("pos-prod-count").textContent = `${pos.pinned.length} Ürün`;
    $("pos-design-banner").hidden = !pos.designMode;
    $("pos-design-btn").classList.toggle("active", pos.designMode);
    $("pos-design-lbl").textContent = pos.designMode ? "Kaydet & Çık" : "Dizayn Modu";

    const slice = filtered.slice((pos.page - 1) * PAGE_SIZE, pos.page * PAGE_SIZE);
    for (const p of slice) {
      const card = el("div", { class: "pos-prod-item" + (pos.designMode ? " is-design" : ""), tabindex: "0", role: "button" },
        el("div", { class: "pos-prod-top" },
          el("div", { class: "pos-prod-thumb", text: "📦" }),
          el("div", {},
            el("div", { class: "pos-prod-name", text: p.name }),
            el("div", { class: "pos-prod-code", text: p.code })
          )
        ),
        el("div", { class: "pos-prod-bottom" },
          el("span", { class: "pos-prod-code", text: p.unit || "ADET" }),
          el("span", { class: "pos-prod-price", text: "₺" + money.format(p.priceIncl || 0) })
        )
      );
      if (p.bgColor) card.style.backgroundColor = p.bgColor;
      if (p.textColor) card.style.color = p.textColor;

      const menuBtn = el("button", { class: "pos-prod-menu", type: "button", title: "Hızlı listeden kaldır", text: "⋮" });
      menuBtn.addEventListener("click", (ev) => {
        ev.stopPropagation();
        pos.pinned = pos.pinned.filter((x) => x.code !== p.code);
        saveJson(PINNED_KEY, pos.pinned);
        renderProductGrid();
      });
      card.append(menuBtn);
      if (pos.designMode) {
        card.draggable = true;
        card.addEventListener("dragstart", (ev) => {
          pos.dragCode = p.code;
          card.classList.add("is-dragging");
          if (ev.dataTransfer) { ev.dataTransfer.effectAllowed = "move"; ev.dataTransfer.setData("text/plain", p.code); }
        });
        card.addEventListener("dragend", () => {
          pos.dragCode = null;
          card.classList.remove("is-dragging");
          for (const elCard of grid.querySelectorAll(".is-drag-over")) elCard.classList.remove("is-drag-over");
        });
        card.addEventListener("dragover", (ev) => {
          if (!pos.dragCode || pos.dragCode === p.code) return;
          ev.preventDefault();
          card.classList.add("is-drag-over");
        });
        card.addEventListener("dragleave", () => card.classList.remove("is-drag-over"));
        card.addEventListener("drop", (ev) => {
          ev.preventDefault();
          card.classList.remove("is-drag-over");
          const fromCode = pos.dragCode || ev.dataTransfer?.getData("text/plain");
          if (!fromCode || fromCode === p.code) return;
          const fromIdx = pos.pinned.findIndex((x) => x.code === fromCode);
          const toIdx = pos.pinned.findIndex((x) => x.code === p.code);
          if (fromIdx < 0 || toIdx < 0) return;
          const [moved] = pos.pinned.splice(fromIdx, 1);
          pos.pinned.splice(toIdx, 0, moved);
          saveJson(PINNED_KEY, pos.pinned);
          renderProductGrid();
        });
      }
      card.addEventListener("click", () => {
        if (pos.designMode) openProductColorDialog(p);
        else addCartLine({ code: p.code, name: p.name, unit: p.unit || "ADET", vatRate: p.vatRate ?? 20, priceIncl: p.priceIncl || 0 });
      });
      grid.append(card);
    }

    const pager = $("pos-pager");
    pager.textContent = "";
    for (let i = 1; i <= totalPages; i++) {
      const pBtn = el("button", {
        type: "button",
        class: "pos-page-btn" + (i === pos.page ? " active" : ""),
        text: String(i),
        title: `Sayfa ${i}`,
        onclick: () => { pos.page = i; renderProductGrid(); },
      });
      if (pos.designMode) {
        pBtn.addEventListener("dragover", (ev) => { if (pos.dragCode) { ev.preventDefault(); pBtn.classList.add("active"); } });
        pBtn.addEventListener("drop", (ev) => {
          ev.preventDefault();
          const fromCode = pos.dragCode || ev.dataTransfer?.getData("text/plain");
          if (!fromCode) return;
          const fromIdx = pos.pinned.findIndex((x) => x.code === fromCode);
          if (fromIdx < 0) return;
          const [moved] = pos.pinned.splice(fromIdx, 1);
          const targetIdx = Math.min(pos.pinned.length, (i - 1) * PAGE_SIZE);
          pos.pinned.splice(targetIdx, 0, moved);
          pos.page = i;
          saveJson(PINNED_KEY, pos.pinned);
          renderProductGrid();
        });
      }
      pager.append(pBtn);
    }
  }

  function renderAll() {
    renderCart();
    renderSummaryOnly();
    renderHeldBadge();
    renderProductGrid();
  }

  function resetSale() {
    const { $ } = host();
    const cfg = getSettings();
    pos.lines = [];
    pos.discount = { type: "none", value: 0 };
    pos.receivedStr = "";
    pos.paidSplits = { cash: 0, card: 0, bank: 0 };
    pos.invoiceNo = "";
    if (cfg.defaultCustomer && cfg.defaultCustomer.code) {
      pos.customer = { code: cfg.defaultCustomer.code, name: cfg.defaultCustomer.name, isDefault: true };
      if ($("pos-cust-input")) $("pos-cust-input").value = pos.customer.name;
    }
    if ($("pos-received")) $("pos-received").value = "";
    if ($("pos-inv-no")) $("pos-inv-no").value = "";
    host().clear($("pos-alerts"));
    renderAll();
  }

  function holdCurrentSale() {
    const { $, alerts, clear } = host();
    const box = clear($("pos-alerts"));
    if (!pos.lines.length) { alerts(box, ["Sepet boşken beklemeye alınamaz."], "alert-warn"); return; }
    const held = loadJson(HELD_KEY, []);
    held.unshift({
      id: Date.now(),
      at: new Date().toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" }),
      customer: { ...pos.customer },
      invoiceNo: pos.invoiceNo,
      discount: { ...pos.discount },
      lines: pos.lines.map((l) => ({ ...l })),
    });
    saveJson(HELD_KEY, held.slice(0, 20));
    resetSale();
    alerts(box, ["Satış beklemeye alındı. Sağ üstteki 'Bekleyenler' butonundan geri çağırabilirsiniz."], "alert-ok");
  }

  function openModal(title, buildBody, buildFoot) {
    const { el } = host();
    const dlg = el("dialog", { class: "pos-dialog" });
    const close = () => { dlg.close(); dlg.remove(); };
    const head = el("div", { class: "pos-dlg-head" }, el("h3", { text: title }), el("button", { class: "btn btn-icon btn-ghost", type: "button", text: "✕", onclick: close }));
    const body = el("div", { class: "pos-dlg-body" });
    const foot = el("div", { class: "pos-dlg-foot" });
    buildBody(body, close);
    if (buildFoot) buildFoot(foot, close);
    dlg.append(head, body, foot);
    document.body.append(dlg);
    dlg.showModal();
    return { dlg, close };
  }

  function openHeldDialog() {
    const { el, money } = host();
    openModal("Bekleyen Satışlar", (body, close) => {
      const held = loadJson(HELD_KEY, []);
      if (!held.length) { body.append(el("p", { class: "muted", text: "Bekleyen satış yok." })); return; }
      for (const h of held) {
        const tot = round2(h.lines.reduce((a, l) => a + l.qty * l.priceIncl, 0));
        const row = el("div", { class: "pos-cart-row" },
          el("div", { class: "pos-cart-name" }, el("strong", { text: `${h.customer.name} · ₺${money.format(tot)}` }), el("small", { text: `${h.at} · ${h.lines.length} kalem` })),
          el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Geri Çağır", onclick: () => {
            pos.customer = h.customer;
            pos.invoiceNo = h.invoiceNo || "";
            pos.discount = h.discount || { type: "none", value: 0 };
            pos.lines = h.lines;
            host().$("pos-cust-input").value = pos.customer.name;
            host().$("pos-inv-no").value = pos.invoiceNo;
            saveJson(HELD_KEY, held.filter((x) => x.id !== h.id));
            close();
            renderAll();
          } }),
          el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sil", onclick: () => {
            saveJson(HELD_KEY, held.filter((x) => x.id !== h.id));
            close();
            renderHeldBadge();
          } })
        );
        body.append(row);
      }
    }, (foot, close) => foot.append(el("button", { class: "btn btn-ghost", type: "button", text: "Kapat", onclick: close })));
  }

  function openDiscountDialog() {
    const { el } = host();
    let mode = pos.discount.type === "amt" ? "amt" : "pct";
    let valIn;
    openModal("Toplu İskonto Uygula", (body) => {
      const sel = el("select", {}, el("option", { value: "pct", text: "Yüzde (%) İskonto" }), el("option", { value: "amt", text: "Tutar (₺) İskonto" }));
      sel.value = mode;
      sel.addEventListener("change", () => { mode = sel.value; });
      valIn = el("input", { type: "text", inputmode: "decimal", value: pos.discount.value > 0 ? String(pos.discount.value) : "", placeholder: "Örn: 10" });
      body.append(el("div", { class: "pos-form-grid" },
        el("label", {}, "İskonto Türü", sel),
        el("label", {}, "Değer", valIn)
      ));
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: close }),
        el("button", { class: "btn btn-primary", type: "button", text: "Uygula", onclick: () => {
          const v = parseTr(valIn.value);
          if (v !== null && v > 0) pos.discount = { type: mode, value: v };
          else pos.discount = { type: "none", value: 0 };
          close();
          renderAll();
        } })
      );
    });
  }

  function openSplitPaymentDialog() {
    const { el, money, alerts, clear, $ } = host();
    const t = calcTotals();
    if (!pos.lines.length) { alerts(clear($("pos-alerts")), ["Ödeme almak için sepete ürün ekleyin."], "alert-warn"); return; }
    let cIn, kIn, bIn;
    openModal(`Çoklu Ödeme (Toplam: ₺${money.format(t.grand)})`, (body) => {
      cIn = el("input", { type: "text", inputmode: "decimal", value: pos.paidSplits.cash > 0 ? money.format(pos.paidSplits.cash) : "" });
      kIn = el("input", { type: "text", inputmode: "decimal", value: pos.paidSplits.card > 0 ? money.format(pos.paidSplits.card) : "" });
      bIn = el("input", { type: "text", inputmode: "decimal", value: pos.paidSplits.bank > 0 ? money.format(pos.paidSplits.bank) : "" });
      body.append(el("div", { class: "pos-form-grid" },
        el("label", {}, "Nakit (₺)", cIn),
        el("label", {}, "Tek Çekim / POS (₺)", kIn),
        el("label", { class: "span2" }, "Havale / EFT (₺)", bIn)
      ));
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: close }),
        el("button", { class: "btn btn-primary", type: "button", text: "Ödemeyi Tamamla", onclick: async () => {
          const cash = Math.max(0, parseTr(cIn.value) ?? 0);
          const card = Math.max(0, parseTr(kIn.value) ?? 0);
          const bank = Math.max(0, parseTr(bIn.value) ?? 0);
          pos.paidSplits = { cash, card, bank };
          const totalPaid = round2(cash + card + bank);
          renderSummaryOnly();
          close();
          const closed = totalPaid >= t.grand;
          openSaleConfirmDialog(`Çoklu Ödeme (Nakit:${money.format(cash)} Kart:${money.format(card)} Havale:${money.format(bank)})`, closed);
        } })
      );
    });
  }

  function openNewCustomerDialog() {
    const { el, api, alerts, clear } = host();
    let nIn, taxIn, phoneIn, addrIn, msg, matchBox;
    openModal("Cari Ara / Yeni Cari Ekle (WOLVOX)", (body, close) => {
      msg = el("div");
      matchBox = el("div", { class: "pos-cart-list", hidden: true });
      nIn = el("input", { type: "text", placeholder: "Ad Soyad veya Firma Ünvanı (en az 2 harf yazınca WOLVOX'ta arar)" });
      taxIn = el("input", { type: "text", placeholder: "TCKN / VKN (opsiyonel)" });
      phoneIn = el("input", { type: "text", placeholder: "05xx xxx xx xx" });
      addrIn = el("input", { type: "text", placeholder: "Adres" });

      let tmr = null;
      const liveFind = (q) => {
        clearTimeout(tmr);
        if (q.length < 2) { matchBox.hidden = true; matchBox.textContent = ""; return; }
        tmr = setTimeout(async () => {
          try {
            const r = await api("/customers?q=" + encodeURIComponent(q));
            const items = Array.isArray(r) ? r : (r.items || []);
            matchBox.textContent = "";
            if (!items.length) {
              matchBox.hidden = false;
              matchBox.append(el("small", { class: "muted", text: "WOLVOX'ta eşleşen cari yok — aşağıdaki bilgilerle yeni açabilirsiniz." }));
              return;
            }
            matchBox.hidden = false;
            matchBox.append(el("small", { class: "muted", text: "WOLVOX'ta bulunan cariler (varsa buradan seçin):" }));
            for (const c of items.slice(0, 6)) {
              const pick = el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Seç", onclick: () => {
                pos.customer = { code: c.code, name: c.name, isDefault: false };
                host().$("pos-cust-input").value = c.name;
                close();
              } });
              matchBox.append(el("div", { class: "pos-cart-row" },
                el("div", { class: "pos-cart-name" }, el("strong", { text: c.name }), el("small", { text: [c.code, c.tax_number, c.phone].filter(Boolean).join(" · ") })),
                pick
              ));
            }
          } catch {}
        }, 220);
      };
      nIn.addEventListener("input", () => liveFind(nIn.value.trim()));
      taxIn.addEventListener("input", () => liveFind(taxIn.value.trim()));

      body.append(msg, el("div", { class: "pos-form-grid" },
        el("label", { class: "span2" }, "Cari Adı / Ünvan *", nIn),
        el("label", {}, "TC / Vergi No", taxIn),
        el("label", {}, "Telefon", phoneIn),
        el("label", { class: "span2" }, "Adres", addrIn)
      ), matchBox);
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: close }),
        el("button", { class: "btn btn-primary", type: "button", text: "Yoksa Yeni Cari Aç", onclick: async () => {
          clear(msg);
          const name = nIn.value.trim();
          if (!name) { alerts(msg, ["Cari adı zorunlu."], "alert-warn"); return; }
          try {
            const r = await api("/cards/customers", { method: "POST", body: {
              name, tax_number: taxIn.value.trim() || null, phone: phoneIn.value.trim() || null,
              address: addrIn.value.trim() || null, currency: "TRY",
            } });
            if (r.error_code) { alerts(msg, r.errors || ["Cari açılamadı."], "alert-error"); return; }
            pos.customer = { code: r.code || "", name, isDefault: false };
            host().$("pos-cust-input").value = name;
            close();
          } catch (e) { alerts(msg, [e.message], "alert-error"); }
        } })
      );
    });
  }

  function openNewStockDialog() {
    const { el, api, alerts, clear, money } = host();
    let nIn, bcIn, prIn, vatIn, msg, matchBox;
    openModal("Stok Ara / Yeni Stok Ekle (WOLVOX)", (body, close) => {
      msg = el("div");
      matchBox = el("div", { class: "pos-cart-list", hidden: true });
      nIn = el("input", { type: "text", placeholder: "Ürün adı yazın (WOLVOX'ta otomatik arar)" });
      bcIn = el("input", { type: "text", placeholder: "Barkod (opsiyonel)" });
      prIn = el("input", { type: "text", inputmode: "decimal", placeholder: "Örn: 30,00 (KDV Dahil)" });
      vatIn = el("select", {}, el("option", { value: "20", text: "%20" }), el("option", { value: "10", text: "%10" }), el("option", { value: "1", text: "%1" }), el("option", { value: "0", text: "%0" }));

      let tmr = null;
      const pinStock = async (s, alsoCart) => {
        let vat = s.vat_rate ?? 20;
        let pIncl = s.price_incl ?? (s.price_excl ? round2(s.price_excl * (1 + vat / 100)) : 0);
        if (!pIncl) {
          try {
            const pr = await api("/prices/lookup?code=" + encodeURIComponent(s.code));
            const pit = pr?.item || pr?.items?.[0];
            if (pit) { vat = pit.vat_percent ?? pit.vat_rate ?? vat; pIncl = Number(pit.price_incl || 0); }
          } catch {}
        }
        if (!pos.pinned.some((p) => p.code === s.code)) {
          pos.pinned.unshift({ code: s.code, name: s.name, unit: s.unit || "ADET", vatRate: vat, priceIncl: round2(pIncl) });
          saveJson(PINNED_KEY, pos.pinned);
          renderProductGrid();
        }
        if (alsoCart) addCartLine({ code: s.code, name: s.name, unit: s.unit || "ADET", vatRate: vat, priceIncl: round2(pIncl) });
        close();
      };

      const liveFind = (q) => {
        clearTimeout(tmr);
        if (q.length < 2) { matchBox.hidden = true; matchBox.textContent = ""; return; }
        tmr = setTimeout(async () => {
          try {
            const r = await api("/stocks?q=" + encodeURIComponent(q));
            const items = Array.isArray(r) ? r : (r.items || []);
            matchBox.textContent = "";
            if (!items.length) {
              matchBox.hidden = false;
              matchBox.append(el("small", { class: "muted", text: "WOLVOX'ta eşleşen stok yok — aşağıdaki bilgilerle yeni açabilirsiniz." }));
              return;
            }
            matchBox.hidden = false;
            matchBox.append(el("small", { class: "muted", text: "WOLVOX'ta bulunan ürünler (varsa buradan ekleyin):" }));
            for (const s of items.slice(0, 6)) {
              const vat = s.vat_rate ?? 20;
              const pIncl = s.price_incl ?? (s.price_excl ? round2(s.price_excl * (1 + vat / 100)) : 0);
              matchBox.append(el("div", { class: "pos-cart-row" },
                el("div", { class: "pos-cart-name" }, el("strong", { text: s.name }), el("small", { text: [s.code, pIncl > 0 ? "₺" + money.format(pIncl) : null].filter(Boolean).join(" · ") })),
                el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Listeye Ekle", onclick: () => pinStock(s, false) }),
                el("button", { class: "btn btn-primary btn-sm", type: "button", text: "+ Sepete", onclick: () => pinStock(s, true) })
              ));
            }
          } catch {}
        }, 220);
      };
      nIn.addEventListener("input", () => liveFind(nIn.value.trim()));
      bcIn.addEventListener("input", () => liveFind(bcIn.value.trim()));

      body.append(msg, el("div", { class: "pos-form-grid" },
        el("label", { class: "span2" }, "Ürün Adı *", nIn),
        el("label", {}, "Barkod", bcIn),
        el("label", {}, "KDV Oranı", vatIn),
        el("label", { class: "span2" }, "Satış Fiyatı (KDV Dahil ₺) *", prIn)
      ), matchBox);
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: close }),
        el("button", { class: "btn btn-primary", type: "button", text: "Yoksa Yeni Stok Aç", onclick: async () => {
          clear(msg);
          const name = nIn.value.trim();
          const priceIncl = parseTr(prIn.value);
          const vat = Number(vatIn.value || 20);
          if (!name || priceIncl === null || priceIncl < 0) { alerts(msg, ["Ürün adı ve geçerli satış fiyatı girin."], "alert-warn"); return; }
          const priceExcl = round2(priceIncl / (1 + vat / 100));
          try {
            const r = await api("/cards/stocks", { method: "POST", body: {
              name, barcode: bcIn.value.trim() || null, unit: "ADET", vat_rate: vat,
              price_excl_vat: priceExcl, price_currency: "TRY", web_visible: true,
            } });
            if (r.error_code) { alerts(msg, r.errors || ["Stok açılamadı."], "alert-error"); return; }
            if (r.code) {
              pos.pinned.unshift({ code: r.code, name, unit: "ADET", vatRate: vat, priceIncl });
              saveJson(PINNED_KEY, pos.pinned);
              renderProductGrid();
            }
            close();
          } catch (e) { alerts(msg, [e.message], "alert-error"); }
        } })
      );
    });
  }

  function openAssignDialog() {
    const { el, api, money } = host();
    openModal("Hızlı Listeye Ürün Ata", (body) => {
      const qIn = el("input", { type: "search", placeholder: "Stok adı veya kodu ile ara..." });
      const resBox = el("div", { class: "pos-cart-list pos-modal-results" });
      let findSeq = 0;
      const doFind = async (q) => {
        const seq = ++findSeq;
        if (!resBox.children.length) resBox.textContent = "Aranıyor…";
        else resBox.classList.add("is-loading");
        try {
          const r = q.length >= 2
            ? await api("/stocks?q=" + encodeURIComponent(q))
            : await api("/stocks/list?page=1&size=25" + (q ? "&q=" + encodeURIComponent(q) : ""));
          if (seq !== findSeq) return;
          const items = Array.isArray(r) ? r : (r.items || []);
          resBox.classList.remove("is-loading");
          resBox.textContent = "";
          if (!items.length) { resBox.append(el("small", { class: "muted", text: "Eşleşen ürün bulunamadı." })); return; }
          for (const s of items) {
            let isPinned = pos.pinned.some((p) => p.code === s.code);
            const vat = s.vat_rate ?? 20;
            const pIncl = s.price_incl ?? (s.price_excl ? round2(s.price_excl * (1 + vat / 100)) : 0);
            const btn = el("button", { class: "btn btn-sm " + (isPinned ? "btn-ghost" : "btn-primary"), type: "button", text: isPinned ? "Kaldır" : "Ata" });
            btn.addEventListener("click", async () => {
              if (isPinned) {
                pos.pinned = pos.pinned.filter((p) => p.code !== s.code);
                saveJson(PINNED_KEY, pos.pinned);
                renderProductGrid();
                isPinned = false;
                btn.textContent = "Ata";
                btn.className = "btn btn-sm btn-primary";
              } else {
                let realPrice = pIncl;
                let realVat = vat;
                if (!realPrice) {
                  try {
                    const pr = await api("/prices/lookup?code=" + encodeURIComponent(s.code));
                    const pit = pr?.item || pr?.items?.[0];
                    if (pit) {
                      realVat = pit.vat_percent ?? pit.vat_rate ?? realVat;
                      realPrice = Number(pit.price_incl || 0);
                      if (pit.currency && pit.currency !== "TL" && pit.currency !== "TRY" && pos.usdRate > 0) {
                        realPrice = round2(realPrice * pos.usdRate);
                      }
                    }
                  } catch {}
                }
                pos.pinned.push({ code: s.code, name: s.name || s.code, unit: s.unit || "ADET", vatRate: realVat, priceIncl: round2(realPrice) });
                saveJson(PINNED_KEY, pos.pinned);
                renderProductGrid();
                isPinned = true;
                btn.textContent = "Kaldır";
                btn.className = "btn btn-sm btn-ghost";
              }
            });
            resBox.append(el("div", { class: "pos-cart-row" },
              el("div", { class: "pos-cart-name" }, el("strong", { text: s.name || s.code }), el("small", { text: [s.code, pIncl > 0 ? "₺" + money.format(pIncl) : null].filter(Boolean).join(" · ") })),
              btn
            ));
          }
        } catch {
          if (seq !== findSeq) return;
          resBox.classList.remove("is-loading");
          resBox.textContent = "Liste alınamadı.";
        }
      };
      let tmr = null;
      qIn.addEventListener("input", () => { clearTimeout(tmr); tmr = setTimeout(() => doFind(qIn.value.trim()), 280); });
      body.append(qIn, resBox);
      doFind("");
    }, (foot, close) => foot.append(el("button", { class: "btn btn-ghost", type: "button", text: "Kapat", onclick: close })));
  }

  function openCatalogDialog() {
    const { el, api } = host();
    openModal("Ürün Bul", (body, close) => {
      const qIn = el("input", { type: "search", placeholder: "Ürün adı, kodu veya barkod..." });
      const resBox = el("div", { class: "pos-cart-list pos-modal-results" });
      let findSeq = 0;
      const doFind = async (q) => {
        const seq = ++findSeq;
        if (!resBox.children.length) resBox.textContent = "Yükleniyor…";
        else resBox.classList.add("is-loading");
        try {
          const r = q.length >= 2
            ? await api("/stocks?q=" + encodeURIComponent(q))
            : await api("/stocks/list?page=1&size=25" + (q ? "&q=" + encodeURIComponent(q) : ""));
          if (seq !== findSeq) return;
          const items = Array.isArray(r) ? r : (r.items || []);
          resBox.classList.remove("is-loading");
          resBox.textContent = "";
          if (!items.length) { resBox.append(el("small", { class: "muted", text: "Eşleşen ürün bulunamadı." })); return; }
          for (const s of items) {
            const addBtn = el("button", { class: "btn btn-primary btn-sm", type: "button", text: "+ Sepete Ekle", onclick: async () => { await addStockToCart(s); close(); } });
            resBox.append(el("div", { class: "pos-cart-row" },
              el("div", { class: "pos-cart-name" }, el("strong", { text: s.name || s.code }), el("small", { text: s.code })),
              addBtn
            ));
          }
        } catch {
          if (seq !== findSeq) return;
          resBox.classList.remove("is-loading");
          resBox.textContent = "Ürünler alınamadı.";
        }
      };
      let tmr = null;
      qIn.addEventListener("input", () => { clearTimeout(tmr); tmr = setTimeout(() => doFind(qIn.value.trim()), 280); });
      body.append(qIn, resBox);
      doFind("");
    }, (foot, close) => foot.append(el("button", { class: "btn btn-ghost", type: "button", text: "Kapat", onclick: close })));
  }

  async function transferToInvoice() {
    const { $, api, alerts, clear, transferPosToInvoice } = host();
    const box = clear($("pos-alerts"));
    if (!pos.lines.length) { alerts(box, ["Faturaya aktarmak için sepete en az 1 ürün ekleyin."], "alert-warn"); return; }

    let custCode = pos.customer.code;
    if (!custCode && pos.customer.name) {
      try {
        const cr = await api("/customers?q=" + encodeURIComponent(pos.customer.name));
        const cItems = Array.isArray(cr) ? cr : (cr.items || []);
        if (cItems.length > 0) custCode = cItems[0].code;
      } catch {}
    }

    const cfg = getSettings();
    const t = calcTotals();
    const ratio = t.sub > 0 ? t.grand / t.sub : 1;
    const lines = pos.lines.map((l) => ({
      stock_code: l.code,
      quantity: l.qty,
      price: Math.round(lineGrossUnit(l, cfg) * ratio * 10000) / 10000,
      vat_rate: l.vatRate,
    }));
    const note = pos.invoiceNo ? `Hızlı Satış · Belge No: ${pos.invoiceNo}` : "Hızlı Satış";

    const btn = $("pos-to-invoice-btn");
    if (btn) btn.disabled = true;
    try {
      const ok = await transferPosToInvoice({ customer_code: custCode, lines, note }, (errs) => alerts(box, errs, "alert-error"));
      if (ok) resetSale();
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  function activePrinterLabel(cfg) {
    if (cfg.printerMode === "network") {
      const p = cfg.networkPrinters.find((x) => x.id === cfg.defaultNetworkId);
      if (p) return `Ağ Yazıcısı: ${p.name} (${p.ip}:${p.port || 9100})`;
    }
    if (cfg.printerMode === "usb") {
      const u = cfg.usbPrinters.find((x) => x.id === cfg.defaultUsbId);
      if (u) return `USB Yazıcı: ${u.name}`;
    }
    return "Tarayıcı / Sistem Yazıcısı";
  }

  function openSaleConfirmDialog(methodLabel, closed) {
    const { $, el, money, alerts, clear } = host();
    if (!pos.lines.length) { alerts(clear($("pos-alerts")), ["Satışı tamamlamak için sepete en az 1 ürün ekleyin."], "alert-warn"); return; }
    const t = calcTotals();
    const cfg = getSettings();
    openModal("Adisyon / Satış Onayı", (body) => {
      body.append(
        el("div", { class: "pos-confirm-summary" },
          el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Cari" }), el("strong", { text: pos.customer.name || "Peşin Satışlar" })),
          el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Ödeme Türü" }), el("strong", { text: methodLabel })),
          el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Kasa" }), el("strong", { text: pos.kasa || "Varsayılan Kasa" })),
          el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Kalem Sayısı" }), el("strong", { text: `${pos.lines.length} kalem` })),
          el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Yazıcı / Format" }), el("strong", { text: `${activePrinterLabel(cfg)} · ${cfg.paperFormat}` })),
          t.change > 0 ? el("div", { class: "pos-confirm-row" }, el("span", { class: "muted", text: "Para Üstü" }), el("strong", { text: "₺" + money.format(t.change) })) : null,
          el("div", { class: "pos-confirm-row pos-confirm-total" }, el("span", { text: "Genel Toplam" }), el("span", { text: "₺" + money.format(t.grand) }))
        ),
        el("small", { class: "muted", text: "Satışı yalnızca kaydetmek için 'Satışı Tamamla', kaydedip adisyon fişi basmak için 'Satış Yazdır' seçeneğini kullanın." })
      );
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-ghost", type: "button", text: "Vazgeç", onclick: close }),
        el("button", { class: "btn btn-soft", type: "button", text: "Faturaya Aktar", onclick: async () => { close(); await transferToInvoice(); } }),
        el("button", { class: "btn btn-soft", type: "button", text: "Satışı Tamamla", onclick: async () => { close(); await submitSale(methodLabel, closed, false); } }),
        el("button", { class: "btn btn-primary", type: "button", text: "Satış Yazdır", onclick: async () => { close(); await submitSale(methodLabel, closed, true); } })
      );
    });
  }

  async function submitSale(methodLabel, closed, shouldPrint) {
    const { $, api, alerts, clear, money, newClientId, el } = host();
    const box = clear($("pos-alerts"));
    if (pos.busy) return;
    if (!pos.lines.length) { alerts(box, ["Satışı tamamlamak için sepete en az 1 ürün ekleyin."], "alert-warn"); return; }

    let custCode = pos.customer.code;
    if (!custCode) {
      try {
        const cr = await api("/customers?q=" + encodeURIComponent(pos.customer.name || "Peşin"));
        const cItems = Array.isArray(cr) ? cr : (cr.items || []);
        if (cItems.length > 0) {
          custCode = cItems[0].code;
          pos.customer = { code: custCode, name: cItems[0].name, isDefault: true };
          $("pos-cust-input").value = cItems[0].name;
        }
      } catch {}
    }
    if (!custCode) {
      alerts(box, ["Lütfen üstteki alandan geçerli bir Cari seçin (veya + ile yeni cari açın)."], "alert-warn");
      return;
    }

    const t = calcTotals();
    if (closed && pos.paidSplits.cash + pos.paidSplits.card + pos.paidSplits.bank === 0) {
      if (methodLabel === "Nakit") pos.paidSplits.cash = t.grand;
      else if (methodLabel === "Tek Çekim") pos.paidSplits.card = t.grand;
      else if (methodLabel === "Havale") pos.paidSplits.bank = t.grand;
      renderSummaryOnly();
    }

    const cfg = getSettings();
    const ratio = t.sub > 0 ? t.grand / t.sub : 1;
    const lines = pos.lines.map((l) => ({
      stock_code: l.code,
      quantity: l.qty,
      price: Math.round(lineGrossUnit(l, cfg) * ratio * 10000) / 10000,
      vat_rate: l.vatRate,
      price_includes_vat: true,
    }));
    const exactGrand = round2(lines.reduce((a, x) => a + x.quantity * x.price, 0));

    const noteParts = [`Hızlı Satış (${methodLabel})`];
    if (pos.kasa) noteParts.push(`Kasa: ${pos.kasa}`);
    if (pos.invoiceNo) noteParts.push(`Belge No: ${pos.invoiceNo}`);

    const draft = {
      client_id: newClientId(),
      customer_code: custCode,
      closed: !!closed,
      note: noteParts.join(" · "),
      price_currency: "TRY",
      document_currency: "TRY",
      exchange_rate: pos.usdRate > 0 ? pos.usdRate : null,
      accept_rate: true,
      send_to_edm: false,
      expected_grand_total: exactGrand,
      lines,
    };

    pos.busy = true;
    try {
      const prev = await api("/preview", { method: "POST", body: draft });
      if (prev.error_code) { alerts(box, prev.errors || ["Satış önizlemesi başarısız."], "alert-error"); return; }
      const res = await api("/invoices", { method: "POST", body: draft });
      if (res.error_code) { alerts(box, res.errors || ["Satış kaydedilemedi."], "alert-error"); return; }

      const snapshot = {
        customer: pos.customer.name,
        method: methodLabel,
        kasa: pos.kasa || "",
        invoiceNo: res.invoice_no || pos.invoiceNo || res.external_id || "—",
        total: t.grand,
        received: t.received,
        change: t.change,
        lines: pos.lines.map((l) => ({ ...l })),
      };
      resetSale();
      const printBtn = el("button", { class: "btn btn-soft btn-sm", type: "button", text: "Adisyon Fişi Yazdır", onclick: () => printReceipt(snapshot) });
      box.append(el("div", { class: "alert alert-ok" },
        el("div", {}, el("strong", { text: `Satış tamamlandı (${snapshot.method}) · Belge: ${snapshot.invoiceNo} · Toplam: ₺${money.format(snapshot.total)}` })),
        printBtn
      ));
      if (shouldPrint || cfg.autoPrint) await printReceipt(snapshot);
    } catch (e) {
      alerts(box, [e.message], "alert-error");
    } finally { pos.busy = false; }
  }

  function buildReceiptElement(s, cfg) {
    const { el, money } = host();
    const r = cfg.receipt;
    const fsMap = { small: "11px", normal: "12px", large: "14px" };
    const paper = el("div", { class: `pos-rcpt-paper fmt-${cfg.paperFormat}` });
    paper.style.fontSize = fsMap[cfg.fontSize] || "12px";

    const head = el("div", { class: "pos-rcpt-head" },
      el("strong", { text: r.title || "MilaERP" }),
      ...(r.subtitle ? r.subtitle.split("\n").map((ln) => el("div", { text: ln })) : [])
    );
    paper.append(head);

    const meta = el("div", { class: "pos-rcpt-meta" });
    if (r.showDate) meta.append(el("div", { text: "Tarih: " + new Date().toLocaleString("tr-TR") }));
    if (r.showDocNo) meta.append(el("div", { text: "Fiş / Belge No: " + s.invoiceNo }));
    if (r.showCustomer) meta.append(el("div", { text: "Cari: " + s.customer }));
    if (r.showPayment) meta.append(el("div", { text: "Ödeme: " + s.method + (s.kasa ? " · Kasa: " + s.kasa : "") }));
    if (meta.children.length) paper.append(meta);

    if (cfg.paperFormat === "80mm") {
      for (const l of s.lines) {
        paper.append(el("div", { class: "pos-rcpt-line" },
          el("span", { text: `${l.name} (${l.qty}x${r.showVat ? " %" + l.vatRate : ""})` }),
          el("span", { text: "₺" + money.format(round2(l.qty * lineGrossUnit(l, cfg))) })
        ));
      }
    } else {
      const tbl = el("table", { class: "pos-rcpt-table" },
        el("thead", {}, el("tr", {},
          el("th", { text: "Ürün" }),
          el("th", { class: "num", text: "Miktar" }),
          r.showVat ? el("th", { class: "num", text: "KDV" }) : null,
          el("th", { class: "num", text: "Birim Fiyat" }),
          el("th", { class: "num", text: "Tutar" })
        )),
        el("tbody", {}, ...s.lines.map((l) => {
          const gross = lineGrossUnit(l, cfg);
          return el("tr", {},
            el("td", { text: l.name }),
            el("td", { class: "num", text: String(l.qty) }),
            r.showVat ? el("td", { class: "num", text: "%" + l.vatRate }) : null,
            el("td", { class: "num", text: "₺" + money.format(gross) }),
            el("td", { class: "num", text: "₺" + money.format(round2(l.qty * gross)) })
          );
        }))
      );
      paper.append(tbl);
    }

    paper.append(el("div", { class: "pos-rcpt-tot pos-rcpt-line" }, el("span", { text: "GENEL TOPLAM" }), el("span", { text: "₺" + money.format(s.total) })));
    if (r.showChange && s.received > 0) {
      paper.append(
        el("div", { class: "pos-rcpt-line" }, el("span", { text: "Alınan Tutar" }), el("span", { text: "₺" + money.format(s.received) })),
        el("div", { class: "pos-rcpt-line" }, el("span", { text: "Para Üstü" }), el("span", { text: "₺" + money.format(s.change || 0) }))
      );
    }
    if (r.footer) paper.append(el("div", { class: "pos-rcpt-foot", text: r.footer }));
    return paper;
  }

  function buildEscPosText(s, cfg) {
    const { money } = host();
    const r = cfg.receipt;
    const padLine = (l, v) => `${String(l).slice(0, 28).padEnd(28, " ")} ${String(v).padStart(11, " ")}`;
    const out = [
      "========================================",
      (r.title || "MilaERP").toUpperCase(),
      ...(r.subtitle ? r.subtitle.split("\n") : []),
      "----------------------------------------",
    ];
    if (r.showDate) out.push("Tarih: " + new Date().toLocaleString("tr-TR"));
    if (r.showDocNo) out.push("Belge: " + s.invoiceNo);
    if (r.showCustomer) out.push("Cari : " + s.customer);
    if (r.showPayment) out.push("Odeme: " + s.method);
    out.push("----------------------------------------");
    for (const l of s.lines) {
      out.push(padLine(`${l.name} (${l.qty}x)`, money.format(round2(l.qty * lineGrossUnit(l, cfg))) + " TL"));
    }
    out.push("----------------------------------------");
    out.push(padLine("GENEL TOPLAM", money.format(s.total) + " TL"));
    if (r.showChange && s.received > 0) {
      out.push(padLine("Alinan", money.format(s.received) + " TL"));
      out.push(padLine("Para Ustu", money.format(s.change || 0) + " TL"));
    }
    if (r.footer) out.push("", r.footer);
    out.push("", "", "\x1D\x56\x41\x10"); // ESC/POS kesme komutu
    return out.join("\n");
  }

  function applyPrintPageSize(fmt) {
    let st = document.getElementById("pos-print-page-style");
    if (!st) { st = document.createElement("style"); st.id = "pos-print-page-style"; document.head.appendChild(st); }
    if (fmt === "A4") st.textContent = "@page { size: A4 portrait; margin: 14mm; }";
    else if (fmt === "A5") st.textContent = "@page { size: A5 portrait; margin: 10mm; }";
    else st.textContent = "@page { size: 80mm auto; margin: 2mm; }";
  }

  async function printReceipt(s) {
    const { $, alerts, clear } = host();
    const cfg = getSettings();

    // 1) Ethernet IP Ağ Yazıcısı (Köprü URL tanımlıysa doğrudan TCP/9100 köprüsüne gönder)
    if (cfg.printerMode === "network") {
      const p = cfg.networkPrinters.find((x) => x.id === cfg.defaultNetworkId);
      if (p && p.bridgeUrl) {
        try {
          const resp = await fetch(p.bridgeUrl, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ ip: p.ip, port: Number(p.port || 9100), format: cfg.paperFormat, text: buildEscPosText(s, cfg), receipt: s }),
          });
          if (resp.ok) return;
        } catch {}
      }
    }

    // 2) USB Yazıcı (WebUSB üzerinden eşleştirilmiş yazıcı varsa ESC/POS gönder)
    if (cfg.printerMode === "usb" && navigator.usb) {
      const u = cfg.usbPrinters.find((x) => x.id === cfg.defaultUsbId);
      if (u) {
        try {
          const devs = await navigator.usb.getDevices();
          const dev = devs.find((d) => d.vendorId === u.vendorId && d.productId === u.productId);
          if (dev) {
            await dev.open();
            if (!dev.configuration) await dev.selectConfiguration(1);
            const iface = dev.configuration.interfaces[0];
            await dev.claimInterface(iface.interfaceNumber);
            const ep = iface.alternate.endpoints.find((e) => e.direction === "out");
            if (ep) {
              const bytes = new TextEncoder().encode("\x1B\x40" + buildEscPosText(s, cfg));
              await dev.transferOut(ep.endpointNumber, bytes);
              await dev.close();
              return;
            }
          }
        } catch (e) {
          alerts(clear($("pos-alerts")), ["USB yazıcıya doğrudan erişilemedi (" + (e.message || "bağlantı yok") + "); sistem yazdırma penceresi açılıyor."], "alert-warn");
        }
      }
    }

    // 3) Tarayıcı / Sistem Yazıcısı (80mm, A5 veya A4 sayfa düzeniyle)
    applyPrintPageSize(cfg.paperFormat);
    const box = $("pos-receipt-print");
    box.textContent = "";
    box.append(buildReceiptElement(s, cfg));
    document.body.classList.add("pos-printing");
    window.print();
    setTimeout(() => document.body.classList.remove("pos-printing"), 450);
  }

  function openPosSettingsDialog() {
    const { el } = host();
    const cfg = getSettings();
    let tab = "printer";
    const sampleReceipt = {
      customer: pos.customer.name || "Peşin Satışlar",
      method: "Nakit",
      kasa: pos.kasa || "Merkez Kasa",
      invoiceNo: pos.invoiceNo || "HS-ORNEK-001",
      total: 150,
      received: 200,
      change: 50,
      lines: [
        { name: "Örnek Ürün A", qty: 2, vatRate: 20, priceIncl: 50 },
        { name: "Örnek Ürün B", qty: 1, vatRate: 10, priceIncl: 50 },
      ],
    };

    openModal("Hızlı Satış Ayarları", (body) => {
      const tabsBar = el("div", { class: "pos-tabs" });
      const content = el("div");

      const renderTabs = () => {
        tabsBar.textContent = "";
        [["printer", "Genel & Yazıcı"], ["design", "Fiş Tasarımı"], ["preview", "Canlı Önizleme"]].forEach(([k, lbl]) => {
          tabsBar.append(el("button", { class: "pos-tab-btn" + (tab === k ? " active" : ""), type: "button", text: lbl, onclick: () => { tab = k; renderTabs(); renderContent(); } }));
        });
      };

      const renderContent = () => {
        content.textContent = "";
        if (tab === "printer") {
          // Varsayılan Cari Seçimi (WOLVOX)
          const defCustCur = el("div", { class: "pos-cart-row" });
          const renderDefCust = () => {
            defCustCur.textContent = "";
            defCustCur.append(
              el("div", { class: "pos-cart-name" },
                el("strong", { text: cfg.defaultCustomer ? cfg.defaultCustomer.name : "Otomatik (Peşin Satışlar)" }),
                el("small", { text: cfg.defaultCustomer ? cfg.defaultCustomer.code : "WOLVOX'ta 'Peşin' carisi aranır" })
              ),
              cfg.defaultCustomer ? el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Temizle", onclick: () => {
                cfg.defaultCustomer = null;
                saveSettings(cfg);
                renderDefCust();
              } }) : null
            );
          };
          renderDefCust();

          const defCustSearch = el("input", { type: "search", placeholder: "WOLVOX'tan varsayılan cari ara (ad / kod)..." });
          const defCustList = el("div", { class: "pos-cart-list", hidden: true });
          let defCustSeq = 0, defCustTmr = null;
          const findDefCust = async (q) => {
            const seq = ++defCustSeq;
            try {
              const r = q.length >= 2
                ? await host().api("/customers?q=" + encodeURIComponent(q))
                : await host().api("/customers/list?page=1&size=10" + (q ? "&q=" + encodeURIComponent(q) : ""));
              if (seq !== defCustSeq) return;
              const items = Array.isArray(r) ? r : (r.items || []);
              defCustList.textContent = "";
              defCustList.hidden = false;
              if (!items.length) { defCustList.append(el("small", { class: "muted", text: "Cari bulunamadı." })); return; }
              for (const c of items.slice(0, 8)) {
                defCustList.append(el("div", { class: "pos-cart-row" },
                  el("div", { class: "pos-cart-name" }, el("strong", { text: c.name || c.code }), el("small", { text: c.code })),
                  el("button", { class: "btn btn-primary btn-sm", type: "button", text: "Varsayılan Yap", onclick: () => {
                    cfg.defaultCustomer = { code: c.code, name: c.name || c.code };
                    saveSettings(cfg);
                    if (pos.customer.isDefault || !pos.customer.code) {
                      pos.customer = { code: c.code, name: c.name || c.code, isDefault: true };
                      if (host().$("pos-cust-input")) host().$("pos-cust-input").value = pos.customer.name;
                    }
                    defCustList.hidden = true;
                    defCustSearch.value = "";
                    renderDefCust();
                  } })
                ));
              }
            } catch {}
          };
          defCustSearch.addEventListener("input", () => { clearTimeout(defCustTmr); defCustTmr = setTimeout(() => findDefCust(defCustSearch.value.trim()), 240); });
          defCustSearch.addEventListener("focus", () => findDefCust(defCustSearch.value.trim()));

          const modeSel = el("select", {},
            el("option", { value: "browser", text: "Tarayıcı / Sistem Yazıcısı (Önerilen)" }),
            el("option", { value: "network", text: "Ethernet IP Ağ Yazıcısı" }),
            el("option", { value: "usb", text: "USB Yazıcı (WebUSB)" })
          );
          modeSel.value = cfg.printerMode;
          modeSel.addEventListener("change", () => { cfg.printerMode = modeSel.value; saveSettings(cfg); renderContent(); });

          const fmtSel = el("select", {},
            el("option", { value: "80mm", text: "80mm Termal Fiş (Varsayılan)" }),
            el("option", { value: "A5", text: "A5 Adisyon / Fatura" }),
            el("option", { value: "A4", text: "A4 Tam Sayfa Adisyon / Fatura" })
          );
          fmtSel.value = cfg.paperFormat;
          fmtSel.addEventListener("change", () => { cfg.paperFormat = fmtSel.value; saveSettings(cfg); });

          const fsSel = el("select", {},
            el("option", { value: "small", text: "Küçük" }),
            el("option", { value: "normal", text: "Normal" }),
            el("option", { value: "large", text: "Büyük" })
          );
          fsSel.value = cfg.fontSize;
          fsSel.addEventListener("change", () => { cfg.fontSize = fsSel.value; saveSettings(cfg); });

          const vatSel = el("select", {},
            el("option", { value: "incl", text: "KDV Dahil (Fiyatlara KDV dahil hesapla)" }),
            el("option", { value: "excl", text: "KDV Hariç (Fiyatların üzerine +KDV ekle)" })
          );
          vatSel.value = cfg.vatMode || "incl";
          vatSel.addEventListener("change", () => { cfg.vatMode = vatSel.value; saveSettings(cfg); renderAll(); });

          content.append(
            el("div", { class: "pos-def-cust-box" },
              el("strong", { text: "Varsayılan Cari (WOLVOX)" }),
              defCustCur,
              defCustSearch,
              defCustList
            ),
            el("div", { class: "pos-form-grid" },
            el("label", { class: "span2" }, "KDV Hesaplama Yöntemi", vatSel),
            el("label", { class: "span2" }, "Yazdırma Yöntemi", modeSel),
            el("label", {}, "Kağıt Formatı", fmtSel),
            el("label", {}, "Yazı Boyutu", fsSel)
          ));

          // Ethernet IP Ağ Yazıcıları
          const netList = el("div", { class: "pos-cart-list", style: "margin-top:.6rem;" });
          const renderNet = () => {
            netList.textContent = "";
            for (const p of cfg.networkPrinters) {
              const isDef = cfg.defaultNetworkId === p.id && cfg.printerMode === "network";
              netList.append(el("div", { class: "pos-cart-row" },
                el("div", { class: "pos-cart-name" }, el("strong", { text: p.name }), el("small", { text: `${p.ip}:${p.port || 9100}${p.bridgeUrl ? " · Köprü: " + p.bridgeUrl : ""}` })),
                el("button", { class: "btn btn-sm " + (isDef ? "btn-primary" : "btn-soft"), type: "button", text: isDef ? "Varsayılan ✓" : "Varsayılan Yap", onclick: () => {
                  cfg.printerMode = "network"; cfg.defaultNetworkId = p.id; saveSettings(cfg); renderContent();
                } }),
                el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sil", onclick: () => {
                  cfg.networkPrinters = cfg.networkPrinters.filter((x) => x.id !== p.id);
                  if (cfg.defaultNetworkId === p.id) cfg.defaultNetworkId = "";
                  saveSettings(cfg); renderNet();
                } })
              ));
            }
          };
          renderNet();

          const npName = el("input", { type: "text", placeholder: "Yazıcı Adı (Örn: Kasa Termal)" });
          const npIp = el("input", { type: "text", placeholder: "IP Adresi (Örn: 192.168.1.50)" });
          const npPort = el("input", { type: "text", value: "9100", placeholder: "Port (9100)" });
          const npBridge = el("input", { type: "text", placeholder: "Yerel Köprü URL (Opsiyonel: http://localhost:9191/print)" });
          const addNetBtn = el("button", { class: "btn btn-soft btn-sm", type: "button", text: "+ IP Yazıcı Ekle", onclick: () => {
            if (!npName.value.trim() || !npIp.value.trim()) return;
            const id = "net-" + Date.now();
            cfg.networkPrinters.push({ id, name: npName.value.trim(), ip: npIp.value.trim(), port: npPort.value.trim() || "9100", bridgeUrl: npBridge.value.trim() });
            if (!cfg.defaultNetworkId) cfg.defaultNetworkId = id;
            saveSettings(cfg);
            npName.value = ""; npIp.value = "";
            renderNet();
          } });

          content.append(
            el("hr", { style: "border:0;border-top:1px solid var(--border);margin:.7rem 0;" }),
            el("strong", { text: "Ethernet IP Ağ Yazıcıları" }),
            netList,
            el("div", { class: "pos-form-grid", style: "margin-top:.45rem;" },
              el("label", {}, "Ad", npName),
              el("label", {}, "IP Adresi", npIp),
              el("label", {}, "Port", npPort),
              el("label", {}, "Print Bridge URL (opsiyonel)", npBridge)
            ),
            el("div", { style: "margin-top:.4rem;" }, addNetBtn)
          );

          // USB Yazıcılar
          const usbList = el("div", { class: "pos-cart-list", style: "margin-top:.5rem;" });
          const renderUsb = () => {
            usbList.textContent = "";
            for (const u of cfg.usbPrinters) {
              const isDef = cfg.defaultUsbId === u.id && cfg.printerMode === "usb";
              usbList.append(el("div", { class: "pos-cart-row" },
                el("div", { class: "pos-cart-name" }, el("strong", { text: u.name }), el("small", { text: `VID:${u.vendorId} PID:${u.productId}` })),
                el("button", { class: "btn btn-sm " + (isDef ? "btn-primary" : "btn-soft"), type: "button", text: isDef ? "Varsayılan ✓" : "Varsayılan Yap", onclick: () => {
                  cfg.printerMode = "usb"; cfg.defaultUsbId = u.id; saveSettings(cfg); renderContent();
                } }),
                el("button", { class: "btn btn-ghost btn-sm", type: "button", text: "Sil", onclick: () => {
                  cfg.usbPrinters = cfg.usbPrinters.filter((x) => x.id !== u.id);
                  if (cfg.defaultUsbId === u.id) cfg.defaultUsbId = "";
                  saveSettings(cfg); renderUsb();
                } })
              ));
            }
          };
          renderUsb();

          const addUsbBtn = el("button", { class: "btn btn-soft btn-sm", type: "button", text: "+ USB Yazıcı Seç / Bağla", onclick: async () => {
            if (!navigator.usb) { alert("Bu tarayıcı WebUSB desteklemiyor; 'Tarayıcı / Sistem Yazıcısı' modunu kullanabilirsiniz."); return; }
            try {
              const dev = await navigator.usb.requestDevice({ filters: [] });
              const id = `usb-${dev.vendorId}-${dev.productId}`;
              if (!cfg.usbPrinters.some((x) => x.id === id)) {
                cfg.usbPrinters.push({ id, name: dev.productName || "USB Termal Yazıcı", vendorId: dev.vendorId, productId: dev.productId });
              }
              cfg.printerMode = "usb"; cfg.defaultUsbId = id;
              saveSettings(cfg); renderContent();
            } catch {}
          } });

          content.append(
            el("hr", { style: "border:0;border-top:1px solid var(--border);margin:.7rem 0;" }),
            el("strong", { text: "USB Yazıcılar" }),
            usbList,
            el("div", { style: "margin-top:.4rem;" }, addUsbBtn)
          );
        } else if (tab === "design") {
          const r = cfg.receipt;
          const tIn = el("input", { type: "text", value: r.title });
          tIn.addEventListener("input", () => { r.title = tIn.value; saveSettings(cfg); });
          const subIn = el("input", { type: "text", value: r.subtitle, placeholder: "Alt başlık / Telefon / Adres" });
          subIn.addEventListener("input", () => { r.subtitle = subIn.value; saveSettings(cfg); });
          const ftIn = el("input", { type: "text", value: r.footer });
          ftIn.addEventListener("input", () => { r.footer = ftIn.value; saveSettings(cfg); });

          const chk = (key, lbl) => {
            const c = el("input", { type: "checkbox" });
            c.checked = !!r[key];
            c.addEventListener("change", () => { r[key] = c.checked; saveSettings(cfg); });
            return el("label", {}, c, el("span", { text: lbl }));
          };

          content.append(
            el("div", { class: "pos-form-grid" },
              el("label", { class: "span2" }, "Fiş Başlığı (İşletme Adı)", tIn),
              el("label", { class: "span2" }, "Alt Başlık / Adres / Tel", subIn),
              el("label", { class: "span2" }, "Fiş Altı Notu", ftIn)
            ),
            el("div", { class: "pos-check-grid", style: "margin-top:.5rem;" },
              chk("showDate", "Tarih & Saat"),
              chk("showDocNo", "Fiş / Belge No"),
              chk("showCustomer", "Cari Adı"),
              chk("showPayment", "Ödeme Türü & Kasa"),
              chk("showVat", "KDV Oranı"),
              chk("showChange", "Alınan & Para Üstü")
            )
          );
        } else {
          content.append(
            el("div", { class: "pos-rcpt-preview-wrap" }, buildReceiptElement(sampleReceipt, cfg))
          );
        }
      };

      renderTabs();
      renderContent();
      body.append(tabsBar, content);
    }, (foot, close) => {
      foot.append(
        el("button", { class: "btn btn-soft", type: "button", text: "Test Yazdır", onclick: () => printReceipt(sampleReceipt) }),
        el("button", { class: "btn btn-primary", type: "button", text: "Kaydet & Kapat", onclick: () => { saveSettings(cfg); close(); } })
      );
    });
  }

  async function toggleCamera() {
    if (pos.camActive) { stopCamera(); return; }
    const { $ } = host();
    const box = $("pos-cam-box"), msg = $("pos-cam-msg"), video = $("pos-cam-video");
    box.hidden = false;
    if (!window.ZXing || !navigator.mediaDevices?.getUserMedia) {
      msg.textContent = "Tarayıcı kamera / barkod okuyucuyu desteklemiyor.";
      return;
    }
    try {
      pos.camReader = new window.ZXing.BrowserMultiFormatReader();
      pos.camActive = true;
      msg.textContent = "Barkodu kameraya tutun…";
      await pos.camReader.decodeFromVideoDevice(undefined, video, (res) => {
        if (!res || !pos.camActive) return;
        const code = res.getText();
        stopCamera();
        addByBarcodeOrQuery(code);
      });
    } catch {
      msg.textContent = "Kamera açılamadı (izin verilmedi veya cihaz yok).";
      pos.camActive = false;
    }
  }

  function stopCamera() {
    pos.camActive = false;
    if (pos.camReader) { try { pos.camReader.reset(); } catch {} pos.camReader = null; }
    const box = host()?.$("pos-cam-box");
    if (box) box.hidden = true;
  }

  async function loadInitialData() {
    const { api, $ } = host();
    pos.pinned = loadJson(PINNED_KEY, []);

    // Sunucudaki kalıcı POS durumunu yükle (eklenen ürünler, renk/sıra tasarımı, POS ayarları ve bekleyen satışlar)
    try {
      const srv = await api("/pos/state");
      if (srv && !srv.error_code) {
        const migrate = {};
        if (Array.isArray(srv.pinned)) {
          pos.pinned = srv.pinned;
          try { localStorage.setItem(PINNED_KEY, JSON.stringify(srv.pinned)); } catch {}
        } else if (pos.pinned.length > 0) {
          migrate.pinned = pos.pinned;
        }
        if (srv.settings && typeof srv.settings === "object") {
          settingsCache = normalizeSettings(srv.settings);
          try { localStorage.setItem(SETTINGS_KEY, JSON.stringify(settingsCache)); } catch {}
        } else {
          try { if (localStorage.getItem(SETTINGS_KEY)) migrate.settings = getSettings(); } catch {}
        }
        if (Array.isArray(srv.held)) {
          heldCache = srv.held;
          try { localStorage.setItem(HELD_KEY, JSON.stringify(srv.held)); } catch {}
        }
        if (Object.keys(migrate).length > 0) syncPosState(migrate);
      }
    } catch {}

    const apBtn = $("pos-autoprint-btn");
    if (apBtn) {
      const on = !!getSettings().autoPrint;
      apBtn.classList.toggle("active", on);
      apBtn.setAttribute("aria-pressed", on ? "true" : "false");
    }

    try {
      const col = await api("/collections");
      pos.kasa = col.kasa || "Varsayılan Kasa";
      pos.collectionWrite = !!col.write_enabled;
      if ($("pos-kasa-name")) $("pos-kasa-name").textContent = pos.kasa;
    } catch {
      if ($("pos-kasa-name")) $("pos-kasa-name").textContent = "Kasa";
    }

    try {
      const r = await api("/rate");
      pos.usdRate = r?.isbank?.sell || r?.tcmb?.sell || 0;
      pos.eurRate = r?.tcmb?.eur_sell || 0;
    } catch {}

    const cfg = getSettings();
    if (cfg.defaultCustomer && cfg.defaultCustomer.code && (pos.customer.isDefault || !pos.customer.code)) {
      pos.customer = { code: cfg.defaultCustomer.code, name: cfg.defaultCustomer.name, isDefault: true };
    } else if (!pos.customer.code) {
      try {
        const cr = await api("/customers?q=" + encodeURIComponent("Peşin"));
        const cItems = Array.isArray(cr) ? cr : (cr.items || []);
        if (cItems.length > 0) {
          pos.customer = { code: cItems[0].code, name: cItems[0].name, isDefault: true };
        }
      } catch {}
    }
    if ($("pos-cust-input")) $("pos-cust-input").value = pos.customer.name;
    renderAll();
  }

  window.__kfPos = {
    enter() {
      if (!pos.initialized) buildShell();
      loadInitialData();
      setTimeout(() => host()?.$("pos-search")?.focus(), 80);
    },
    leave() {
      stopCamera();
      document.body.classList.remove("pos-fullscreen");
    },
  };
})();
