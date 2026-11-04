"use strict";
// Kütüphanesiz, salt okunur .xls (BIFF8 / OLE2) okuyucu: bankaların "hesap hareketleri" dışa aktarımı için.
// Yalnızca ilk çalışma sayfasının hücre değerlerini (metin / sayı) okur; formül, biçim ve resimler yok sayılır.
// Kullanım: KfXls.read(arrayBuffer) → { sheets: [{ name, rows: [[hücre|null, …], …] }] }; desteklenmeyen dosyada Error fırlatır.
(() => {
  const SIG = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];

  function readOle(buf) {
    const b = new Uint8Array(buf), dv = new DataView(buf);
    if (b.length < 512 || SIG.some((x, i) => b[i] !== x)) throw new Error("Dosya .xls (Excel 97-2003) biçiminde değil.");
    const secSize = 1 << dv.getUint16(30, true), miniSize = 1 << dv.getUint16(32, true);
    const nFat = dv.getUint32(44, true), dirStart = dv.getUint32(48, true), miniCutoff = dv.getUint32(56, true);
    const miniFatStart = dv.getUint32(60, true), difatStart = dv.getUint32(68, true), nDifat = dv.getUint32(72, true);
    const sec = (i) => (i + 1) * secSize;
    const perSec = secSize / 4;
    const fatSecs = [];
    for (let i = 0; i < 109 && fatSecs.length < nFat; i++) fatSecs.push(dv.getUint32(76 + i * 4, true));
    for (let d = difatStart, n = 0; d < 0xfffffffa && n < nDifat; n++) {
      for (let i = 0; i < perSec - 1 && fatSecs.length < nFat; i++) fatSecs.push(dv.getUint32(sec(d) + i * 4, true));
      d = dv.getUint32(sec(d) + (perSec - 1) * 4, true);
    }
    const fat = [];
    for (const s of fatSecs) for (let i = 0; i < perSec; i++) fat.push(dv.getUint32(sec(s) + i * 4, true));
    const chain = (start, table) => { const out = []; for (let s = start, g = 0; s < 0xfffffffa && g < 1e6; s = table[s], g++) out.push(s); return out; };
    const readStream = (start, size) => {
      const out = new Uint8Array(size); let p = 0;
      for (const s of chain(start, fat)) { const n = Math.min(secSize, size - p); if (n <= 0) break; out.set(b.subarray(sec(s), sec(s) + n), p); p += n; }
      return out;
    };
    const dirBytes = readStream(dirStart, chain(dirStart, fat).length * secSize);
    const ddv = new DataView(dirBytes.buffer);
    const entries = [];
    for (let o = 0; o + 128 <= dirBytes.length; o += 128) {
      const len = ddv.getUint16(o + 64, true);
      let name = "";
      for (let i = 0; i < Math.max(0, len / 2 - 1); i++) name += String.fromCharCode(ddv.getUint16(o + i * 2, true));
      entries.push({ name, type: dirBytes[o + 66], start: ddv.getUint32(o + 116, true), size: ddv.getUint32(o + 120, true) });
    }
    const wb = entries.find((e) => e.type === 2 && (e.name === "Workbook" || e.name === "Book"));
    if (!wb) throw new Error("Excel çalışma kitabı bulunamadı.");
    if (wb.size >= miniCutoff) return readStream(wb.start, wb.size);
    // küçük akış (mini FAT)
    const root = entries[0];
    const rootData = readStream(root.start, root.size);
    const miniFatBytes = readStream(miniFatStart, chain(miniFatStart, fat).length * secSize);
    const mdv = new DataView(miniFatBytes.buffer);
    const miniFat = []; for (let i = 0; i < miniFatBytes.length / 4; i++) miniFat.push(mdv.getUint32(i * 4, true));
    const out = new Uint8Array(wb.size); let p = 0;
    for (const s of chain(wb.start, miniFat)) { const n = Math.min(miniSize, wb.size - p); if (n <= 0) break; out.set(rootData.subarray(s * miniSize, s * miniSize + n), p); p += n; }
    return out;
  }

  function rkValue(v) {
    let n;
    if (v & 2) n = v >> 2;
    else { const t = new DataView(new ArrayBuffer(8)); t.setUint32(4, v & 0xfffffffc, true); n = t.getFloat64(0, true); }
    return v & 1 ? Math.round(n) / 100 : n;
  }

  function parseSst(chunks) {
    // chunks: SST ve CONTINUE kayıtlarının veri parçaları; bir dize parçalar arasında bölünebilir (yeni parça bir bayt "bayraklar" ile başlar)
    let ci = 0, p = 0, d = chunks[0];
    const next = () => { ci++; d = chunks[ci]; p = 0; };
    const u8 = () => { if (p >= d.length) next(); return d[p++]; };
    const u16 = () => { const a = u8(); return a | (u8() << 8); };
    const u32 = () => { const a = u16(); return (a | (u16() << 16)) >>> 0; };
    u32(); const unique = u32();
    const out = [];
    for (let k = 0; k < unique && ci < chunks.length; k++) {
      const cch = u16(), flags = u8();
      let hi = flags & 1, rich = flags & 8 ? u16() : 0, ext = flags & 4 ? u32() : 0, s = "", left = cch;
      while (left > 0) {
        if (p >= d.length) { next(); hi = d[p++] & 1; }
        const avail = d.length - p, bytes = hi ? 2 : 1, n = Math.min(left, Math.floor(avail / bytes));
        for (let i = 0; i < n; i++) { s += String.fromCharCode(hi ? d[p] | (d[p + 1] << 8) : d[p]); p += bytes; }
        left -= n;
        if (left > 0 && n === 0) { next(); hi = d[p++] & 1; }
      }
      // zengin biçim ve fonetik veri: atla (parça sınırını geçebilir)
      let skip = rich * 4 + ext;
      while (skip > 0 && ci < chunks.length) { if (p >= d.length) { next(); continue; } const n = Math.min(skip, d.length - p); p += n; skip -= n; }
      out.push(s);
    }
    return out;
  }

  function read(buf) {
    const wb = readOle(buf);
    const dv = new DataView(wb.buffer, wb.byteOffset, wb.byteLength);
    const sheets = [];   // BOUNDSHEET: ad + konum
    let sst = [], pos = 0;
    // 1) kayıtları gez
    const recs = [];
    while (pos + 4 <= wb.length) {
      const id = dv.getUint16(pos, true), len = dv.getUint16(pos + 2, true);
      recs.push({ id, pos: pos + 4, len });
      pos += 4 + len;
    }
    for (let i = 0; i < recs.length; i++) {
      const r = recs[i];
      if (r.id === 0x85) {
        const off = dv.getUint32(r.pos, true), type = wb[r.pos + 5], cch = wb[r.pos + 6], hi = wb[r.pos + 7] & 1;
        let name = ""; for (let k = 0; k < cch; k++) name += hi ? String.fromCharCode(dv.getUint16(r.pos + 8 + k * 2, true)) : String.fromCharCode(wb[r.pos + 8 + k]);
        if (type === 0) sheets.push({ name, off, rows: [] });
      } else if (r.id === 0xfc) {
        const chunks = [wb.subarray(r.pos, r.pos + r.len)];
        while (i + 1 < recs.length && recs[i + 1].id === 0x3c) { i++; chunks.push(wb.subarray(recs[i].pos, recs[i].pos + recs[i].len)); }
        sst = parseSst(chunks);
      }
    }
    if (!sheets.length) throw new Error("Çalışma sayfası bulunamadı.");
    // 2) hücreleri oku (yalnızca ilk sayfa yeter; hepsi ucuz)
    for (const sh of sheets) {
      const start = recs.findIndex((r) => r.pos - 4 === sh.off);
      if (start < 0) continue;
      const set = (row, col, v) => { if (row > 65535 || col > 255) return; const rs = sh.rows; while (rs.length <= row) rs.push([]); rs[row][col] = v; };
      for (let i = start + 1; i < recs.length && recs[i].id !== 0x0a; i++) {
        const r = recs[i], p = r.pos;
        if (r.id === 0xfd) set(dv.getUint16(p, true), dv.getUint16(p + 2, true), sst[dv.getUint32(p + 6, true)] ?? "");
        else if (r.id === 0x203) set(dv.getUint16(p, true), dv.getUint16(p + 2, true), dv.getFloat64(p + 6, true));
        else if (r.id === 0x27e) set(dv.getUint16(p, true), dv.getUint16(p + 2, true), rkValue(dv.getUint32(p + 6, true)));
        else if (r.id === 0xbd) {
          const row = dv.getUint16(p, true), c0 = dv.getUint16(p + 2, true), n = (r.len - 6) / 6;
          for (let k = 0; k < n; k++) set(row, c0 + k, rkValue(dv.getUint32(p + 4 + k * 6 + 2, true)));
        } else if (r.id === 0x204) {
          const cch = dv.getUint16(p + 6, true), hi = wb[p + 8] & 1; let s = "";
          for (let k = 0; k < cch; k++) s += hi ? String.fromCharCode(dv.getUint16(p + 9 + k * 2, true)) : String.fromCharCode(wb[p + 9 + k]);
          set(dv.getUint16(p, true), dv.getUint16(p + 2, true), s);
        }
      }
      sh.rows = sh.rows.map((r) => Array.from(r, (v) => (v === undefined ? null : v)));
    }
    return { sheets: sheets.map(({ name, rows }) => ({ name, rows })) };
  }

  const api = { read };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else window.KfXls = api;
})();
