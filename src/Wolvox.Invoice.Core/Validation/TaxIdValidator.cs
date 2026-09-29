namespace Wolvox.Invoice.Core.Validation;

/// <summary>Türkiye VKN (10 hane) ve TCKN (11 hane) kontrol hanesi doğrulaması.</summary>
public static class TaxIdValidator
{
    public static bool IsValidVkn(string? vkn)
    {
        if (vkn is null || vkn.Length != 10 || !vkn.All(char.IsAsciiDigit)) return false;

        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            var tmp = (vkn[i] - '0' + 9 - i) % 10;
            if (tmp == 0) continue;
            var weighted = tmp * (1 << (9 - i)) % 9;
            sum += weighted == 0 ? 9 : weighted;
        }
        return (10 - sum % 10) % 10 == vkn[9] - '0';
    }

    public static bool IsValidTckn(string? tckn)
    {
        if (tckn is null || tckn.Length != 11 || !tckn.All(char.IsAsciiDigit) || tckn[0] == '0') return false;

        var d = tckn.Select(c => c - '0').ToArray();
        var odd = d[0] + d[2] + d[4] + d[6] + d[8];
        var even = d[1] + d[3] + d[5] + d[7];
        var d10 = ((odd * 7 - even) % 10 + 10) % 10;
        var d11 = d.Take(10).Sum() % 10;
        return d[9] == d10 && d[10] == d11;
    }
}
