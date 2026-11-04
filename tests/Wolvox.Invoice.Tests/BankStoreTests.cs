using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>Banka modülü (Faz 1) deposu: yinelenen hareket, eşleme/atlama/geri alma, hatırlanan karşı taraf. Bellek içi SQLite; WOLVOX'a dokunmaz.</summary>
public class BankStoreTests
{
    private static BankRow Row(string id, decimal amount = -100m, string? party = "ACME LTD", string status = BankRowStatus.New) =>
        new(id, "TR870006200021200006295238", "212 - 6295238 TL", "2026-10-05", "ACME LTD-ODEME", "Para Transferi", amount, 1000m, "2026-10-05-18.02.28", party, status,
            null, null, null, "tester", DateTimeOffset.Now, null, null);

    [Fact]
    public void Ayni_kimlik_ikinci_kez_eklenmez()
    {
        using var store = SubmissionStore.OpenInMemory();
        Assert.True(store.TryAddBankRow(Row("a1")));
        Assert.False(store.TryAddBankRow(Row("a1", amount: -999m)));
        var r = Assert.Single(store.ListBankRows(null, 10));
        Assert.Equal(-100m, r.Amount);
        Assert.Equal(1000m, r.Balance);
    }

    [Fact]
    public void Esle_atla_geri_al()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryAddBankRow(Row("a1"));
        Assert.True(store.UpdateBankRow("a1", BankRowStatus.Assigned, "PBE0001", "ACME", "not", "u"));
        var r = store.GetBankRow("a1")!;
        Assert.Equal(BankRowStatus.Assigned, r.Status);
        Assert.Equal("PBE0001", r.CustomerCode);
        Assert.Single(store.ListBankRows(BankRowStatus.Assigned, 10));
        Assert.Empty(store.ListBankRows(BankRowStatus.New, 10));

        Assert.True(store.UpdateBankRow("a1", BankRowStatus.New, null, null, null, "u"));
        r = store.GetBankRow("a1")!;
        Assert.Equal(BankRowStatus.New, r.Status);
        Assert.Null(r.CustomerCode);
        Assert.False(store.UpdateBankRow("yok", BankRowStatus.Skipped, null, null, null, "u"));
    }

    [Fact]
    public void Hatirlanan_karsi_taraf_guncellenir_ve_silinir()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.SetBankPartyMap("ACME LTD", "PBE0001", "ACME", "u");
        store.SetBankPartyMap("ACME LTD", "PBE0002", "ACME 2", "u");
        var map = store.GetBankPartyMap();
        Assert.Equal("PBE0002", map["ACME LTD"].Code);
        store.RemoveBankPartyMap("ACME LTD");
        Assert.Empty(store.GetBankPartyMap());
    }

    [Fact]
    public void Tarihe_gore_yeni_once_listelenir()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryAddBankRow(Row("a1") with { TxDate = "2026-10-01" });
        store.TryAddBankRow(Row("a2") with { TxDate = "2026-10-09" });
        Assert.Equal(new[] { "a2", "a1" }, store.ListBankRows(null, 10).Select(r => r.Id));
    }

    [Fact]
    public void Karsi_taraf_anahtari_buyuk_harf_ve_tek_bosluk()
    {
        Assert.Equal("İZMİR TİCARET", Wolvox.Invoice.Api.Web.BankService.PartyKey("  izmir   ticaret "));
        Assert.Equal("", Wolvox.Invoice.Api.Web.BankService.PartyKey("   "));
    }

    [Fact]
    public void Yazim_yasam_dongusu_atomik_ve_islenen_degismez()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryAddBankRow(Row("a1"));
        Assert.False(store.TryBeginBankPost("a1", "bank", "u"));   // eşlenmemiş hareket işlenmez
        store.UpdateBankRow("a1", BankRowStatus.Assigned, "PBE0001", "ACME", null, "u");
        Assert.True(store.TryBeginBankPost("a1", "bank", "u"));
        Assert.False(store.TryBeginBankPost("a1", "bank", "u"));   // ikinci yazım başlamaz
        Assert.False(store.UpdateBankRow("a1", BankRowStatus.New, null, null, null, "u"));   // yazım sürerken geri alınamaz

        store.AbortBankPost("a1");                                  // WOLVOX hatası: yeniden denenebilir
        Assert.Equal(BankRowStatus.Assigned, store.GetBankRow("a1")!.Status);
        Assert.True(store.TryBeginBankPost("a1", "cari", "u"));
        store.FinishBankPost("a1", 52133, "CH08419", "2 satır");
        var r = store.GetBankRow("a1")!;
        Assert.Equal(BankRowStatus.Posted, r.Status);
        Assert.Equal("cari", r.PostMode);
        Assert.Equal(52133, r.CarihrId);
        Assert.Equal("CH08419", r.EvrakNo);
        Assert.False(store.UpdateBankRow("a1", BankRowStatus.Skipped, null, null, null, "u"));   // işlenen hareket değişmez
    }

    [Fact]
    public void Ekstre_hesabi_eslemesi_guncellenir()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.SetBankAccountMap("TR870006200021200006295238", 3, "GARANTİ - HESAP - TL", "u");
        store.SetBankAccountMap("TR870006200021200006295238", 4, "GARANTİ - TL HESABI - TL", "u");
        var m = Assert.Single(store.GetBankAccountMap());
        Assert.Equal(4, m.Value.AccountId);
    }

    [Fact]
    public void Temizle_yalnizca_eslenmemisleri_siler_ve_ayni_ekstre_geri_gelir()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryAddBankRow(Row("n1"));
        store.TryAddBankRow(Row("n2"));
        store.TryAddBankRow(Row("a1"));
        store.TryAddBankRow(Row("s1"));
        store.TryAddBankRow(Row("p1"));
        store.UpdateBankRow("a1", BankRowStatus.Assigned, "PBE0001", "ACME", null, "u");
        store.UpdateBankRow("s1", BankRowStatus.Skipped, null, null, null, "u");
        store.UpdateBankRow("p1", BankRowStatus.Assigned, "PBE0001", "ACME", null, "u");
        Assert.True(store.TryBeginBankPost("p1", "cari", "u"));
        store.SetBankPartyMap("ACME LTD", "PBE0001", "ACME", "u");

        Assert.Equal(2, store.DeleteNewBankRows());
        Assert.Equal(new[] { "a1", "p1", "s1" }, store.ListBankRows(null, 10).Select(r => r.Id).OrderBy(x => x));
        Assert.Single(store.GetBankPartyMap());      // hatırlanan eşleme korunur
        Assert.Equal(0, store.DeleteNewBankRows());  // ikinci temizlik: silinecek bir şey yok

        Assert.True(store.TryAddBankRow(Row("n1")));  // aynı ekstre yeniden yüklenince silinenler geri gelir
        Assert.False(store.TryAddBankRow(Row("a1"))); // eşlenmiş olan yinelenen sayılır
    }
}
