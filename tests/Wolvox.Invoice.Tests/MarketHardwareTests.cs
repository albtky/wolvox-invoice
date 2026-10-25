using Wolvox.Invoice.Api.Web;
using Xunit;

namespace Wolvox.Invoice.Tests;

public class MarketHardwareTests
{
    [Fact]
    public void Laptop_EtiketsizRamVeDepolamaCikarilir()
    {
        var p = MarketHardware.ProfileOf("Asus Vivobook X1504VA-BQ5456 Core7-150U 8 GB 512 GB SSD 15.6\" Free Dos Dizüstü Bilgisayar");
        Assert.Equal("laptop", p.Kind);
        Assert.Equal("8GB", p.Specs["ram"]);
        Assert.Equal("512GB", p.Specs["storage"]);
        Assert.Equal("Core 7 150U", p.Specs["cpu"]);
        Assert.Equal("15.6 inç", p.Specs["screen"]);
    }

    [Fact]
    public void Terabayt_Depolama_RamAyrilir()
    {
        var p = MarketHardware.ProfileOf("Lenovo LOQ 16GB 1TB SSD RTX 4060 Ti 144Hz");
        Assert.Equal("16GB", p.Specs["ram"]);
        Assert.Equal("1TB", p.Specs["storage"]);
        Assert.Equal("RTX4060TI", p.Specs["gpu"]);
        Assert.Equal("144Hz", p.Specs["refresh"]);
    }

    [Theory]
    [InlineData("RTX 4060 Ti 8GB Ekran Kartı", "RTX 4060 8GB Ekran Kartı", true)]       // Ti farkı
    [InlineData("Samsung 990 Pro 1TB NVMe SSD", "Samsung 990 Pro 2TB NVMe SSD", true)]   // kapasite
    [InlineData("Samsung 990 Pro 1TB NVMe SSD", "Samsung 990 Pro 1 TB NVMe SSD", false)]
    [InlineData("Kingston 16GB DDR4 SO-DIMM", "Kingston 16GB DDR5 SO-DIMM", true)]        // bellek türü
    [InlineData("Logitech MX Master 3S Mouse", "Logitech MX Master 3S Mouse Kılıfı", true)]
    [InlineData("Logitech MX Master 3S Mouse", "Logitech MX Master 3S Kablosuz Mouse Siyah", false)]
    [InlineData("Asus ROG Strix B650 Anakart", "Asus ROG Strix B650 Pro Anakart", true)]   // pro ayırıcı
    public void Elenme(string query, string title, bool rejected) => Assert.Equal(rejected, MarketHardware.Assess(query, title).Rejected);
}
