using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;

namespace Wolvox.Invoice.Tests;

public class WriteGuardTests
{
    private const string Web = @"C:\AKINSOFT\Wolvox9\Database_FB\WEB\2022\WOLVOX.FDB";
    private const string Prod = @"C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB";

    private static WolvoxConnectionOptions Target(string db) =>
        new() { Host = "176.240.28.12", Database = db, User = "SYSDBA", Password = "x" };

    private static Dictionary<string, string> Env(string? allowed = Web) => new()
    {
        ["WOLVOX_HOST"] = "176.240.28.12",
        ["WOLVOX_DATABASE"] = Prod,
        ["WOLVOX_WRITE_ALLOWED_DB"] = allowed ?? "",
    };

    private static readonly IntegrationOptions WriteOn = new() { AllowDirectDbWrite = true, DryRun = false };

    [Fact]
    public void TumKosullarSaglaninca_Izin() => WriteGuard.Ensure(WriteOn, Env(), Target(Web));

    [Fact]
    public void AllowDirectDbWriteKapali() =>
        Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(new IntegrationOptions { AllowDirectDbWrite = false, DryRun = false }, Env(), Target(Web)));

    [Fact]
    public void DryRunAcik() =>
        Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(new IntegrationOptions { AllowDirectDbWrite = true, DryRun = true }, Env(), Target(Web)));

    [Fact]
    public void IzinliDbTanimsiz() => Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(WriteOn, Env(allowed: null), Target(Web)));

    [Fact]
    public void HedefIzinliDbDegil() => Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(WriteOn, Env(), Target(@"C:\baska.fdb")));

    [Fact]
    public void ProductionIzinliYapilsaBileReddedilir() =>
        Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(WriteOn, Env(allowed: Prod), Target(Prod)));
}

public class DefaultValueProfileTests
{
    [Fact]
    public void PlandaOlmayanSifirKolonlariEklenir_OlanlaraDokunulmaz()
    {
        var profile = new DefaultValueProfile
        {
            Tables = { ["FATURA"] = new() { ["SILINDI"] = "0", ["IPTAL"] = "0", ["TOPLAM_GENEL_KPB"] = "0", ["OZEL_KODU"] = "" } },
        };
        var plan = new WritePlan();
        plan.Add("FATURA", "FATURA#1").Set("TOPLAM_GENEL_KPB", 120m);

        Assert.Equal(3, profile.Apply(plan));
        var row = plan.Rows.Single();
        Assert.Equal(0, ((Literal)row.Columns["SILINDI"]).Value);
        Assert.Equal("", ((Literal)row.Columns["OZEL_KODU"]).Value);
        Assert.Equal(120m, ((Literal)row.Columns["TOPLAM_GENEL_KPB"]).Value);
    }

    [Fact]
    public void TriggerKolonlarinaDokunulmaz()
    {
        var profile = new DefaultValueProfile { Tables = { ["CARIHR"] = new() { ["DVZ_BTUT2"] = "0", ["SILINDI"] = "0" } } };
        var plan = new WritePlan();
        plan.Add("CARIHR", "CARIHR#1");
        Assert.Equal(1, profile.Apply(plan));
        Assert.DoesNotContain("DVZ_BTUT2", plan.Rows.Single().Columns.Keys);
    }
}
