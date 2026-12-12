"use strict";
// e-İrsaliye: yeni irsaliye (#irsaliye) ve liste (#irsaliyeler). app.js'in __kfHost köprüsünü kullanır.
// Tüm metinler textContent ile yazılır (HTML enjeksiyonu yok); satır içi betik / stil yok (CSP).
(() => {
  const host = window.__kfHost;
  if (!host) return;
  const { api, $, el, clear, alerts, state, newClientId, apiUrl, withCompany, saveBlob, loadPdfLib, parseTr, debounce } = host;

  const form = { customer: null, lines: [], clientId: newClientId(), busy: false, editId: null, sourceDocumentId: null };
  const list = { items: [], selected: new Set(), seq: 0, edmUpload: false };

  const invoicing = () => !((state.me && state.me.modules) || []).some((m) => m.key === "fatura" && m.active === false);
  const today = () => (state.me && state.me.today) || new Date().toISOString().slice(0, 10);
  const trDay = (iso) => (iso ? iso.split("-").reverse().join(".") : "—");
  const shiftDay = (iso, days) => { const d = new Date(iso + "T00:00:00Z"); d.setUTCDate(d.getUTCDate() + days); return d.toISOString().slice(0, 10); };
  const icon = (name) => {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("class", "i");
    const use = document.createElementNS("http://www.w3.org/2000/svg", "use");
    use.setAttribute("href", "#i-" + name);
    svg.append(use);
    return svg;
  };
  const button = (text, cls, onclick) => el("button", { class: "btn btn-sm " + cls, type: "button", text, onclick });
  const say = (box, messages, kind) => { alerts(clear(box), messages, kind || "alert-error"); };

  // ---------- dosya uçları ----------
  async function fetchFile(path) {
    const r = await fetch(apiUrl(path), { credentials: "same-origin", headers: withCompany({}) });
    if (r.status === 401) throw new Error("Oturum kapandı; sayfayı yenileyin.");
    if (!r.ok) {
      const j = await r.json().catch(() => ({}));
      throw new Error((j.errors && j.errors[0]) || "Dosya alınamadı (" + r.status + ").");
    }
    return r.blob();
  }

  const fileName = (no, ext) => String(no || "irsaliye").replace(/[^\p{L}\p{N}._-]/gu, "_") + "." + ext;

  async function download(key, no, ext, btn, box) {
    btn.disabled = true;
    try { saveBlob(await fetchFile("/despatches/" + key + "/" + ext), fileName(no, ext)); }
    catch (e) { say(box, [e.message]); }
    finally { btn.disabled = false; }
  }

  // ---------- yazdırma (EDM'ye yüklenmemiş irsaliye için taslak çıktı) ----------
  async function printDraft(id, box) {
    let r;
    try { r = await api("/despatches/" + id); } catch (e) { say(box, [e.message]); return; }
    if (r.error_code) { say(box, r.errors); return; }
    const d = r.despatch;
    const row = (label, value) => el("div", { class: "irs-print-row" }, el("span", { text: label }), el("strong", { text: value || "—" }));
    const sheet = el("div", { id: "irs-print" },
      el("h1", { text: "SEVK İRSALİYESİ (taslak)" }),
      row("İrsaliye no", r.no), row("ETTN", d.uuid), row("İrsaliye tarihi", trDay(d.issue_date) + " " + d.issue_time),
      row("Sevk tarihi", trDay(d.dispatch_date) + " " + d.dispatch_time),
      row("Alıcı", d.customer.name), row("VKN / TCKN", d.customer.tax_number || d.customer.tc_number),
      row("Teslimat adresi", [d.delivery_address, d.delivery_district, d.delivery_city, d.delivery_postal].filter(Boolean).join(" ")),
      row("Taşıyıcı", d.carrier_own ? "Kendi aracımız" : d.carrier_name + " (" + d.carrier_tax_id + ")"),
      row("Araç / sürücü", d.vehicle_plate + " · " + d.driver_name),
      el("table", {},
        el("thead", {}, el("tr", {}, ["#", "Stok kodu", "Ürün", "Miktar", "Birim"].map((h) => el("th", { text: h })))),
        el("tbody", {}, d.lines.map((l) => el("tr", {}, [l.no, l.stock_code, l.name, String(l.quantity).replace(".", ","), l.unit].map((v) => el("td", { text: String(v) })))))),
      d.note ? el("p", { class: "irs-print-note", text: d.note }) : null,
      el("div", { class: "irs-print-sign" }, el("span", { text: "Teslim eden" }), el("span", { text: "Teslim alan" })));
    document.body.append(sheet);
    document.body.classList.add("irs-printing");
    const done = () => { sheet.remove(); document.body.classList.remove("irs-printing"); window.removeEventListener("afterprint", done); };
    window.addEventListener("afterprint", done);
    window.print();
  }

  // ---------- yeni irsaliye ----------
  const carrierOther = () => document.querySelector("#irs-carrier button.active").dataset.v === "other";
  function setCarrier(v) {
    for (const b of document.querySelectorAll("#irs-carrier button")) b.classList.toggle("active", b.dataset.v === v);
    $("irs-carrier-name-wrap").hidden = $("irs-carrier-tax-wrap").hidden = v !== "other";
  }

  function renderCustomer() {
    const box = clear($("irs-customer"));
    $("irs-customer-q").hidden = !!form.customer;
    clear($("irs-customer-results"));
    if (!form.customer) return;
    box.append(el("div", { class: "irs-picked" },
      el("div", {}, el("strong", { text: form.customer.name }), el("small", { text: form.customer.code })),
      button("Değiştir", "btn-ghost", () => { form.customer = null; renderCustomer(); $("irs-customer-q").focus(); })));
  }

  const searchCustomer = debounce(async () => {
    const q = $("irs-customer-q").value.trim();
    const box = clear($("irs-customer-results"));
    if (q.length < 2) return;
    let r;
    try { r = await api("/customers?q=" + encodeURIComponent(q)); } catch (e) { say(box, [e.message]); return; }
    if ($("irs-customer-q").value.trim() !== q) return;
    clear(box);
    if (!Array.isArray(r) || !r.length) { box.append(el("div", { class: "muted", text: "Cari bulunamadı." })); return; }
    for (const c of r.slice(0, 8))
      box.append(el("button", { class: "irs-option", type: "button", onclick: () => { form.customer = { code: c.code, name: c.name }; $("irs-customer-q").value = ""; renderCustomer(); } },
        el("strong", { text: c.name }), el("small", { text: [c.code, c.city].filter(Boolean).join(" · ") })));
  }, 250);

  const blankLine = () => ({ stock: null, quantity: "1", description: "" });

  function lineRow(line) {
    const results = el("div", { class: "irs-results" });
    const search = debounce(async (q) => {
      clear(results);
      if (q.trim().length < 2) return;
      let r;
      try { r = await api("/stocks?q=" + encodeURIComponent(q.trim())); } catch (e) { say(results, [e.message]); return; }
      clear(results);
      if (!Array.isArray(r) || !r.length) { results.append(el("div", { class: "muted", text: "Ürün bulunamadı." })); return; }
      for (const s of r.slice(0, 8))
        results.append(el("button", { class: "irs-option", type: "button", onclick: () => { line.stock = { code: s.code, name: s.name, unit: s.unit }; renderLines(); } },
          el("strong", { text: s.name }), el("small", { text: [s.code, s.barcode, s.unit].filter(Boolean).join(" · ") })));
    }, 250);
    const product = line.stock
      ? el("div", { class: "irs-product" },
          el("div", { class: "irs-picked" }, el("div", {}, el("strong", { text: line.stock.name }), el("small", { text: line.stock.code })),
            button("Değiştir", "btn-ghost", () => { line.stock = null; renderLines(); })),
          el("input", { class: "irs-desc", maxlength: "250", placeholder: "İrsaliyede görünecek ad (boşsa stok adı)", "aria-label": "Görünecek ad",
            value: line.description, oninput: (e) => { line.description = e.target.value; } }))
      : el("div", { class: "irs-product" },
          el("input", { placeholder: "Ürün adı, stok kodu ya da barkod", "aria-label": "Ürün ara", oninput: (e) => search(e.target.value) }), results);
    return el("div", { class: "irs-line" }, product,
      el("div", { class: "irs-qty" }, el("input", { inputmode: "decimal", "aria-label": "Miktar", value: line.quantity, oninput: (e) => { line.quantity = e.target.value; } }),
        el("small", { text: (line.stock && line.stock.unit) || "" })),
      el("button", { class: "btn btn-ghost btn-sm", type: "button", "aria-label": "Satırı sil", text: "✕",
        onclick: () => { form.lines.splice(form.lines.indexOf(line), 1); renderLines(); } }));
  }

  function renderLines() {
    if (!form.lines.length || form.lines[form.lines.length - 1].stock) form.lines.push(blankLine());
    const box = clear($("irs-lines"));
    for (const line of form.lines) box.append(lineRow(line));
  }

  const value = (id) => $(id).value.trim();

  function body() {
    const other = carrierOther();
    return {
      client_id: form.clientId, customer_code: form.customer ? form.customer.code : "", issue_date: $("irs-issue").value || null,
      dispatch_date: $("irs-dispatch-date").value || null, dispatch_time: $("irs-dispatch-time").value || null,
      carrier_own: !other, carrier_name: other ? value("irs-carrier-name") : null, carrier_tax_id: other ? value("irs-carrier-tax") : null,
      vehicle_plate: value("irs-plate"), driver_name: value("irs-driver"), driver_tc: value("irs-driver-tc"),
      delivery_address: value("irs-address"), delivery_district: value("irs-district"), delivery_city: value("irs-city"), delivery_postal: value("irs-postal"),
      note: value("irs-note") || null, send_to_edm: $("irs-edm").checked, source_document_id: form.sourceDocumentId,
      lines: form.lines.filter((l) => l.stock).map((l) => ({ stock_code: l.stock.code, quantity: parseTr(l.quantity), description: l.description.trim() || null })),
    };
  }

  function resetForm() {
    Object.assign(form, { customer: null, lines: [], clientId: newClientId(), busy: false, editId: null, sourceDocumentId: null });
    for (const id of ["irs-customer-q", "irs-carrier-name", "irs-carrier-tax", "irs-plate", "irs-driver", "irs-driver-tc", "irs-address", "irs-district", "irs-city", "irs-postal", "irs-note"]) $(id).value = "";
    setCarrier("own");
    $("irs-issue").value = $("irs-dispatch-date").value = today();
    $("irs-dispatch-time").value = new Date().toTimeString().slice(0, 5);
    $("irs-edm").checked = false;
    $("irs-banner").hidden = true;
    $("irs-save").hidden = false;
    $("irs-save-text").textContent = "İrsaliyeyi kes";
    clear($("irs-result")); clear($("irs-messages"));
    renderCustomer(); renderLines();
    applyDefaults();
  }

  function banner(text) {
    const b = clear($("irs-banner"));
    b.hidden = false;
    b.append(el("div", { text }), button("Vazgeç", "btn-ghost", () => { resetForm(); location.hash = "#irsaliyeler"; }));
  }

  async function applyDefaults() {
    let r;
    try { r = await api("/despatches/defaults"); } catch { return; }
    if (!r || r.error_code) return;
    $("irs-edm-wrap").hidden = !r.edm_upload;
    $("irs-edm-hint").textContent = r.edm_upload
      ? "Kapalıysa irsaliye yalnızca kaydedilir; sonra listeden \"EDM'ye gönder\" ile yüklenebilir. GİB'e gönderim EDM portalından yapılır."
      : "EDM yüklemesi kapalı: irsaliye yalnızca kaydedilir.";
    const d = r.defaults || {};
    if (form.editId) return;
    for (const [id, v] of [["irs-plate", d.vehicle_plate], ["irs-driver", d.driver_name], ["irs-driver-tc", d.driver_tc]])
      if (v && !$(id).value) $(id).value = v;
  }

  async function saveDefaults() {
    const box = $("irs-messages");
    try {
      const r = await api("/despatches/defaults", { method: "POST", body: { vehicle_plate: value("irs-plate"), driver_name: value("irs-driver"), driver_tc: value("irs-driver-tc") } });
      if (r.error_code) say(box, r.errors); else say(box, ["Araç ve sürücü varsayılan olarak kaydedildi."], "alert-ok");
    } catch (e) { say(box, [e.message]); }
  }

  async function submit() {
    if (form.busy) return;
    const box = $("irs-messages");
    clear(box);
    form.busy = true; $("irs-save").disabled = true;
    let r;
    try { r = await api(form.editId ? "/despatches/" + form.editId + "/update" : "/despatches", { method: "POST", body: body() }); }
    catch (e) { say(box, [e.message]); return; }
    finally { form.busy = false; $("irs-save").disabled = false; }
    if (r.error_code) { say(box, r.errors); return; }
    const edited = !!form.editId;
    const result = clear($("irs-result"));
    const actions = el("div", { class: "irs-actions" },
      button("Yazdır", "btn-ghost", () => printDraft(r.id, box)),
      button("XML", "btn-ghost", (e) => download("D" + r.id, r.despatch_no, "xml", e.currentTarget, box)),
      button("Excel", "btn-ghost", (e) => download("D" + r.id, r.despatch_no, "xlsx", e.currentTarget, box)),
      r.edm_draft ? button("EDM PDF", "btn-ghost", (e) => download("D" + r.id, r.despatch_no, "pdf", e.currentTarget, box)) : null,
      button("Yeni irsaliye", "btn-primary", resetForm),
      button("İrsaliyeler", "btn-ghost", () => { resetForm(); location.hash = "#irsaliyeler"; }));
    result.append(el("div", { class: "card irs-done" },
      el("strong", { text: (edited ? "İrsaliye güncellendi: " : r.replayed ? "İrsaliye zaten kesilmişti: " : "İrsaliye kesildi: ") + r.despatch_no }), actions));
    alerts(result, r.warnings, "alert-warn");
    $("irs-save").hidden = true;
    $("irs-banner").hidden = true;
    form.editId = null; form.sourceDocumentId = null;
    form.clientId = newClientId();
    result.scrollIntoView({ block: "center" });
  }

  async function edit(item) {
    const box = $("dl-messages");
    let r;
    try { r = await api("/despatches/" + item.id); } catch (e) { say(box, [e.message]); return; }
    if (r.error_code || !r.editable) { say(box, r.errors && r.errors.length ? r.errors : ["Bu irsaliye düzenlenemez."]); return; }
    const d = r.despatch;
    resetForm();
    form.editId = d.id;
    form.customer = { code: d.customer.code, name: d.customer.name };
    form.lines = d.lines.map((l) => ({ stock: { code: l.stock_code, name: l.stock_name, unit: l.unit }, quantity: String(l.quantity).replace(".", ","), description: l.name !== l.stock_name ? l.name : "" }));
    $("irs-issue").value = d.issue_date; $("irs-dispatch-date").value = d.dispatch_date; $("irs-dispatch-time").value = d.dispatch_time.slice(0, 5);
    setCarrier(d.carrier_own ? "own" : "other");
    for (const [id, v] of [["irs-carrier-name", d.carrier_name], ["irs-carrier-tax", d.carrier_tax_id], ["irs-plate", d.vehicle_plate], ["irs-driver", d.driver_name],
      ["irs-driver-tc", d.driver_tc], ["irs-address", d.delivery_address], ["irs-district", d.delivery_district], ["irs-city", d.delivery_city],
      ["irs-postal", d.delivery_postal], ["irs-note", d.note]]) $(id).value = v || "";
    renderCustomer(); renderLines();
    $("irs-save-text").textContent = "Değişiklikleri kaydet";
    banner("İrsaliye düzenleniyor: " + r.no);
    location.hash = "#irsaliye";
  }

  /** Siparişten / tekliften: cari ve satırlar forma gelir. */
  async function fromDocument(doc) {
    resetForm();
    form.sourceDocumentId = doc.id;
    form.customer = { code: doc.customer_code, name: doc.customer_name || doc.customer_code };
    form.lines = doc.lines.filter((l) => l.stock_code).map((l) => ({
      stock: { code: l.stock_code, name: l.name || l.description || l.stock_code, unit: l.unit }, quantity: String(l.quantity).replace(".", ","), description: l.description || "" }));
    renderCustomer(); renderLines();
    banner(doc.no + " belgesinden irsaliye hazırlanıyor.");
    location.hash = "#irsaliye";
  }

  // ---------- liste ----------
  const STATUS = { CREATED: "Kaydedildi", EDM_PENDING: "EDM bekliyor", COMPLETED: "EDM taslağı", EDM_DELETED: "EDM'de silinmiş",
    EDM_CANCELLED: "EDM'de iptal", IMPORTED: "İçe aktarıldı", FROM_EDM: "EDM'den alındı" };

  function setRange(range) {
    const t = today();
    let from = t;
    if (range === "month") from = t.slice(0, 8) + "01";
    if (range === "30") from = shiftDay(t, -29);
    if (range === "week") from = shiftDay(t, -((new Date(t + "T00:00:00Z").getUTCDay() + 6) % 7));
    $("dl-from").value = from; $("dl-to").value = t;
    load();
  }

  async function load() {
    const seq = ++list.seq;
    const box = clear($("dl-list"));
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "İrsaliyeler okunuyor…"));
    const dir = document.querySelector("#dl-dir button.active").dataset.v;
    let r;
    try { r = await api("/despatches?direction=" + dir + "&from=" + $("dl-from").value + "&to=" + $("dl-to").value); }
    catch (e) { if (seq === list.seq) { clear(box); say($("dl-messages"), [e.message]); } return; }
    if (seq !== list.seq) return;
    clear(box);
    if (r.error_code) { say($("dl-messages"), r.errors); return; }
    list.items = r.items; list.edmUpload = r.edm_upload;
    const keys = new Set(r.items.map((x) => x.key));
    for (const k of [...list.selected]) if (!keys.has(k)) list.selected.delete(k);
    $("dl-sync").hidden = !r.edm_connected;
    $("dl-summary").textContent = r.count + " irsaliye · " + r.out_count + " giden · " + r.in_count + " gelen";
    render();
  }

  function selectedItems() { return list.items.filter((x) => list.selected.has(x.key)); }

  function renderBulk() {
    const n = list.selected.size;
    $("dl-bulk-invoice").hidden = !invoicing();
    $("dl-bulk").hidden = !n;
    $("dl-bulk-count").textContent = n + " irsaliye seçili";
  }

  function render() {
    const box = clear($("dl-list"));
    if (!list.items.length) { box.append(el("div", { class: "row muted", text: "Bu aralıkta irsaliye yok." })); renderBulk(); return; }
    for (const x of list.items) box.append(itemRow(x));
    renderBulk();
  }

  function itemRow(x) {
    const messages = $("dl-messages");
    const chips = [x.direction === "IN" ? "Gelen" : "Giden", STATUS[x.status] || x.status];
    if (x.cancelled) chips.push("İptal");
    if (x.invoiced) chips.push("Faturalandı" + (x.invoice_no ? " " + x.invoice_no : ""));
    const actions = el("div", { class: "irs-actions" },
      x.can_edit ? button("Düzenle", "btn-ghost", () => edit(x)) : null,
      x.can_send_edm && list.edmUpload ? button("EDM'ye gönder", "btn-soft", (e) => sendToEdm(x, e.currentTarget)) : null,
      x.can_invoice && invoicing() ? button("Faturaya aktar", "btn-success", (e) => toInvoice([x], e.currentTarget)) : null,
      x.has_pdf ? button("PDF", "btn-ghost", (e) => download(x.key, x.no, "pdf", e.currentTarget, messages)) : null,
      x.direction === "OUT" && x.source === "KOLAY_FATURA" ? button("Yazdır", "btn-ghost", () => printDraft(x.id, messages)) : null,
      x.has_xml ? button("XML", "btn-ghost", (e) => download(x.key, x.no, "xml", e.currentTarget, messages)) : null,
      button("Excel", "btn-ghost", (e) => download(x.key, x.no, "xlsx", e.currentTarget, messages)),
      x.can_cancel ? confirmButton("İptal", "İptali onayla", () => act("/despatches/" + x.id + "/cancel")) : null,
      x.can_delete ? confirmButton("Sil", "Silmeyi onayla", () => act("/despatches/" + x.key + "/delete")) : null);
    return el("div", { class: "irs-item" + (x.cancelled ? " is-cancelled" : "") },
      el("input", { type: "checkbox", "aria-label": "Seç", checked: list.selected.has(x.key),
        onchange: (e) => { if (e.target.checked) list.selected.add(x.key); else list.selected.delete(x.key); renderBulk(); } }),
      el("div", { class: "irs-item-main" },
        el("div", {}, el("strong", { text: x.no || "(numarasız)" }), el("span", { class: "muted", text: " · " + trDay(x.issue_date) })),
        el("div", { text: x.party_name || x.party_tax_id || "—" }),
        el("small", { class: "muted", text: [x.plate, x.driver, x.line_count + " kalem", x.status_desc, x.note].filter(Boolean).join(" · ") }),
        el("div", { class: "irs-chips" }, chips.map((c) => el("span", { class: "irs-chip", text: c })))),
      actions);
  }

  /** Geri alınamayan işlem: ilk tık onay ister (gömülü tarayıcıda confirm() görünmeyebilir). */
  function confirmButton(label, confirmLabel, run) {
    let armed = false;
    const b = button(label, "btn-ghost", () => {
      if (!armed) { armed = true; b.textContent = confirmLabel; setTimeout(() => { armed = false; b.textContent = label; }, 4000); return; }
      b.disabled = true;
      run();
    });
    return b;
  }

  async function act(path) {
    const box = $("dl-messages");
    try {
      const r = await api(path, { method: "POST", body: {} });
      if (r.error_code) say(box, r.errors);
      else if (r.warnings && r.warnings.length) say(box, r.warnings, "alert-warn");
      else clear(box);
    } catch (e) { say(box, [e.message]); }
    load();
  }

  async function sendToEdm(x, btn) {
    btn.disabled = true;
    await act("/despatches/" + x.id + "/edm-retry");
  }

  async function toInvoice(items, btn) {
    const box = $("dl-messages");
    const fail = (errors) => say(box, errors);
    if (items.some((x) => !x.can_invoice)) return fail(["Seçimde faturaya aktarılamayan irsaliye var (gelen, iptal ya da faturalanmış)."]);
    const code = items[0].customer_code;
    if (items.some((x) => x.customer_code !== code)) return fail(["Tek faturaya yalnızca aynı carinin irsaliyeleri aktarılabilir."]);
    if (state.lines.some((l) => l.stock) && !state.submitted) return fail(["Devam eden bir fatura var. Önce onu tamamlayın ya da \"Yeni fatura\" ile temizleyin."]);
    btn.disabled = true;
    try {
      const open = await api("/despatches/open?customer=" + encodeURIComponent(code));
      const found = items.map((x) => (open.items || []).find((i) => i.id === x.id));
      if (found.some((d) => !d)) return fail(["Seçili irsaliyelerden biri artık faturaya aktarılamaz; listeyi yenileyin."]);
      const note = found.map((d) => "İrsaliye: " + d.no + " (" + trDay(d.issue_date) + ")" + (d.note ? "\n" + d.note : "")).join("\n");
      const ok = await host.transferDespatchToInvoice({ customer_code: code, note: note.slice(0, 1000),
        despatches: found.map((d) => ({ id: d.id, no: d.no })), lines: found.flatMap((d) => d.lines) }, fail);
      if (ok) list.selected.clear();
    } catch (e) { fail([e.message]); }
    finally { btn.disabled = false; }
  }

  /** Seçili irsaliyelerin EDM PDF'lerini tek PDF'te birleştirir. */
  async function mergedPdf(btn) {
    const box = $("dl-messages");
    const picked = selectedItems().filter((x) => x.has_pdf);
    if (!picked.length) { say(box, ["Seçimde PDF'i olan irsaliye yok (PDF, EDM'ye yüklenmiş irsaliyelerde bulunur)."]); return; }
    if (picked.length > 100) { say(box, ["Tek seferde en fazla 100 irsaliye birleştirilir."]); return; }
    btn.disabled = true;
    try {
      await loadPdfLib();
      const out = await window.PDFLib.PDFDocument.create();
      const failed = [];
      for (let i = 0; i < picked.length; i++) {
        say(box, ["PDF'ler alınıyor: " + (i + 1) + "/" + picked.length], "alert-info");
        try {
          const src = await window.PDFLib.PDFDocument.load(await (await fetchFile("/despatches/" + picked[i].key + "/pdf")).arrayBuffer(), { ignoreEncryption: true });
          for (const page of await out.copyPages(src, src.getPageIndices())) out.addPage(page);
        } catch { failed.push(picked[i].no || picked[i].uuid); }
      }
      if (!out.getPageCount()) { say(box, ["Hiçbir PDF alınamadı."]); return; }
      saveBlob(new Blob([await out.save()], { type: "application/pdf" }), "irsaliyeler_" + today() + ".pdf");
      if (failed.length) say(box, ["Alınamayanlar: " + failed.join(", ")], "alert-warn"); else clear(box);
    } catch (e) { say(box, [e.message]); }
    finally { btn.disabled = false; }
  }

  async function sync() {
    const box = $("dl-messages");
    const btn = $("dl-sync");
    btn.disabled = true;
    try {
      const r = await api("/despatches/sync", { method: "POST", body: { from: $("dl-from").value, to: $("dl-to").value } });
      if (r.error_code) say(box, r.errors);
      else say(box, [r.new + " yeni irsaliye alındı.", ...(r.warnings || [])], "alert-ok");
    } catch (e) { say(box, [e.message]); }
    finally { btn.disabled = false; }
    load();
  }

  async function importXml() {
    const box = $("dl-messages");
    const file = $("dl-import-file").files[0];
    if (!file) { say(box, ["Önce bir XML dosyası seçin."]); return; }
    if (file.size > 1048576) { say(box, ["XML en fazla 1 MB olabilir."]); return; }
    try {
      const r = await api("/despatches/import", { method: "POST", body: { direction: $("dl-import-dir").value, xml: await file.text() } });
      if (r.error_code) say(box, r.errors);
      else { say(box, ["İrsaliye içe aktarıldı."], "alert-ok"); $("dl-import-file").value = ""; load(); }
    } catch (e) { say(box, [e.message]); }
  }

  // ---------- olaylar ----------
  $("irs-form").addEventListener("submit", (e) => { e.preventDefault(); submit(); });
  $("irs-form").addEventListener("keydown", (e) => { if (e.key === "Enter" && e.target.tagName === "INPUT") e.preventDefault(); });
  $("irs-customer-q").addEventListener("input", searchCustomer);
  for (const b of document.querySelectorAll("#irs-carrier button")) b.addEventListener("click", () => setCarrier(b.dataset.v));
  $("irs-defaults-save").addEventListener("click", saveDefaults);
  $("dl-new").addEventListener("click", () => { resetForm(); location.hash = "#irsaliye"; });
  $("dl-form").addEventListener("submit", (e) => { e.preventDefault(); load(); });
  for (const b of document.querySelectorAll("#dl-presets button")) b.addEventListener("click", () => setRange(b.dataset.range));
  for (const b of document.querySelectorAll("#dl-dir button")) b.addEventListener("click", () => {
    for (const o of document.querySelectorAll("#dl-dir button")) o.classList.toggle("active", o === b);
    load();
  });
  $("dl-sync").addEventListener("click", sync);
  $("dl-import-btn").addEventListener("click", importXml);
  $("dl-bulk-pdf").addEventListener("click", (e) => mergedPdf(e.currentTarget));
  $("dl-bulk-invoice").addEventListener("click", (e) => toInvoice(selectedItems(), e.currentTarget));

  let started = false;
  function enter(view) {
    if (!state.me) return;
    if (!started) { started = true; resetForm(); }
    if (view === "despatches-view") {
      if (!$("dl-from").value || !$("dl-to").value) setRange("30"); else load();
    }
  }

  window.__kfDespatch = { enter, fromDocument };
  if (state.me && (location.hash === "#irsaliye" || location.hash === "#irsaliyeler"))
    enter(location.hash === "#irsaliye" ? "despatch-view" : "despatches-view");
})();
