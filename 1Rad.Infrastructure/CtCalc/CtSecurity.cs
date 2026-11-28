using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace _1Rad.Infrastructure.CtCalc;

public static class CtSecurity
{
    /// <summary>A random 32-byte secret, URL-safe base64. Sent to the client once; only its hash is stored.</summary>
    public static string NewSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string Hash(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    public static bool PasswordMatches(CtSettings s, string password)
    {
        if (string.IsNullOrEmpty(s.PasswordHash))
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(CtDefaults.Password));
        try { return BCrypt.Net.BCrypt.Verify(password, s.PasswordHash); }
        catch (BCrypt.Net.SaltParseException) { return false; }
    }

    public static string HashPassword(string password) => BCrypt.Net.BCrypt.HashPassword(password, workFactor: 11);

    /// <summary>"Chrome on Android", "Safari on iPhone", "Edge on Windows" … from a user agent.</summary>
    public static string Platform(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Unknown browser";
        string os = ua.Contains("iPhone") ? "iPhone" : ua.Contains("iPad") ? "iPad" : ua.Contains("Android") ? "Android"
            : ua.Contains("Windows") ? "Windows" : ua.Contains("Mac OS X") || ua.Contains("Macintosh") ? "Mac"
            : ua.Contains("CrOS") ? "Chromebook" : ua.Contains("Linux") ? "Linux" : "device";
        string browser = ua.Contains("Edg/") ? "Edge" : ua.Contains("OPR/") ? "Opera" : ua.Contains("SamsungBrowser") ? "Samsung Internet"
            : ua.Contains("Firefox/") || ua.Contains("FxiOS") ? "Firefox" : ua.Contains("CriOS") || ua.Contains("Chrome/") ? "Chrome"
            : ua.Contains("Safari/") ? "Safari" : ua.Contains("Electron") ? "1Rad desktop" : "Browser";
        return $"{browser} on {os}";
    }
}

/// <summary>Builds the readable lines of the activity log.</summary>
public static class CtLog
{
    static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");

    public static string Rupees(decimal v) => "₹" + v.ToString(v == Math.Floor(v) ? "#,##,##0" : "#,##,##0.00", India);

    public static string Describe(CtRevenueEntry e)
    {
        var parts = new List<string> { $"Patient · {e.PatientName}" };
        if (!string.IsNullOrWhiteSpace(e.Study)) parts.Add(e.Study!);
        parts.Add(Rupees(e.Amount));
        return string.Join(" · ", parts);
    }

    public static string Describe(CtExpense e) =>
        $"{(e.ConstantCostId != null ? "Monthly cost paid" : "Expense")} · {e.Item} · {Rupees(e.Amount)}";

    public static string Describe(CtConstantCost c) => $"Monthly cost · {c.Name} · {Rupees(c.MonthlyAmount)} a month";

    /// <summary>Field-by-field differences as JSON: {"Less":{"from":"₹0","to":"₹500"}}; null when nothing changed.</summary>
    public static string? Diff(IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after)
    {
        var changes = new Dictionary<string, object>();
        foreach (var (key, was) in before)
        {
            after.TryGetValue(key, out var now);
            if (!string.Equals(was ?? "", now ?? "", StringComparison.Ordinal))
                changes[key] = new { from = string.IsNullOrEmpty(was) ? "—" : was, to = string.IsNullOrEmpty(now) ? "—" : now };
        }
        return changes.Count == 0 ? null : JsonSerializer.Serialize(changes, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    static string? Gender(string? g) => g switch { "M" => "Male", "F" => "Female", "O" => "Other", _ => g };
    static string? Mode(string? m) => m switch { "CASH" => "Cash", "UPI" => "UPI", "CARD" => "Card", "BANK" => "Bank", _ => m };

    public static Dictionary<string, string?> Snapshot(CtRevenueEntry e) => new()
    {
        ["Date"] = e.EntryDate.ToString("dd MMM yyyy", India),
        ["Name"] = e.PatientName,
        ["Age"] = e.Age?.ToString(India),
        ["Sex"] = Gender(e.Gender),
        ["Study"] = e.Study,
        ["History"] = e.History,
        ["Referred by"] = e.ReferredBy,
        ["Film delivered"] = e.FilmDelivered ? "Yes" : "No",
        ["Amount"] = Rupees(e.Amount),
        ["Less"] = Rupees(e.LessAmount),
        ["Incentive"] = Rupees(e.Incentive),
        ["Paid by"] = Mode(e.PaymentMode),
    };

    public static Dictionary<string, string?> Snapshot(CtExpense e) => new()
    {
        ["Date"] = e.ExpenseDate.ToString("dd MMM yyyy", India),
        ["Item"] = e.Item,
        ["Category"] = e.Category,
        ["Type"] = e.CostType == CtCostType.Constant ? "Constant" : "Variable",
        ["Paid to"] = e.PaidTo,
        ["Paid by"] = Mode(e.PaymentMode),
        ["Amount"] = Rupees(e.Amount),
        ["Note"] = e.Note,
    };

    public static Dictionary<string, string?> Snapshot(CtConstantCost c) => new()
    {
        ["Name"] = c.Name,
        ["Category"] = c.Category,
        ["Monthly amount"] = Rupees(c.MonthlyAmount),
        ["Due day"] = c.DueDay?.ToString(India),
    };
}
