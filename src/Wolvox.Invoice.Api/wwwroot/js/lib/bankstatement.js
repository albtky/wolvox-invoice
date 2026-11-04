"use strict";
// Banka hesap ekstresi (Garanti BBVA "hesap hareketleri" .xls) → hareket listesi. Başlık satırı ("Tarih / Açıklama / Tutar …") aranarak bulunur;
// sütun sırası değişse de adlarla eşlenir. Tarih gg/aa/yyyy → yyyy-aa-gg. Tutar işaretli (+ giriş, − çıkış).
(() => {
  const trUp = (s) => String(s ?? "").replace(/\s+/g, " ").trim().toLocaleUpperCase("tr-TR");
  const COLS = { date: ["TARIH", "TARİH"], description: ["ACIKLAMA", "AÇIKLAMA"], label: ["ETIKET", "ETİKET"], amount: ["TUTAR"], balance: ["BAKIYE", "BAKİYE"], receipt_no: ["DEKONT NO", "DEKONT"] };

  function toIsoDate(v) {
    const m = /^(\d{1,2})[./](\d{1,2})[./](\d{4})/.exec(String(v ?? "").trim());
    if (!m) return null;
    const d = +m[1], mo = +m[2], y = +m[3];
    if (mo < 1 || mo > 12 || d < 1 || d > 31) return null;
    return `${y}-${String(mo).padStart(2, "0")}-${String(d).padStart(2, "0")}`;
  }
  function toNum(v) {
    if (typeof v === "number") return v;
    const s = String(v ?? "").replace(/[^\d,.\-]/g, "");
    if (!s) return null;
    const n = Number(s.includes(",") ? s.replace(/\./g, "").replace(",", ".") : s);
    return Number.isFinite(n) ? n : null;
  }
  const round2 = (n) => Math.round(n * 100) / 100;

  // Karşı taraf: Garanti açıklaması "AD SOYAD/ÜNVAN-AÇIKLAMA-FAST-CEP ŞUBE-ref" biçiminde; ilk "-" öncesi. Kart ödemesi, masraf ("KESİNTİ VE EKLERİ") cari değildir.
  function partyOf(description, label) {
    const d = String(description ?? "").trim();
    if (/^K\.?\s?KARTI|^KESİNTİ VE EKLERİ|^KESINTI VE EKLERI/i.test(d)) return "";
    if (/^Kart Ödemesi$/i.test(String(label ?? "").trim())) return "";
    const i = d.indexOf("-");
    return (i > 0 ? d.slice(0, i) : d).replace(/\s+/g, " ").trim().slice(0, 100);
  }

  function parse(rows) {
    let h = -1, idx = {};
    for (let i = 0; i < rows.length && h < 0; i++) {
      const m = {};
      (rows[i] || []).forEach((c, j) => {
        const t = trUp(c);
        for (const [k, names] of Object.entries(COLS)) if (names.map(trUp).includes(t) && !(k in m)) m[k] = j;
      });
      if ("date" in m && "description" in m && "amount" in m) { h = i; idx = m; }
    }
    if (h < 0) throw new Error("Hareket tablosu bulunamadı (Tarih / Açıklama / Tutar başlıkları yok). Garanti'den indirilen hesap hareketleri dosyasını seçin.");

    const info = {};
    for (let i = 0; i < h; i++) {
      const r = rows[i] || [], k = trUp(r[0]), v = String(r[1] ?? "").trim();
      if (k === "IBAN") info.iban = v.replace(/\s+/g, "");
      else if (k === "AD SOYAD") info.holder = v;
      else if (k === "HESAP") { info.account = v; const c = /([A-Z]{2,3})\s*$/.exec(v); info.currency = c ? c[1] : null; }
      else if (k === "ŞUBE" || k === "SUBE") info.branch = v;
      else if (k === "BAŞLANGIÇ" || k === "BASLANGIC") info.from = toIsoDate(v);
      else if (k === "BİTİŞ" || k === "BITIS") info.to = toIsoDate(v);
    }
    const out = [], skipped = [];
    for (let i = h + 1; i < rows.length; i++) {
      const r = rows[i] || [];
      if (r.every((c) => c === null || String(c).trim() === "")) continue;
      const date = toIsoDate(r[idx.date]), amount = toNum(r[idx.amount]);
      if (!date || amount === null || amount === 0) { skipped.push(i + 1); continue; }
      const description = String(r[idx.description] ?? "").replace(/\s+/g, " ").trim();
      const label = idx.label === undefined ? "" : String(r[idx.label] ?? "").trim();
      out.push({
        date, description, label, amount: round2(amount),
        balance: idx.balance === undefined || toNum(r[idx.balance]) === null ? null : round2(toNum(r[idx.balance])),
        receipt_no: idx.receipt_no === undefined ? "" : String(r[idx.receipt_no] ?? "").trim(),
        party: partyOf(description, label),
      });
    }
    return { info, rows: out, skipped };
  }

  const api = { parse, partyOf, toIsoDate, toNum };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else window.KfBankStatement = api;
})();
