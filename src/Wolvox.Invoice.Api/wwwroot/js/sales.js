"use strict";
// Satış kapısı (#satis-kapisi): yönetim panelinden (YP) gelen satışlar. app.js'in __kfHost köprüsünü kullanır.
// Tüm metinler textContent ile yazılır (HTML enjeksiyonu yok); satır içi betik / stil yok (CSP).
// Personel onaylamadan WOLVOX'a ve EDM'ye hiçbir şey gitmez; onay mevcut kaydet → onayla akışını çağırır.
(() => {
  const host = window.__kfHost;
  if (!host) return;
  const { api, $, el, clear, alerts, TL, rate4, state, parseTr } = host;

  const sk = { items: [], open: null, filter: "pending", seq: 0, busy: false, products: null };

  const on = () => !!(state.me && state.me.sales) && !((state.me.modules || []).some((m) => m.key === "satis-kapisi" && m.active === false));
  const recApi = (id, action) => "/sales/records" + (id ? "/" + encodeURIComponent(id) : "") + (action ? "/" + action : "");
  const kurusTL = (k) => (k === null || k === undefined ? "-" : TL(k / 100));
  const shortTime = (ts) => (ts ? new Date(ts).toLocaleString("tr-TR", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" }) : "-");
  const icon = (name) => {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("class", "i");
    svg.setAttribute("aria-hidden", "true");
    const use = document.createElementNS("http://www.w3.org/2000/svg", "use");
    use.setAttribute("href", "#i-" + name);
    svg.append(use);
    return svg;
  };
  const badge = (text, cls, iconName) => {
    const b = el("span", { class: "badge " + (cls || "") });
    if (iconName) b.append(icon(iconName));
    b.append(document.createTextNode(text));
    return b;
  };
  const btn = (text, cls, ic, onclick) => el("button", { class: "btn " + cls, type: "button", onclick }, ic ? icon(ic) : null, el("span", { text }));
  const say = (box, list, cls) => alerts(box, list, cls || "alert-error");

  const ALERT_TEXT = {
    EDM_DRAFT_REMOVED_WOLVOX_PRESENT: "EDM'deki taslak silinmiş; fatura WOLVOX'ta duruyor.",
    WOLVOX_REMOVED_EDM_PRESENT: "Fatura WOLVOX'ta silinmiş / iptal edilmiş ama EDM'de belge duruyor. EDM portalından kontrol edin.",
    AMOUNT_CHANGED_IN_WOLVOX: "Tutar WOLVOX'ta değiştirilmiş; satıştakinden farklı.",
    NUMBER_CHANGED: "Fatura numarası değişmiş.",
    EDM_UPLOAD_FAILED: "EDM'ye yükleme başarısız oldu.",
    EDM_REJECTED: "Alıcı faturayı reddetti.",
  };

  function stateOf(x) {
    if (x.customer_pending) return ["Cari bekliyor", "badge-warn", "clock"];
    switch (x.state) {
      case "pending_approval": return ["Onay bekliyor", "badge-warn", "clock"];
      case "processing": return ["İşleniyor", "badge-info", "clock"];
      case "rejected": return ["Reddedildi", "badge-danger", "x"];
      case "failed": return [x.closed ? "Yerine yeni sürüm geldi" : x.failure_stage === "write" ? "Yazım başarısız" : "Alınamadı", x.closed ? "" : "badge-danger", "alert"];
      case "written_no_number": return ["WOLVOX'a yazıldı · numara yok", "badge-warn", "alert"];
      case "numbered_not_sent": return x.edm_state === "draft" ? ["EDM'de taslak · gönderilmedi", "badge-info", "doc"] : ["Gönderim doğrulanmadı", "badge-warn", "alert"];
      case "invoiced": return (x.alerts || []).includes("EDM_REJECTED") ? ["Alıcı reddetti", "badge-danger", "x"] : ["Faturalandı", "badge-ok", "check"];
      case "voided": return ["WOLVOX'ta silinmiş / iptal", "badge-danger", "trash"];
      default: return [x.state || "-", "", "doc"];
    }
  }
  const waiting = (x) => !x.closed && (x.state === "pending_approval" || !!x.customer_pending);
  const attention = (x) => !x.closed && !x.customer_pending
    && ((x.alerts || []).length > 0 || ["failed", "written_no_number", "voided", "processing"].includes(x.state));

  // ---------- menü rozeti ----------
  function setCount(n) {
    const b = $("nav-sales-count");
    b.textContent = String(n);
    b.hidden = !(n > 0);
  }
  async function refreshBadge() {
    if (!on()) return;
    let s;
    try { s = await api("/sales/summary"); } catch { return; }
    if (s && !s.error_code) setCount(s.pending || 0);
  }

  // ---------- liste ----------
  async function load() {
    const seq = ++sk.seq;
    clear($("sk-warnings"));
    clear($("sk-summary"));
    if (sk.filter === "products") { await loadProducts(seq); return; }
    clear($("sk-list")).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Satışlar yükleniyor…"));
    let r;
    try { r = await api(recApi()); }
    catch (e) { if (seq === sk.seq) { clear($("sk-list")); say($("sk-warnings"), [e.message]); } return; }
    if (seq !== sk.seq) return;
    if (r.error_code) { clear($("sk-list")); say($("sk-warnings"), r.errors); return; }
    sk.items = r.items || [];
    setCount(sk.items.filter(waiting).length);
    renderList();
  }

  function renderList() {
    const list = clear($("sk-list")), head = clear($("sk-summary"));
    const items = sk.items.filter((x) => sk.filter === "all" ? true : sk.filter === "attention" ? attention(x) : waiting(x));
    head.append(el("div", {}, el("h2", { text: items.length + " kayıt" }),
      el("span", { class: "muted", text: sk.items.filter((x) => !x.closed && x.state === "pending_approval" && !x.customer_pending).length + " onay bekliyor · "
        + sk.items.filter((x) => !x.closed && x.customer_pending).length + " cari bekliyor · " + sk.items.filter(attention).length + " dikkat gerektiriyor" })));
    if (!items.length) {
      list.append(el("div", { class: "list-empty", text: sk.filter === "pending" ? "İşlem bekleyen satış yok."
        : sk.filter === "attention" ? "Dikkat gerektiren kayıt yok." : "Yönetim panelinden henüz satış gelmedi." }));
      return;
    }
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table uz-table" },
      el("thead", {}, el("tr", {}, el("th", { text: "Satış" }), el("th", { text: "Cari" }), el("th", { class: "num", text: "Tutar" }), el("th", { text: "Durum" }), el("th"))),
      el("tbody", {}, items.map((x) => {
        const [label, cls, ic] = stateOf(x);
        const act = waiting(x);
        const c = x.customer || {}, t = x.totals || {};
        return el("tr", { class: sk.open === x.id ? "selected" : null },
          el("td", {}, badge(x.source || "-", "badge-info src-uzd", "cart"), el("small", { text: x.external_id }), el("small", { text: "Geldi " + shortTime(x.created_at) })),
          el("td", { class: "cust" }, el("strong", { text: c.name || "-" }), el("small", { text: c.code || (x.customer_pending ? "Cari bekliyor · " + (c.tax_id || "") : "-") })),
          el("td", { class: "num amount" }, el("strong", { text: t.gross_kurus != null ? kurusTL(t.gross_kurus) : kurusTL(t.net_kurus) }),
            el("small", { text: t.gross_kurus != null ? "KDV dahil" : "KDV hariç" })),
          el("td", { class: "status" }, badge(label, cls, ic), x.official_no ? el("small", { text: x.official_no }) : x.wolvox_no ? el("small", { text: "WOLVOX " + x.wolvox_no }) : null),
          el("td", { class: "actions" }, el("button", { class: "btn btn-sm " + (act ? "btn-primary" : "btn-ghost"), type: "button", onclick: () => openRecord(x.id) },
            icon("eye"), el("span", { text: act ? "İncele" : "Ayrıntı" }))));
      })))));
  }

  // ---------- ayrıntı ----------
  async function openRecord(id, notice) {
    sk.open = id;
    renderList();
    const box = clear($("sk-detail"));
    box.hidden = false;
    box.append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Kayıt açılıyor…"));
    let d;
    try { d = await api(recApi(id)); } catch (e) { clear(box); say(box, [e.message]); return; }
    if (sk.open !== id) return;
    if (d.error_code) { clear(box); say(box, d.errors); return; }
    renderDetail(d, notice);
    box.scrollIntoView({ behavior: "smooth", block: "start" });
  }

  function closeRecord() {
    sk.open = null;
    $("sk-detail").hidden = true;
    renderList();
  }

  function renderDetail(d, notice) {
    const x = d.record, c = x.customer || {}, t = x.totals || {}, box = clear($("sk-detail"));
    const [label, cls, ic] = stateOf(x);
    const fact = (name, value, sub) => el("div", { class: "uz-fact" }, el("small", { text: name }), el("strong", { text: value || "-" }), sub ? el("span", { class: "muted", text: sub }) : null);
    const lines = d.lines || [];
    box.append(
      el("div", { class: "uz-banner" }, icon("cart"), el("div", {},
        el("strong", { text: "Satış kapısı · " + x.source + " · " + x.external_id }),
        el("span", { class: "muted", text: "Fiyatlar KDV hariç geldi. KDV oranı Mila'daki stok kartından alınır." })),
        btn("Kapat", "btn-ghost btn-sm", "x", closeRecord)),
      el("div", { class: "uz-facts" },
        fact("Cari", c.name, c.code ? "Kod " + c.code : "VKN/TCKN " + (c.tax_id || "-")),
        fact("Tutar (KDV hariç)", kurusTL(t.net_kurus), t.gross_kurus != null ? "KDV dahil " + kurusTL(t.gross_kurus) : null),
        fact("Geldi", shortTime(x.created_at), "Sürüm R" + x.revision),
        el("div", { class: "uz-fact" }, el("small", { text: "Durum" }), badge(label, cls, ic),
          x.official_no ? el("strong", { text: x.official_no }) : x.wolvox_no ? el("span", { class: "muted", text: "WOLVOX " + x.wolvox_no }) : null)),
      el("div", { class: "table-wrap" }, el("table", { class: "table uz-lines" },
        el("thead", {}, el("tr", {}, el("th", { text: "Ürün kodu" }), el("th", { text: "Açıklama" }), el("th", { text: "Stok kartı" }),
          el("th", { class: "num", text: "Miktar" }), el("th", { class: "num", text: "Birim fiyat" }), el("th", { class: "num", text: "Tutar" }))),
        el("tbody", {}, lines.map((l) => el("tr", {},
          el("td", { text: l.product_code }), el("td", {}, el("span", { text: l.description }), l.period ? el("small", { text: "Dönem " + l.period }) : null),
          el("td", { text: l.stock_code || "eşlenmemiş" }), el("td", { class: "num", text: String(l.quantity) }),
          el("td", { class: "num", text: kurusTL(l.unit_price_kurus) }), el("td", { class: "num", text: kurusTL(l.amount_kurus) })))))),
      el("dl", { class: "uz-totals" }, el("dt", { class: "grand", text: "Toplam (KDV hariç)" }), el("dd", { class: "grand", text: kurusTL(t.net_kurus) }),
        t.vat_kurus != null ? el("dt", { text: "KDV" }) : null, t.vat_kurus != null ? el("dd", { text: kurusTL(t.vat_kurus) }) : null,
        t.gross_kurus != null ? el("dt", { text: "KDV dahil" }) : null, t.gross_kurus != null ? el("dd", { text: kurusTL(t.gross_kurus) }) : null),
      d.invoice_note ? el("p", { class: "muted uz-note", text: "Fatura notu: " + d.invoice_note }) : null);

    const msgs = el("div", {});
    box.append(msgs);
    if (notice) { say(msgs, notice.ok, "alert-ok"); say(msgs, notice.warn, "alert-warn"); say(msgs, notice.error); }
    if (x.reason) say(msgs, [x.reason], x.customer_pending ? "alert-warn" : "alert-error");
    if (x.approval_error) say(msgs, ["Son onay denemesi: " + x.approval_error]);
    if (x.rejection) say(msgs, ["Reddedildi (" + (x.rejection.by || "-") + "): " + (x.rejection.reason || "")], "alert-warn");
    say(msgs, (x.alerts || []).map((a) => ALERT_TEXT[a] || a), "alert-warn");
    say(msgs, x.warnings || [], "alert-warn");
    if (x.closed) say(msgs, ["Bu sürümün yerine yeni sürüm geldi; işlem yeni sürümde yapılır."], "alert-info");

    const custBox = customerSection(d);
    if (custBox) box.append(custBox);
    box.append(actions(d));
  }

  // ---------- cari bekleyen kayıt: kart seç / aç / yeniden kontrol ----------
  function customerSection(d) {
    const f = d.customer_form, x = d.record;
    if (!f) return null;
    const out = el("div", {});
    const code = el("input", { maxlength: "30", placeholder: "Cari kodu (ör. 120.01.001)", value: f.chosen || "", "aria-label": "Cari kodu" });
    const choose = btn("Bu kartı kullan", "btn-primary", "check", async () => {
      if (!code.value.trim()) { clear(out); say(out, ["Cari kodunu yazın."]); return; }
      await post(out, "Kart kontrol ediliyor…", recApi(x.id, "choose-customer"), { code: code.value.trim() }, x.id,
        (r) => ({ ok: [r.state === "pending_approval" ? "Cari seçildi; satış onay bekliyor." : "Cari seçildi."] }));
    });
    const field = (lbl, input, req, wide) => el("label", { class: wide ? "span2" : null },
      el("span", { class: "lbl" }, lbl, req ? el("span", { class: "req", "aria-hidden": "true", text: " *" }) : null), input);
    const inp = {
      name: el("input", { maxlength: "250", value: f.name || "" }),
      tax: el("input", { value: f.tax_number }),
      office: el("input", { maxlength: "250" }),
      address: el("textarea", { rows: "2", maxlength: "250" }),
      city: el("input", { maxlength: "25" }),
      district: el("input", { maxlength: "25" }),
      phone: el("input", { type: "tel", inputmode: "tel", maxlength: "20" }),
      email: el("input", { type: "email", inputmode: "email", maxlength: "60" }),
    };
    inp.tax.disabled = true;   // numara satıştan gelir; değiştirilemez
    const writes = !!state.me.card_write;
    const create = btn(writes ? "Kaydet ve cariyi aç" : "Kaydet (prova)", "btn-success", "check", async () => {
      if (sk.busy) return;
      sk.busy = true;
      clear(out).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Cari WOLVOX'ta açılıyor…"));
      let r;
      try {
        r = await api(recApi(x.id, "customer"), { method: "POST", body: {
          name: inp.name.value.trim(), tax_office: inp.office.value.trim(), address: inp.address.value.trim(), city: inp.city.value.trim(),
          district: inp.district.value.trim(), phone: inp.phone.value.trim() || null, email: inp.email.value.trim() || null } });
      } catch (e) {
        sk.busy = false;
        await load();
        await openRecord(x.id, { error: [e.message + " Cari açılmış olabilir; durumu kontrol edin."] });
        return;
      }
      sk.busy = false;
      if (r.error_code && !r.ok) { clear(out); say(out, r.errors && r.errors.length ? r.errors : ["Cari açılamadı."]); say(out, r.warnings, "alert-warn"); return; }
      await load();
      const rec = r.record || {};
      await openRecord(x.id, r.dry_run ? { warn: ["Prova modu: cari WOLVOX'ta açılmadı. " + (r.warnings || []).join(" ")] }
        : r.record_status && r.record_status !== 200 ? { ok: ["Cari açıldı: " + r.card_code + "."], warn: ["Satış henüz onaya düşmedi: " + (rec.errors || []).join(" ")] }
        : { ok: ["Cari açıldı: " + r.card_code + ". Satış onay bekliyor."], warn: r.warnings || [] });
    });
    return el("section", { class: "uz-new-customer" },
      el("strong", { text: "Cari bekliyor" }),
      el("p", { class: "muted", text: "Aynı vergi / TC numarasında WOLVOX'ta kart varsa kodunu yazıp seçin (numara satıştakiyle tutmalı). Yoksa bilgileri tamamlayıp yeni cari açın. Kart WOLVOX'tan elle açıldıysa \"Yeniden kontrol et\" deyin." }),
      el("div", { class: "uz-buttons" }, code, choose),
      el("div", { class: "form-grid" }, field("Firma ünvanı", inp.name, true, true), field("Vergi / TC numarası", inp.tax, true),
        field("Vergi dairesi", inp.office, true), field("Adres", inp.address, true, true), field("İl", inp.city, true), field("İlçe", inp.district, true),
        field("Telefon", inp.phone), field("E-posta", inp.email)),
      out, el("div", { class: "form-actions" }, create));
  }

  // ---------- onay / ret / yeniden kontrol ----------
  function actions(d) {
    const x = d.record, c = x.customer || {};
    const area = el("div", { class: "uz-action-area" }), out = el("div", {});
    const writes = !(state.me.dry_run || !state.me.write_allowed);
    const effect = !writes ? "Prova modu: WOLVOX'a yazılmaz, yalnızca kontrol edilir."
      : state.me.e_belge && state.me.edm_upload ? "Onaylayınca fatura WOLVOX'a yazılır ve EDM'ye TASLAK yüklenir. Resmi gönderimi EDM portalından siz yaparsınız."
      : "Onaylayınca fatura WOLVOX'a yazılır. EDM yüklemesi kapalı: EDM'ye hiçbir şey gitmez.";
    const retry = x.failure_stage === "write";

    const idle = () => {
      clear(out);
      const b = el("div", { class: "uz-buttons" });
      if (d.can_approve) b.append(btn(retry ? "Yeniden dene" : "Onayla", "btn-success btn-lg", "check", askApprove));
      if (x.customer_pending && !x.closed) b.append(btn("Yeniden kontrol et", "btn-ghost btn-lg", "refresh", () =>
        post(out, "WOLVOX'ta cari aranıyor…", recApi(x.id, "recheck"), {}, x.id, (r) => ({ ok: [r.state === "pending_approval" ? "Cari bulundu; satış onay bekliyor." : "Kontrol edildi."] }))));
      if (d.can_reject) b.append(btn("Reddet", "btn-ghost btn-lg", "x", askReject));
      clear(area).append(b);
    };

    const askApprove = () => {
      clear(out);
      let rate = null, checked = null;
      const parts = [];
      if (c.currency === "$") {
        rate = el("input", { inputmode: "decimal", "aria-label": "Dolar kuru" });
        parts.push(el("label", {}, "Dolar kuru (1 $ = ₺) · cari dolar takipli, fatura TL kesilir", rate));
      }
      if (retry) {
        checked = el("input", { type: "checkbox" });
        parts.push(el("label", { class: "check-line" }, checked, el("span", { text: "WOLVOX'ta bu faturanın oluşmadığını kontrol ettim." })));
      }
      parts.push(el("div", { class: "alert alert-info" }, el("div", { text: effect })));
      parts.push(el("div", { class: "uz-buttons" },
        btn(writes ? "Evet, onayla" : "Evet, prova et", "btn-success btn-lg", "check", () => {
          const body = { content_hash: d.content_hash };
          if (rate) {
            const v = parseTr(rate.value);
            if (!(v > 0)) { clear(out); say(out, ["Dolar kurunu girin."]); return; }
            body.exchange_rate = Math.round(v * 10000) / 10000;
          }
          if (retry) {
            if (!checked.checked) { clear(out); say(out, ["Önce WOLVOX'ta faturanın oluşmadığını kontrol edip kutuyu işaretleyin."]); return; }
            body.confirm_not_in_wolvox = true;
          }
          post(out, "Onaylanıyor… (WOLVOX ve EDM'ye bağlanılıyor)", recApi(x.id, "approve"), body, x.id, (r) => ({
            ok: r.dry_run ? [] : r.ok ? [r.e_invoice && r.e_invoice.invoice_no ? "Onaylandı. EDM'ye taslak yüklendi: " + r.e_invoice.invoice_no : "Onaylandı. Fatura WOLVOX'a yazıldı."] : [],
            error: r.errors || [], warn: (r.dry_run ? ["Prova modu: WOLVOX'a yazılmadı."] : []).concat(r.warnings || []),
          }));
        }),
        btn("Vazgeç", "btn-ghost btn-lg", null, idle)));
      clear(area).append(...parts);
    };

    const askReject = () => {
      clear(out);
      const reason = el("textarea", { rows: "3", maxlength: "500", placeholder: "Neyin düzeltilmesi gerekiyor? Yönetim paneli bu gerekçeyi görür." });
      clear(area).append(el("label", {}, "Ret gerekçesi", reason),
        el("div", { class: "uz-buttons" },
          btn("Evet, reddet", "btn-danger-solid", null, () => {
            if (reason.value.trim().length < 3) { clear(out); say(out, ["Gerekçe en az 3 karakter olmalı."]); return; }
            post(out, "Reddediliyor…", recApi(x.id, "reject"), { reason: reason.value.trim() }, x.id,
              () => ({ ok: ["Satış reddedildi. Yönetim paneli düzeltip yeni sürüm gönderebilir."] }));
          }),
          btn("Vazgeç", "btn-ghost", null, idle)));
    };

    idle();
    return el("div", { class: "uz-actions" }, area, out);
  }

  /** POST çağrısı → liste ve ayrıntı yeniden okunur; sonuç bildirim olarak ayrıntının üstünde gösterilir. */
  async function post(out, text, path, body, id, toNotice) {
    if (sk.busy) return;
    sk.busy = true;
    clear(out).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), text));
    let r;
    try { r = await api(path, { method: "POST", body }); }
    catch (e) {
      sk.busy = false;
      await load();
      await openRecord(id, { error: [e.message + " İşlemin sonucunu aşağıdaki durumdan kontrol edin."] });
      return;
    }
    sk.busy = false;
    if (r.error_code && r.ok === undefined) {   // personel hatası (onayın kendi sonucu ok alanıyla gelir)
      clear(out); say(out, r.errors && r.errors.length ? r.errors : ["İşlem yapılamadı."]); return; }
    await load();
    await openRecord(id, toNotice(r));
  }

  // ---------- ürün eşlemesi: YP ürün kodu → Mila stok kartı (bu şirkette) ----------
  async function loadProducts(seq) {
    $("sk-detail").hidden = true;
    sk.open = null;
    clear($("sk-list")).append(el("div", { class: "row muted" }, el("span", { class: "spinner" }), "Eşlemeler yükleniyor…"));
    let r;
    try { r = await api("/sales/products"); }
    catch (e) { if (seq === sk.seq) { clear($("sk-list")); say($("sk-warnings"), [e.message]); } return; }
    if (seq !== sk.seq) return;
    if (r.error_code) { clear($("sk-list")); say($("sk-warnings"), r.errors); return; }
    sk.products = r;
    renderProducts();
  }

  function renderProducts() {
    const r = sk.products, list = clear($("sk-list")), head = clear($("sk-summary"));
    head.append(el("div", {}, el("h2", { text: (r.items || []).length + " eşleme" }),
      el("span", { class: "muted", text: "Yönetim panelindeki ürün kodu bu şirketteki stok kartına bağlanır; birim ve KDV oranı stok kartından gelir." })));
    const out = el("div", {});
    if (r.can_edit) {
      const product = el("input", { maxlength: "64", placeholder: "Ürün kodu (YP)", "aria-label": "Ürün kodu" });
      const stock = el("input", { maxlength: "50", placeholder: "Stok kodu (WOLVOX)", "aria-label": "Stok kodu" });
      list.append(el("div", { class: "uz-buttons" }, product, stock, btn("Eşle", "btn-primary", "check", async () => {
        clear(out);
        let x;
        try { x = await api("/sales/products", { method: "POST", body: { product_code: product.value.trim(), stock_code: stock.value.trim() } }); }
        catch (e) { say(out, [e.message]); return; }
        if (x.error_code) { say(out, x.errors); return; }
        await loadProducts(++sk.seq);
        say($("sk-warnings"), [x.product_code + " → " + x.stock_code + " (" + (x.stock_name || "") + ", KDV %" + x.vat_rate + ")"], "alert-ok");
      })), out);
    } else {
      list.append(el("div", { class: "alert alert-info" }, el("div", { text: "Eşlemeyi yalnız yetkili kullanıcılar değiştirebilir." })));
    }
    if (!(r.items || []).length) { list.append(el("div", { class: "list-empty", text: "Henüz eşleme yok. Eşlenmemiş ürünle gelen satış \"ürün bilinmiyor\" hatasıyla geri çevrilir." })); return; }
    list.append(el("div", { class: "table-wrap" }, el("table", { class: "table" },
      el("thead", {}, el("tr", {}, el("th", { text: "Ürün kodu" }), el("th", { text: "Stok kodu" }), el("th", { text: "Değiştiren" }), el("th"))),
      el("tbody", {}, r.items.map((m) => el("tr", {},
        el("td", { text: m.product_code }), el("td", { text: m.stock_code }), el("td", {}, el("span", { text: m.by || "-" }), el("small", { text: shortTime(m.at) })),
        el("td", { class: "actions" }, r.can_edit ? btn("Kaldır", "btn-ghost btn-sm", "trash", async () => {
          clear(out);
          let x;
          try { x = await api("/sales/products/remove", { method: "POST", body: { product_code: m.product_code } }); }
          catch (e) { say(out, [e.message]); return; }
          if (x.error_code) { say(out, x.errors); return; }
          await loadProducts(++sk.seq);
        }) : null)))))));
  }

  // ---------- bağlama ----------
  $("sk-refresh").addEventListener("click", () => { sk.open = null; $("sk-detail").hidden = true; load(); });
  for (const b of document.querySelectorAll("#sk-filter button")) b.addEventListener("click", () => {
    const was = sk.filter;
    sk.filter = b.dataset.v;
    for (const o of document.querySelectorAll("#sk-filter button")) o.classList.toggle("active", o === b);
    if (sk.filter === "products" || was === "products") load(); else renderList();
  });

  function enter() {
    sk.open = null;
    $("sk-detail").hidden = true;
    if (!on()) {
      clear($("sk-summary")); clear($("sk-warnings"));
      clear($("sk-list")).append(el("div", { class: "list-empty", text: "Bu şirkette satış kapısı açık değil." }));
      return;
    }
    load();
  }

  window.__kfSales = { enter, refreshBadge };
  if (state.me && location.hash === "#satis-kapisi") enter();
  else if (state.me && on()) refreshBadge();
})();
