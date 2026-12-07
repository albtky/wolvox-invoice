using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;

/// <summary>
/// Cari tahsilat / tediye keşfi (docs/collection-payment-module.md). Komutların tamamı SALT OKUNUR:
/// cari-hr-scan = CARIHR hareket türlerinin dökümü, cari-hr-show = bir cari hareketin ve bağlı kasa/banka hareketlerinin dolu alanları.
/// </summary>
static class CollectionCommands
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> RunAsync(string[] args, WolvoxReadOnlyDb db) => args[0] switch
    {
        "cari-hr-scan" => await Scan(args, db),
        "cari-hr-show" => await Show(args, db),
        "counters-list" => await Counters(db),
        "bank-accounts" => await BankAccounts(db),
        "collection-tl-scan" => await TlScan(args, db),
        "cari-hr-deleted" => await Deleted(args, db),
        "stock-price" => await StockPriceCheck(args, db),
        "stock-web-scan" => await StockWebScan(db),
        "row-dump" => await RowDump(args, db),
        "stock-refs" => await StockRefs(args, db),
        "stock-web-detail" => await StockWebDetail(db),
        "collection-capture-defaults" => await CaptureDefaults(args, db),
        "collection-plan" => await PlanCompare(args, db),
        _ => 2,
    };

    private static string ProfilePath() => Path.Combine(CliRoot.Dir, "config", "wolvox-collection-zeros.json");

    /// <summary>WOLVOX'un tahsilat/tediye kayıtlarında açıkça 0 / '' yazdığı kolonların profili. Yalnızca config/ dosyasına yazar.</summary>
    private static async Task<int> CaptureDefaults(string[] args, WolvoxReadOnlyDb db)
    {
        var ids = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).Select(long.Parse).ToList();
        if (ids.Count == 0) { Console.Error.WriteLine("collection-capture-defaults <CARIHR.BLKODU...>"); return 2; }
        var refs = new List<Wolvox.Invoice.Adapters.Wolvox.Write.GoldenInvoiceReader.GoldenInvoice>();
        foreach (var id in ids) refs.Add(await new Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionGoldenReader(db).ReadAsync(id));
        var profile = Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Capture(refs);
        profile.Save(ProfilePath());
        foreach (var (t, cols) in profile.Tables) Console.WriteLine($"{t}: {cols.Count} kolon ({string.Join(", ", cols.Keys)})");
        Console.WriteLine($"Yazıldı: {ProfilePath()}");
        return 0;
    }

    /// <summary>Referans hareketten girdiyi kurar, planı üretir, alan alan karşılaştırır (yazmaz). <c>--profile-from a,b</c> geçici profil.</summary>
    private static async Task<int> PlanCompare(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("collection-plan <CARIHR.BLKODU> [--profile-from a,b]"); return 2; }
        var gr = new Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionGoldenReader(db);
        var golden = await gr.ReadAsync(id);
        var h = golden.Tables["CARIHR"][0];
        string? S(object? o) => (o as string)?.Trim();
        decimal D(object? o) => o is null ? 0m : Convert.ToDecimal(o, Inv);
        var kind = D(h.GetValueOrDefault("KPB_ATUT")) != 0 ? Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionKind.Collection : Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionKind.Payment;
        var isC = kind == Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionKind.Collection;
        var tl = D(h.GetValueOrDefault(isC ? "KPB_ATUT" : "KPB_BTUT"));
        var fx = D(h.GetValueOrDefault(isC ? "DVZ_ATUT" : "DVZ_BTUT"));
        var useFx = Convert.ToInt32(h.GetValueOrDefault("DOVIZ_KULLAN") ?? 0, Inv) == 1;
        var rate = useFx ? new Wolvox.Invoice.Adapters.Wolvox.Write.ExchangeRate(S(h["DOVIZ_BIRIMI"])!, D(h["DOVIZ_ALIS"]), D(h["DOVIZ_SATIS"]), (DateTime)h["TARIHI"]!) : null;
        var ids = await new Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionWriteService(db).ReadCounterIdsAsync();
        var counter = await new Wolvox.Invoice.Adapters.Wolvox.Write.WolvoxWriteContextReader(db).ReadCounterAsync(ids.Single());
        var input = new Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionInput(kind, Convert.ToInt64(h["BLCRKODU"], Inv), S(h["KASA_ADI"])!, (DateTime)h["TARIHI"]!, (DateTime)h["KAYIT_TARIHI"]!,
            S(h.GetValueOrDefault("KAYDEDEN")) ?? "SYSDBA", S(h.GetValueOrDefault("ACIKLAMA")), tl, rate, useFx ? fx : null, counter,
            !useFx && !string.IsNullOrWhiteSpace(S(h.GetValueOrDefault("DOVIZ_BIRIMI"))) ? S(h["DOVIZ_BIRIMI"]) : null,
            MoneyForeign: useFx && D(h.GetValueOrDefault("KPBDVZ")) == 0, AccountForeign: useFx && D(h.GetValueOrDefault("DOVIZ_HES_ISLE")) == 1);
        var plan = Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionPlanBuilder.Build(input);

        var from = Opt(args, "--profile-from");
        var profile = from is null ? Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Load(ProfilePath())
            : Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Capture(await Task.WhenAll(from.Split(',').Select(x => gr.ReadAsync(long.Parse(x, Inv)))));
        profile.Apply(plan);

        var results = Wolvox.Invoice.Adapters.Wolvox.Collection.CollectionGoldenReader.Compare(plan, golden, counter);
        Console.WriteLine($"CARIHR {id} ({(isC ? "tahsilat" : "tediye")}, {(useFx ? "döviz" : "TL")}): {S(h["EVRAK_NO"])}");
        foreach (var grp in results.GroupBy(r => r.Table))
            Console.WriteLine($"  {grp.Key}: eşleşen {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Match)} · farklı {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Mismatch)}"
                              + $" · planda eksik {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.MissingInPlan)} · planda fazla {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.ExtraInPlan)}"
                              + $" · tetikleyici {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.TriggerSet)}");
        var problems = results.Where(r => r.Verdict is Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Mismatch or Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.MissingInPlan or Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.ExtraInPlan).ToList();
        foreach (var r in problems) Console.WriteLine($"  FARK {r.Verdict} {r.Table}.{r.Column} (plan {r.Plan ?? "∅"} / WOLVOX {r.Golden ?? "∅"})");
        if (problems.Count == 0) Console.WriteLine("  Fark yok: plan referans kayıtla birebir.");
        return problems.Count == 0 ? 0 : 3;
    }

    private static async Task<long> Count(WolvoxReadOnlyDb db, string sql) => await db.QueryAsync(sql, null, async r => { await r.ReadAsync(); return r.GetInt64(0); });

    /// <summary>Web'de görünür stokların resim / e-ticaret açıklaması / kategori / varyant ile kesişimi (WOLVOX'un web+resim alanlarını anlamak için). Salt okunur.</summary>
    private static async Task<int> StockWebDetail(WolvoxReadOnlyDb db)
    {
        Console.WriteLine($"  web=1: {await Count(db, "SELECT COUNT(*) FROM STOK WHERE WEBDE_GORUNSUN = 1")}");
        Console.WriteLine($"  web=1 ve resim yolu dolu: {await Count(db, "SELECT COUNT(*) FROM STOK WHERE WEBDE_GORUNSUN = 1 AND RESIM_YOLU IS NOT NULL AND TRIM(RESIM_YOLU) <> ''")}");
        Console.WriteLine($"  resim yolu dolu (tümü): {await Count(db, "SELECT COUNT(*) FROM STOK WHERE RESIM_YOLU IS NOT NULL AND TRIM(RESIM_YOLU) <> ''")}");
        Console.WriteLine($"  web=1 ve e-ticaret açıklaması dolu: {await Count(db, "SELECT COUNT(*) FROM STOK WHERE WEBDE_GORUNSUN = 1 AND ETICARET_ACIKLAMA IS NOT NULL")}");
        Console.WriteLine($"  e-ticaret açıklaması dolu (tümü): {await Count(db, "SELECT COUNT(*) FROM STOK WHERE ETICARET_ACIKLAMA IS NOT NULL")}");
        Console.WriteLine($"  web=1 ve STOK_KATEGORI kaydı var: {await Count(db, "SELECT COUNT(*) FROM STOK S WHERE S.WEBDE_GORUNSUN = 1 AND EXISTS (SELECT 1 FROM STOK_KATEGORI K WHERE K.BLSTKODU = S.BLKODU)")}");
        var webent = await db.QueryAsync("SELECT MODUL, DURUMU, COUNT(*), MIN(TARIHI), MAX(TARIHI) FROM WEBENT_LOG_TABLE GROUP BY 1, 2 ORDER BY 3 DESC", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync()) list.Add($"MODUL={WolvoxReadOnlyDb.GetString(r, 0)} DURUMU={WolvoxReadOnlyDb.GetString(r, 1)} → {r.GetInt64(2)} satır ({(r.IsDBNull(3) ? "" : r.GetDateTime(3).ToString("yyyy-MM-dd"))} .. {(r.IsDBNull(4) ? "" : r.GetDateTime(4).ToString("yyyy-MM-dd"))})");
            return list;
        });
        foreach (var l in webent) Console.WriteLine("  WEBENT_LOG_TABLE: " + l);
        Console.WriteLine($"  STOK_KATEGORI satırı: {await Count(db, "SELECT COUNT(*) FROM STOK_KATEGORI")} · STOK_ETICVARYANT satırı: {await Count(db, "SELECT COUNT(*) FROM STOK_ETICVARYANT")}");
        var dirs = await db.QueryAsync("SELECT RESIM_YOLU FROM STOK WHERE RESIM_YOLU IS NOT NULL AND TRIM(RESIM_YOLU) <> ''", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync()) list.Add(WolvoxReadOnlyDb.GetString(r, 0) ?? "");
            return list;
        });
        foreach (var g in dirs.GroupBy(p => { var i = p.LastIndexOf('\\'); return i > 0 ? p[..i] : "(klasörsüz: " + p + ")"; }).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  resim klasörü: {g.Key} × {g.Count()}");
        return 0;
    }

    /// <summary>Bir stok kartına başvuran tüm tablolar (BLSTKODU / STOKKODU / BARKODU kolonları) ve satır sayıları; resim/web kaydının nerede tutulduğunu bulmak için. Salt okunur.</summary>
    private static async Task<int> StockRefs(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 4 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("stock-refs <STOK.BLKODU> <STOKKODU> <BARKOD>"); return 2; }
        var code = args[2]; var barcode = args[3];
        var cols = await db.QueryAsync("""
            SELECT TRIM(F.RDB$RELATION_NAME), TRIM(F.RDB$FIELD_NAME)
            FROM RDB$RELATION_FIELDS F JOIN RDB$RELATIONS R ON R.RDB$RELATION_NAME = F.RDB$RELATION_NAME
            WHERE COALESCE(R.RDB$SYSTEM_FLAG, 0) = 0 AND R.RDB$VIEW_BLR IS NULL
              AND (F.RDB$FIELD_NAME STARTING WITH 'BLSTKODU' OR TRIM(F.RDB$FIELD_NAME) IN ('STOKKODU', 'BARKODU', 'STOK_KODU', 'BLSTOKKODU', 'BLSTKODU1'))
            ORDER BY 1, 2
            """, null, async r =>
        {
            var list = new List<(string T, string C)>();
            while (await r.ReadAsync()) list.Add((WolvoxReadOnlyDb.GetString(r, 0)!, WolvoxReadOnlyDb.GetString(r, 1)!));
            return list;
        });
        foreach (var (t, c) in cols)
        {
            if (t is "STOK" or "STOKHR" or "FATURAHR") continue;   // hareket tabloları gürültü
            try
            {
                var isId = c.StartsWith("BL", StringComparison.Ordinal);
                var n = await db.QueryAsync($"SELECT COUNT(*) FROM {t} WHERE {c} = @v", p => p.Add("@v", isId ? id : c == "BARKODU" ? barcode : code), async r => { await r.ReadAsync(); return r.GetInt64(0); });
                if (n > 0) Console.WriteLine($"  {t}.{c} → {n} satır");
            }
            catch (Exception ex) { Console.WriteLine($"  {t}.{c} → okunamadı ({ex.Message.Split('\n')[0]})"); }
        }
        return 0;
    }

    /// <summary>Tablodan koşula uyan ilk satırlar, dolu alanlar. Tablo/kolon adı yalnızca [A-Z0-9_]. Salt okunur.</summary>
    private static async Task<int> RowDump(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 4 || !System.Text.RegularExpressions.Regex.IsMatch(args[1], "^[A-Z0-9_]+$") || !System.Text.RegularExpressions.Regex.IsMatch(args[2], "^[A-Z0-9_]+$"))
        { Console.Error.WriteLine("row-dump <TABLO> <KOLON> <değer> [--limit n]"); return 2; }
        var limit = int.Parse(Opt(args, "--limit") ?? "3", Inv);
        var rows = await db.QueryAsync($"SELECT FIRST {Math.Clamp(limit, 1, 20)} * FROM {args[1]} WHERE {args[2]} = @v", p => p.Add("@v", long.TryParse(args[3], out var n) ? n : args[3]), async r =>
        {
            var list = new List<Dictionary<string, object?>>();
            while (await r.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i).Trim()] = r.IsDBNull(i) ? null : r.GetValue(i);
                list.Add(row);
            }
            return list;
        });
        foreach (var row in rows)
        {
            Console.WriteLine("  #");
            foreach (var (col, val) in row)
            {
                var s = val switch { null => null, string str => str.TrimEnd(), byte[] b => $"<{b.Length} byte: {System.Text.Encoding.GetEncoding(1254).GetString(b, 0, Math.Min(b.Length, 120)).Replace('\r', ' ').Replace('\n', ' ')}>", DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", Inv), IFormattable f => f.ToString(null, Inv), _ => val.ToString() };
                if (string.IsNullOrEmpty(s) || s == "0") continue;
                Console.WriteLine($"     {col} = {s}");
            }
        }
        return 0;
    }

    /// <summary>STOK.WEBDE_GORUNSUN / RESIM_YOLU kullanımı ve örnek yollar (resim/web alanı keşfi). Salt okunur.</summary>
    private static async Task<int> StockWebScan(WolvoxReadOnlyDb db)
    {
        var rows = await db.QueryAsync("""
            SELECT COALESCE(WEBDE_GORUNSUN, 0), CASE WHEN RESIM_YOLU IS NOT NULL AND TRIM(RESIM_YOLU) <> '' THEN 'resimli' ELSE '-' END, COUNT(*)
            FROM STOK GROUP BY 1, 2 ORDER BY 3 DESC
            """, null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync()) list.Add($"WEBDE_GORUNSUN={WolvoxReadOnlyDb.GetInt(r, 0)} · {WolvoxReadOnlyDb.GetString(r, 1)} → {r.GetInt64(2)} stok");
            return list;
        });
        foreach (var l in rows) Console.WriteLine("  " + l);
        var samples = await db.QueryAsync("SELECT FIRST 8 STOKKODU, WEBDE_GORUNSUN, RESIM_YOLU FROM STOK WHERE RESIM_YOLU IS NOT NULL AND TRIM(RESIM_YOLU) <> '' ORDER BY BLKODU DESC", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync()) list.Add($"{WolvoxReadOnlyDb.GetString(r, 0)} web={WolvoxReadOnlyDb.GetInt(r, 1)} yol={WolvoxReadOnlyDb.GetString(r, 2)}");
            return list;
        });
        foreach (var l in samples) Console.WriteLine("  örnek: " + l);
        var webs = await db.QueryAsync("SELECT FIRST 4 BLKODU, STOKKODU FROM STOK WHERE WEBDE_GORUNSUN = 1 ORDER BY BLKODU DESC", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync()) list.Add($"BLKODU {r.GetInt64(0)} {WolvoxReadOnlyDb.GetString(r, 1)}");
            return list;
        });
        foreach (var l in webs) Console.WriteLine("  web görünür: " + l);
        return 0;
    }

    /// <summary>Son satış faturası satırı olan stoklarda kart fiyatı 1 ↔ satırdaki KDV hariç birim fiyat (FIYATI'nın KDV hariç olduğunun kanıtı). Salt okunur.</summary>
    private static async Task<int> StockPriceCheck(string[] args, WolvoxReadOnlyDb db)
    {
        var reader = new Wolvox.Invoice.Adapters.Wolvox.StockCount.StockPriceReader(db);
        var rows = await db.QueryAsync("""
            SELECT FIRST 25 H.BLSTKODU, H.KPB_FIYATI, H.KDV_ORANI
            FROM FATURAHR H JOIN FATURA F ON F.BLKODU = H.BLFTKODU
            WHERE F.FATURA_DURUMU = 1 AND COALESCE(F.SILINDI, 0) = 0 AND H.BLSTKODU IS NOT NULL
            ORDER BY H.BLKODU DESC
            """, null, async r =>
        {
            var list = new List<(long, double, double)>();
            while (await r.ReadAsync()) list.Add((r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetDouble(1), r.IsDBNull(2) ? 0 : r.GetDouble(2)));
            return list;
        });
        foreach (var (id, linePrice, vat) in rows.DistinctBy(x => x.Item1))
        {
            var p = await reader.ReadAsync(id);
            if (p is null) continue;
            Console.WriteLine($"{p.Code,-10} kart fiyat1={(p.Price?.ToString(Inv) ?? "∅")} {p.Currency} KDV%={p.VatRate.ToString(Inv)} · son satış satırı KPB_FIYATI={linePrice.ToString(Inv)} KDV%={vat.ToString(Inv)}");
        }
        return 0;
    }

    /// <summary>WOLVOX'ta silinmiş (SILINDI=1) kasa tahsilat/tediye cari hareketleri ve bağlı kasa satırlarının silinme durumu (silme biçimi kanıtı).</summary>
    private static async Task<int> Deleted(string[] args, WolvoxReadOnlyDb db)
    {
        var since = DateTime.Parse(Opt(args, "--since") ?? "2024-01-01", Inv);
        var rows = await db.QueryAsync("""
            SELECT FIRST 15 H.BLKODU, H.EVRAK_NO, H.TARIHI, H.SILINDI, H.DEGISTIREN, H.DEGISTIRME_TARIHI,
                   (SELECT COUNT(*) FROM KASAHR K WHERE K.BLCHKODU = H.BLKODU),
                   (SELECT COUNT(*) FROM KASAHR K WHERE K.BLCHKODU = H.BLKODU AND COALESCE(K.SILINDI, 0) = 1)
            FROM CARIHR H
            WHERE H.ISLEM_TURU = 3 AND COALESCE(H.ENTEGRASYON, '') = '' AND COALESCE(H.SILINDI, 0) = 1 AND H.TARIHI >= @d
            ORDER BY H.BLKODU DESC
            """, p => p.Add("@d", since), async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"CARIHR {r.GetInt64(0)} {WolvoxReadOnlyDb.GetString(r, 1)} · silindi={WolvoxReadOnlyDb.GetInt(r, 3)} · değiştiren {WolvoxReadOnlyDb.GetString(r, 4)} {(r.IsDBNull(5) ? "" : r.GetDateTime(5).ToString("yyyy-MM-dd HH:mm"))} · KASAHR {WolvoxReadOnlyDb.GetInt(r, 6)} (silinmiş {WolvoxReadOnlyDb.GetInt(r, 7)})");
            return list;
        });
        Console.WriteLine($"Silinmiş (SILINDI=1) kasa cari hareketleri: {rows.Count}");
        foreach (var l in rows) Console.WriteLine("  " + l);
        var gone = await db.QueryAsync("""
            SELECT COUNT(*) FROM KASAHR K WHERE COALESCE(K.SILINDI, 0) = 0 AND K.BLCHKODU IS NOT NULL AND K.BLCHKODU <> 0
              AND NOT EXISTS (SELECT 1 FROM CARIHR H WHERE H.BLKODU = K.BLCHKODU) AND K.TARIHI >= @d
            """, p => p.Add("@d", since), async r => { await r.ReadAsync(); return r.GetInt64(0); });
        Console.WriteLine($"Cari hareketi fiziksel olarak yok olan kasa satırı (fiziksel silme belirtisi): {gone}");
        return 0;
    }

    /// <summary>Kasa hareketlerinde cari döviz takibi × hareketin DOVIZ_KULLAN/DOVIZ_BIRIMI/DVZ dolu mu kırılımı (TL girilen dövizli cari kanıtı).</summary>
    private static async Task<int> TlScan(string[] args, WolvoxReadOnlyDb db)
    {
        var since = DateTime.Parse(Opt(args, "--since") ?? "2025-01-01", Inv);
        var rows = await db.QueryAsync("""
            SELECT COALESCE(C.DOVIZ_KULLAN, 0) AS CARI_DVZ, COALESCE(H.DOVIZ_KULLAN, 0) AS HR_DVZ,
                   CASE WHEN H.DOVIZ_BIRIMI IS NOT NULL AND H.DOVIZ_BIRIMI <> '' THEN 'dolu' ELSE '-' END AS BIRIM,
                   CASE WHEN COALESCE(H.DVZ_ATUT, 0) <> 0 OR COALESCE(H.DVZ_BTUT, 0) <> 0 THEN 'dolu' ELSE '-' END AS DVZ_TUTAR,
                   CASE WHEN COALESCE(H.DOVIZ_SATIS, 0) <> 0 THEN 'dolu' ELSE '-' END AS KUR,
                   COUNT(*), MIN(H.BLKODU), MAX(H.BLKODU)
            FROM CARIHR H LEFT JOIN CARI C ON C.BLKODU = H.BLCRKODU
            WHERE H.ISLEM_TURU = 3 AND COALESCE(H.ENTEGRASYON, '') = '' AND H.TARIHI >= @d AND COALESCE(H.SILINDI, 0) = 0
            GROUP BY 1, 2, 3, 4, 5
            ORDER BY 6 DESC
            """, p => p.Add("@d", since), async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"cari döviz takibi={WolvoxReadOnlyDb.GetInt(r, 0)} · hareket DOVIZ_KULLAN={WolvoxReadOnlyDb.GetInt(r, 1)} · birim {WolvoxReadOnlyDb.GetString(r, 2)} · DVZ tutar {WolvoxReadOnlyDb.GetString(r, 3)} · kur {WolvoxReadOnlyDb.GetString(r, 4)}  → adet {r.GetInt64(5)} (BLKODU {r.GetInt64(6)}..{r.GetInt64(7)})");
            return list;
        });
        foreach (var l in rows) Console.WriteLine("  " + l);
        return 0;
    }

    /// <summary>FATURAFISSAYAC satırları (belge numarası sayaçları) + CARIHR'deki en büyük CH evrak numarası.</summary>
    private static async Task<int> Counters(WolvoxReadOnlyDb db)
    {
        var rows = await db.QueryAsync("SELECT BLKODU, ACIKLAMA, SAYACTIPI, BASAMAK_SAYISI, BASINA_EKLE, SONUNA_EKLE FROM FATURAFISSAYAC ORDER BY BLKODU", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"BLKODU={r.GetInt64(0)} tip='{WolvoxReadOnlyDb.GetString(r, 2)}' ad='{WolvoxReadOnlyDb.GetString(r, 1)}' basamak={WolvoxReadOnlyDb.GetInt(r, 3)} önek='{WolvoxReadOnlyDb.GetString(r, 4)}' sonek='{WolvoxReadOnlyDb.GetString(r, 5)}'");
            return list;
        });
        foreach (var l in rows) Console.WriteLine("  " + l);
        var mx = await db.QueryAsync("SELECT MAX(EVRAK_NO) FROM CARIHR WHERE EVRAK_NO STARTING WITH 'CH'", null, async r => { await r.ReadAsync(); return WolvoxReadOnlyDb.GetString(r, 0); });
        Console.WriteLine($"  CARIHR en büyük 'CH' evrak no: {mx}");
        return 0;
    }

    /// <summary>Banka hesap kartları (BANKA_HESAP: kod, hesap no, tanım, IBAN) ve son 12 ayda BANKAHR kullanımı. SALT OKUNUR; banka modülü Faz 2 keşfi (docs/bank-module.md §4).</summary>
    private static async Task<int> BankAccounts(WolvoxReadOnlyDb db)
    {
        var rows = await db.QueryAsync("SELECT BLKODU, BLBNKODU, HESAP_NO, TANIMI, IBAN_NO FROM BANKA_HESAP ORDER BY BLKODU", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"BLKODU={r.GetInt64(0)} BLBNKODU={WolvoxReadOnlyDb.GetInt(r, 1)} hesap_no='{WolvoxReadOnlyDb.GetString(r, 2)}' tanım='{WolvoxReadOnlyDb.GetString(r, 3)}' IBAN='{WolvoxReadOnlyDb.GetString(r, 4)}'");
            return list;
        });
        Console.WriteLine($"BANKA_HESAP: {rows.Count} kayıt");
        foreach (var l in rows) Console.WriteLine("  " + l);
        var use = await db.QueryAsync("""
            SELECT BLHSKODU, ISLEM_TURU, COUNT(*), MIN(BLKODU), MAX(BLKODU), MAX(TARIHI)
            FROM BANKAHR WHERE COALESCE(SILINDI, 0) = 0 AND TARIHI >= @d GROUP BY 1, 2 ORDER BY 3 DESC
            """, p => p.Add("@d", DateTime.Today.AddMonths(-12)), async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"BLHSKODU={WolvoxReadOnlyDb.GetInt(r, 0)} ISLEM_TURU={WolvoxReadOnlyDb.GetInt(r, 1)} adet={r.GetInt64(2)} BANKAHR.BLKODU {r.GetInt64(3)}..{r.GetInt64(4)} son={r.GetDateTime(5):yyyy-MM-dd}");
            return list;
        });
        Console.WriteLine($"BANKAHR son 12 ay (hesap / işlem türü), {use.Count} grup:");
        foreach (var l in use) Console.WriteLine("  " + l);
        return 0;
    }

    private static string? Opt(string[] a, string n) { var i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    /// <summary>Tarihten beri CARIHR: işlem türü / entegrasyon öneki / ödeme aracı (kasa, banka, çek) / döviz kırılımında adet ve örnek BLKODU.</summary>
    private static async Task<int> Scan(string[] args, WolvoxReadOnlyDb db)
    {
        var since = DateTime.Parse(Opt(args, "--since") ?? "2025-01-01", Inv);
        var rows = await db.QueryAsync("""
            SELECT ISLEM_TURU,
                   COALESCE(SUBSTRING(ENTEGRASYON FROM 1 FOR 4), '') AS ENT,
                   CASE WHEN KASA_ADI IS NOT NULL AND KASA_ADI <> '' THEN 'KASA' WHEN BANKA_ADI IS NOT NULL AND BANKA_ADI <> '' THEN 'BANKA' ELSE '-' END AS ARAC,
                   COALESCE(DOVIZ_KULLAN, 0) AS DVZ,
                   CASE WHEN COALESCE(KPB_BTUT, 0) <> 0 THEN 'B' WHEN COALESCE(KPB_ATUT, 0) <> 0 THEN 'A' ELSE '0' END AS YON,
                   COUNT(*), MIN(BLKODU), MAX(BLKODU)
            FROM CARIHR
            WHERE TARIHI >= @d AND COALESCE(SILINDI, 0) = 0
            GROUP BY 1, 2, 3, 4, 5
            ORDER BY 6 DESC
            """, p => p.Add("@d", since), async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync())
                list.Add($"ISLEM_TURU={WolvoxReadOnlyDb.GetInt(r, 0)?.ToString(Inv) ?? "∅"} ENT='{WolvoxReadOnlyDb.GetString(r, 1)}' arac={WolvoxReadOnlyDb.GetString(r, 2)} döviz={WolvoxReadOnlyDb.GetInt(r, 3)} yön={WolvoxReadOnlyDb.GetString(r, 4)}  adet={r.GetInt64(5)}  BLKODU {r.GetInt64(6)}..{r.GetInt64(7)}");
            return list;
        });
        Console.WriteLine($"CARIHR {since:yyyy-MM-dd} sonrası (silinmemiş), {rows.Count} grup:");
        foreach (var l in rows) Console.WriteLine("  " + l);
        return 0;
    }

    /// <summary>Bir CARIHR satırı + ona bağlı KASAHR (BLCHKODU) ve BANKAHR hareketleri: dolu (boş/0 olmayan) alanlar.</summary>
    private static async Task<int> Show(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("cari-hr-show <CARIHR.BLKODU>"); return 2; }
        foreach (var (table, sql) in new[]
        {
            ("CARIHR", "SELECT * FROM CARIHR WHERE BLKODU = @v"),
            ("KASAHR", "SELECT * FROM KASAHR WHERE BLCHKODU = @v"),
            ("BANKAHR", "SELECT * FROM BANKAHR WHERE BAG_NO = 'CH' || CAST(@v AS VARCHAR(20))"),   // BANKAHR'ın CARIHR bağı: BAG_NO = 'CH' + CARIHR.BLKODU (007 CARIHR 52133 ↔ BANKAHR 16)
        })
        {
            List<Dictionary<string, object?>> rows;
            try
            {
                rows = await db.QueryAsync(sql, p => p.Add("@v", id), async r =>
                {
                    var list = new List<Dictionary<string, object?>>();
                    while (await r.ReadAsync())
                    {
                        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i).Trim()] = r.IsDBNull(i) ? null : r.GetValue(i);
                        list.Add(row);
                    }
                    return list;
                });
            }
            catch (Exception ex) { Console.WriteLine($"-- {table}: okunamadı ({ex.Message.Split('\n')[0]})"); continue; }
            Console.WriteLine($"-- {table}: {rows.Count} satır");
            foreach (var row in rows)
            {
                Console.WriteLine("   #");
                foreach (var (col, val) in row)
                {
                    var s = val switch
                    {
                        null => null,
                        string str => str.TrimEnd(),
                        byte[] b => $"<{b.Length} byte>",
                        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffff", Inv),
                        IFormattable f => f.ToString(null, Inv),
                        _ => val.ToString(),
                    };
                    if (string.IsNullOrEmpty(s) || s == "0") continue;
                    Console.WriteLine($"     {col} = {s}");
                }
            }
        }
        return 0;
    }
}
