"use strict";
// Çalıştır: node tests/js/bank-statement.test.js [gerçek-ekstre.xls]
// Ekstre ayrıştırıcı (KfBankStatement) sentetik satırlarla; dosya yolu verilirse .xls okuyucu (KfXls) da denenir (gerçek dosya git dışıdır).
const assert = require("assert");
const path = require("path");
const www = path.join(__dirname, "..", "..", "src", "Wolvox.Invoice.Api", "wwwroot", "js", "lib");
const B = require(path.join(www, "bankstatement.js"));
const X = require(path.join(www, "xls.js"));

const rows = [
  ["T. GARANTİ BANKASI A.Ş."], [], ["Ad Soyad", "ALİ VELİ   "], ["Hesap", "212 - 1234567 TL"], ["IBAN", "TR87 0006 2000 2120 0006 2952 38"],
  ["Şube", "İZMİT  "], ["Başlangıç", "04/10/2026"], ["Bitiş", "04/11/2026"], [],
  ["Tarih", "Açıklama", "Etiket", "Tutar", "Bakiye", "Dekont No"],
  ["03/11/2026", "K.Kartı Ödeme 9792 **** **** 9017", "Kart Ödemesi", -143000, 300225.28, "d1"],
  ["03/11/2026", "ACME SAN.LTD.-FATURA 12-5761035", "Para Transferi", 67560.06, 443225.28, "d2"],
  ["05/10/2026", "KESİNTİ VE EKLERİ-KREDİ KARTI ÖDEMESİ", "Diğer", -16.76, 135376.58, "d3"],
  [null, null, null, null, null, null],
  ["bozuk", "x", "y", "abc", 1, "d4"],
];
const r = B.parse(rows);
assert.strictEqual(r.info.iban, "TR870006200021200006295238");
assert.strictEqual(r.info.currency, "TL");
assert.strictEqual(r.info.from, "2026-10-04");
assert.strictEqual(r.rows.length, 3);
assert.deepStrictEqual(r.skipped, [15]);
assert.strictEqual(r.rows[0].party, "");                       // kart ödemesi cari değil
assert.strictEqual(r.rows[1].party, "ACME SAN.LTD.");          // ilk "-" öncesi
assert.strictEqual(r.rows[1].amount, 67560.06);
assert.strictEqual(r.rows[1].date, "2026-11-03");
assert.strictEqual(r.rows[2].party, "");                       // masraf
assert.strictEqual(B.toNum("1.234,50"), 1234.5);
assert.throws(() => B.parse([["a", "b"]]), /Hareket tablosu bulunamadı/);
assert.throws(() => X.read(new ArrayBuffer(1024)), /\.xls/);

const file = process.argv[2];
if (file) {
  const b = require("fs").readFileSync(file);
  const p = B.parse(X.read(b.buffer.slice(b.byteOffset, b.byteOffset + b.length)).sheets[0].rows);
  assert.ok(p.rows.length > 0 && /^TR\d{24}$/.test(p.info.iban));
  for (let i = 0; i + 1 < p.rows.length; i++) assert.ok(Math.abs(p.rows[i + 1].balance + p.rows[i].amount - p.rows[i].balance) < 0.005, "bakiye zinciri " + i);
  console.log("gerçek dosya:", p.rows.length, "hareket, bakiye zinciri tutarlı");
}
console.log("tamam");
