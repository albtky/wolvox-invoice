#!/usr/bin/env python3
"""Gerçek yığın denemesi için tohum belgeler: iki şirketin SQLite depolarına (API açıldıktan sonra tablolar vardır) birer teklif / sipariş yazar.
WOLVOX (Firebird) bu denemede yoktur; çıktı stok kodu + cari ünvanıyla üretilir (WOLVOX okunamazsa yumuşak düşme de böylece denenir).
Kullanım: seed.py <api çalışma klasörü>   (data/submissions.db = 001, data/submissions-007.db = 007)"""
import datetime
import json
import os
import sqlite3
import sys

run = sys.argv[1]
today = datetime.date.today()


def line(code, desc, qty, price, incl, vat, disc):
    # SubmissionStore belge satırları camelCase (JsonSerializerDefaults.Web)
    return {"stockCode": code, "description": desc, "barcode": None, "unit": "ADET", "quantity": qty, "price": price,
            "priceIncludesVat": incl, "vatRate": vat, "discountRate": disc}


def seed(db, tag, docs):
    con = sqlite3.connect(db)
    now = datetime.datetime.now().isoformat()
    for (id_, typ, no, cust_code, cust_name, lines, tot) in docs:
        con.execute(
            """INSERT OR REPLACE INTO documents(id, doc_type, doc_no, status, customer_code, customer_name, doc_date, valid_until, price_currency, note, lines_json,
               total_excl, total_vat, total_gross, from_id, to_id, invoice_external_id, invoice_no, invoiced_at, created_by, created_at, updated_at)
               VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,NULL,NULL,NULL,NULL,NULL,'tohum',?,?)""",
            (id_, typ, no, "DRAFT" if typ == "QUOTE" else "OPEN", cust_code, cust_name, today.isoformat(),
             (today + datetime.timedelta(days=30)).isoformat(), "TRY", tag + " tohum belge", json.dumps(lines),
             str(tot[0]), str(tot[1]), str(tot[2]), now, now))
    con.commit()
    con.close()


# 001: teklif (iskontolu + farklı KDV; net 370, KDV 64, toplam 434) ve sipariş
seed(os.path.join(run, "data/submissions.db"), "001", [
    ("a1" * 16, "QUOTE", "TKL-2026-0001", "PBE1", "ACME LTD ŞTİ.",
     [line("ST1", "Mamul Kutu", 3, 100, False, 20, 10), line("ST2", "Ham Madde İşçilik", 2, 50, False, 10, 0)], (370, 64, 434)),
    ("b2" * 16, "ORDER", "SIP-2026-0001", "PBE1", "ACME LTD ŞTİ.", [line("ST1", "Mamul Kutu", 1, 120, True, 20, 0)], (100, 20, 120)),
])
# 007: yalnızca bir teklif (başka şirketin belgesi burada görünmemeli)
seed(os.path.join(run, "data/submissions-007.db"), "007", [
    ("c3" * 16, "QUOTE", "TKL-2026-0001", "YZ1", "Yz Müşteri A.Ş.", [line("YS1", "Robot kol bakım hizmeti", 1, 1000, False, 20, 0)], (1000, 200, 1200)),
])
print("tohum belgeler yazıldı")
