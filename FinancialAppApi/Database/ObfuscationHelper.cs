using System.Text;
using System.Globalization;

namespace FinancialAppApi.Database;

public static class ObfuscationHelper
{
    private static readonly string Key = "FinancialAppObfuscationKey";

    private static readonly AsyncLocal<bool> UseReadableAmounts = new();

    // The browser keeps its existing wire format. Agent reads use the same precision in plain decimal strings.
    internal static IDisposable ReadableAmounts()
    {
        var previous = UseReadableAmounts.Value;
        UseReadableAmounts.Value = true;
        return new RestoreAmountFormat(previous);
    }

    private sealed class RestoreAmountFormat(bool previous) : IDisposable
    {
        public void Dispose() => UseReadableAmounts.Value = previous;
    }

    public static string Obfuscate(decimal value)
    {
        string input = value.ToString("0.00", CultureInfo.InvariantCulture);
        if (UseReadableAmounts.Value) return input;
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(bytes[i] ^ Key[i % Key.Length]);
        }
        return Convert.ToBase64String(bytes);
    }

    public static decimal Deobfuscate(string obfuscated)
    {
        return TryDeobfuscate(obfuscated, out var value) ? value : 0m;
    }

    public static bool TryDeobfuscate(string? obfuscated, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrEmpty(obfuscated)) return false;
        try
        {
            byte[] bytes = Convert.FromBase64String(obfuscated);
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(bytes[i] ^ Key[i % Key.Length]);
            }
            string decrypted = Encoding.UTF8.GetString(bytes);
            return decimal.TryParse(decrypted, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
        }
        catch
        {
            return false;
        }
    }
}
