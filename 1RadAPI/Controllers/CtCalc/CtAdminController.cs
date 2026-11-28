using System.Text.Json;
using _1Rad.Application.Common;
using _1Rad.Infrastructure.CtCalc;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>Saved studies, quick-pick suggestions, the calendar dots, the activity log, devices and settings.</summary>
[Route("api/v1/ct")]
[CtAuth]
public class CtAdminController : CtControllerBase
{
    public CtAdminController(CtDbContext db) : base(db) { }

    public record StudyInput(string? Name, decimal? Rate, bool? IsActive);
    public record DeviceInput(string? Name);
    public record SettingsInput(decimal? ReportingFeePercent);
    public record PasswordInput(string? Current, string? Next);

    // ── Studies ──────────────────────────────────────────────────────────────

    [HttpGet("studies")]
    public async Task<IActionResult> Studies(CancellationToken ct)
    {
        var since = TodayIst.AddDays(-180);
        var used = await Db.Revenue.Where(r => !r.IsDeleted && r.EntryDate >= since && r.Study != null)
            .GroupBy(r => r.Study!).Select(g => new { name = g.Key, n = g.Count() }).ToListAsync(ct);
        var list = await Db.Studies.OrderBy(s => s.Name).ToListAsync(ct);
        return Done(list.Select(s => new
        {
            id = s.StudyId, name = s.Name, rate = s.Rate, isActive = s.IsActive,
            uses = used.Where(u => string.Equals(u.name, s.Name, StringComparison.OrdinalIgnoreCase)).Sum(u => u.n),
        }).OrderByDescending(s => s.uses).ThenBy(s => s.name));
    }

    [HttpPost("studies")]
    public async Task<IActionResult> AddStudy([FromBody] StudyInput input, CancellationToken ct)
    {
        var name = Clean(input.Name, 100);
        if (name == null) return Bad("Name the study (e.g. CECT Abdomen).");
        if (input.Rate is < 0 or > 10_000_000) return Bad("Rate must be between 0 and 1,00,00,000.");
        var all = await Db.Studies.ToListAsync(ct);
        var s = all.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (s != null)
        {
            if (!s.IsActive || (input.Rate != null && input.Rate != s.Rate))
            {
                s.IsActive = true;
                if (input.Rate != null) s.Rate = input.Rate.Value;
                Log(CtActions.Edit, CtEntityTypes.Study, s.StudyId.ToString(), $"Study · {s.Name} · rate {CtLog.Rupees(s.Rate)}");
                await Db.SaveChangesAsync(ct);
            }
        }
        else
        {
            s = new CtStudy { StudyId = Guid.NewGuid(), Name = name, Rate = Math.Round(input.Rate ?? 0, 2), CreatedAt = DateTime.UtcNow };
            Db.Studies.Add(s);
            Log(CtActions.Add, CtEntityTypes.Study, s.StudyId.ToString(), $"Study · {s.Name} · rate {CtLog.Rupees(s.Rate)}");
            await Db.SaveChangesAsync(ct);
        }
        return Done(new { id = s.StudyId, name = s.Name, rate = s.Rate, isActive = s.IsActive, uses = 0 });
    }

    [HttpPut("studies/{id:guid}")]
    public async Task<IActionResult> UpdateStudy(Guid id, [FromBody] StudyInput input, CancellationToken ct)
    {
        var s = await Db.Studies.FirstOrDefaultAsync(x => x.StudyId == id, ct);
        if (s == null) return Missing("That study");
        var before = new Dictionary<string, string?> { ["Name"] = s.Name, ["Rate"] = CtLog.Rupees(s.Rate), ["In the list"] = s.IsActive ? "Yes" : "No" };
        var name = input.Name == null ? s.Name : Clean(input.Name, 100);
        if (name == null) return Bad("Name the study.");
        if (input.Rate is < 0 or > 10_000_000) return Bad("Rate must be between 0 and 1,00,00,000.");
        if (!string.Equals(name, s.Name, StringComparison.OrdinalIgnoreCase))
        {
            var all = await Db.Studies.ToListAsync(ct);
            if (all.Any(x => x.StudyId != id && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Bad("There is already a study with that name.");
        }
        s.Name = name;
        if (input.Rate != null) s.Rate = Math.Round(input.Rate.Value, 2);
        if (input.IsActive != null) s.IsActive = input.IsActive.Value;
        var after = new Dictionary<string, string?> { ["Name"] = s.Name, ["Rate"] = CtLog.Rupees(s.Rate), ["In the list"] = s.IsActive ? "Yes" : "No" };
        var changes = CtLog.Diff(before, after);
        if (changes != null)
        {
            Log(CtActions.Edit, CtEntityTypes.Study, s.StudyId.ToString(), $"Study · {s.Name}", null, changes);
            await Db.SaveChangesAsync(ct);
        }
        return Done(new { id = s.StudyId, name = s.Name, rate = s.Rate, isActive = s.IsActive });
    }

    // ── Quick picks ──────────────────────────────────────────────────────────

    /// <summary>The names people use most, so a tap fills a box: doctors, histories, expense items.</summary>
    [HttpGet("suggestions")]
    public async Task<IActionResult> Suggestions(CancellationToken ct)
    {
        var since = TodayIst.AddDays(-365);
        var rev = await Db.Revenue.AsNoTracking().Where(r => !r.IsDeleted && r.EntryDate >= since)
            .Select(r => new { r.ReferredBy, r.History }).ToListAsync(ct);
        static List<string> Top(IEnumerable<string?> xs, int n) => xs.Where(x => !string.IsNullOrWhiteSpace(x))
            .GroupBy(x => x!.Trim(), StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Take(n).Select(g => g.First()!.Trim()).ToList();

        var exp = await Db.Expenses.AsNoTracking().Where(e => !e.IsDeleted && e.ConstantCostId == null && e.ExpenseDate >= since)
            .OrderByDescending(e => e.CreatedAt).Take(2000).ToListAsync(ct);
        var items = exp.GroupBy(e => e.Item, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).Take(40)
            .Select(g => { var last = g.First(); return new { item = last.Item, category = last.Category, costType = last.CostType, amount = last.Amount, paidTo = last.PaidTo, paymentMode = last.PaymentMode }; })
            .ToList();
        var categories = Top(exp.Select(e => e.Category).Concat(new[] { "Consumables", "Films and printing", "Power and diesel", "Repairs", "Staff welfare", "Office" }), 20);

        return Done(new
        {
            doctors = Top(rev.Select(r => r.ReferredBy), 30),
            histories = Top(rev.SelectMany(r => (r.History ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), 30),
            expenseItems = items,
            categories,
        });
    }

    /// <summary>Which days of a month have patient rows or expenses (the dots on the day strip).</summary>
    [HttpGet("calendar")]
    public async Task<IActionResult> Calendar([FromQuery] string? month, CancellationToken ct)
    {
        var m = TryMonth(month, out var ms) ? ms : CtMath.MonthStart(TodayIst);
        var end = m.AddMonths(1).AddDays(-1);
        var rev = await Db.Revenue.Where(r => !r.IsDeleted && r.EntryDate >= m && r.EntryDate <= end)
            .GroupBy(r => r.EntryDate).Select(g => new { d = g.Key, n = g.Count() }).ToListAsync(ct);
        var exp = await Db.Expenses.Where(e => !e.IsDeleted && e.ExpenseDate >= m && e.ExpenseDate <= end)
            .GroupBy(e => e.ExpenseDate).Select(g => new { d = g.Key, n = g.Count() }).ToListAsync(ct);
        return Done(new
        {
            month = CtMath.MonthKey(m),
            today = TodayIst,
            patients = rev.ToDictionary(x => x.d.ToString("yyyy-MM-dd"), x => x.n),
            expenses = exp.ToDictionary(x => x.d.ToString("yyyy-MM-dd"), x => x.n),
        });
    }

    // ── Activity log ─────────────────────────────────────────────────────────

    [HttpGet("activity")]
    public async Task<IActionResult> Activity([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? action,
        [FromQuery] Guid? personId, [FromQuery] string? entityType, [FromQuery] string? entityId, [FromQuery] int take = 500, CancellationToken ct = default)
    {
        var t = to ?? from ?? TodayIst;
        var f = from ?? t;
        if (f > t) return Bad("The start date is after the end date.");
        var startUtc = IstDateRange.ToUtcStart(f.ToDateTime(TimeOnly.MinValue));
        var endUtc = IstDateRange.ToUtcStart(t.AddDays(1).ToDateTime(TimeOnly.MinValue));
        var q = Db.Activity.AsNoTracking().Where(a => a.At >= startUtc && a.At < endUtc);
        if (!string.IsNullOrWhiteSpace(entityId)) q = Db.Activity.AsNoTracking().Where(a => a.EntityId == entityId); // a row's whole history
        if (!string.IsNullOrWhiteSpace(entityType)) q = q.Where(a => a.EntityType == entityType.ToUpper());
        if (!string.IsNullOrWhiteSpace(action))
        {
            var acts = action.ToUpper() switch
            {
                "SIGN" => new[] { CtActions.SignIn, CtActions.NewDevice, CtActions.Switch, CtActions.Block, CtActions.Unblock },
                "EDIT" => new[] { CtActions.Edit, CtActions.Pay, CtActions.Settings, CtActions.Restore },
                var one => new[] { one },
            };
            q = q.Where(a => acts.Contains(a.Action));
        }
        if (personId != null) q = q.Where(a => a.PersonId == personId);
        var rows = await q.OrderByDescending(a => a.At).ThenByDescending(a => a.LogId).Take(Math.Clamp(take, 1, 2000)).ToListAsync(ct);

        // Per-person counts for the whole range (not just the filtered page).
        var all = await Db.Activity.AsNoTracking().Where(a => a.At >= startUtc && a.At < endUtc && a.PersonId != null)
            .GroupBy(a => new { a.PersonId, a.PersonName, a.Action }).Select(g => new { g.Key.PersonId, g.Key.PersonName, g.Key.Action, n = g.Count() }).ToListAsync(ct);
        var summary = all.GroupBy(x => x.PersonId).Select(g => new
        {
            personId = g.Key,
            name = g.First().PersonName,
            added = g.Where(x => x.Action == CtActions.Add).Sum(x => x.n),
            changed = g.Where(x => x.Action is CtActions.Edit or CtActions.Pay or CtActions.Restore).Sum(x => x.n),
            deleted = g.Where(x => x.Action == CtActions.Delete).Sum(x => x.n),
        }).OrderBy(x => x.name).ToList();

        return Done(new
        {
            from = f,
            to = t,
            items = rows.Select(a => new
            {
                id = a.LogId,
                at = DateTime.SpecifyKind(a.At, DateTimeKind.Utc),
                personId = a.PersonId,
                personName = a.PersonName,
                deviceName = a.DeviceName,
                action = a.Action,
                entityType = a.EntityType,
                entityId = a.EntityId,
                forDate = a.ForDate,
                summary = a.Summary,
                changes = a.ChangesJson == null ? null : JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(a.ChangesJson),
            }),
            people = summary,
        });
    }

    // ── Devices and people ───────────────────────────────────────────────────

    [HttpGet("devices")]
    public async Task<IActionResult> Devices(CancellationToken ct)
    {
        var devices = await Db.Devices.AsNoTracking().OrderByDescending(d => d.LastSeenAt).ToListAsync(ct);
        var people = await Db.People.AsNoTracking().ToDictionaryAsync(p => p.PersonId, p => p.Name, ct);
        var weekAgo = DateTime.UtcNow.AddDays(-7);
        return Done(devices.Select(d => new
        {
            id = d.DeviceId,
            name = d.Name,
            platform = d.Platform,
            lastPerson = d.LastPersonId != null && people.TryGetValue(d.LastPersonId.Value, out var n) ? n : null,
            firstSeenAt = DateTime.SpecifyKind(d.FirstSeenAt, DateTimeKind.Utc),
            lastSeenAt = DateTime.SpecifyKind(d.LastSeenAt, DateTimeKind.Utc),
            isNew = d.FirstSeenAt >= weekAgo,
            isBlocked = d.IsBlocked,
            blockedByName = d.BlockedByName,
            isThisDevice = d.DeviceId == Caller.Device.DeviceId,
        }));
    }

    [HttpPut("devices/{id:guid}")]
    public async Task<IActionResult> RenameDevice(Guid id, [FromBody] DeviceInput input, CancellationToken ct)
    {
        var d = await Db.Devices.FirstOrDefaultAsync(x => x.DeviceId == id, ct);
        if (d == null) return Missing("That device");
        var name = Clean(input.Name, 100);
        if (name == null) return Bad("Give the device a name.");
        if (name == d.Name) return Done(null);
        var old = d.Name;
        d.Name = name;
        Log(CtActions.Edit, CtEntityTypes.Device, d.DeviceId.ToString(), $"Renamed device “{old}” to “{name}”");
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }

    [HttpPost("devices/{id:guid}/block")]
    public async Task<IActionResult> Block(Guid id, CancellationToken ct)
    {
        if (id == Caller.Device.DeviceId) return Bad("You can't block the device you are using.");
        var d = await Db.Devices.FirstOrDefaultAsync(x => x.DeviceId == id, ct);
        if (d == null) return Missing("That device");
        if (d.IsBlocked) return Done(null);
        d.IsBlocked = true;
        d.BlockedAt = DateTime.UtcNow;
        d.BlockedByName = Who;
        var now = DateTime.UtcNow;
        foreach (var s in await Db.Sessions.Where(s => s.DeviceId == id && s.RevokedAt == null).ToListAsync(ct)) s.RevokedAt = now;
        Log(CtActions.Block, CtEntityTypes.Device, d.DeviceId.ToString(), $"Blocked device “{d.Name}”");
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }

    [HttpPost("devices/{id:guid}/unblock")]
    public async Task<IActionResult> Unblock(Guid id, CancellationToken ct)
    {
        var d = await Db.Devices.FirstOrDefaultAsync(x => x.DeviceId == id, ct);
        if (d == null) return Missing("That device");
        if (!d.IsBlocked) return Done(null);
        d.IsBlocked = false;
        d.BlockedAt = null;
        d.BlockedByName = null;
        Log(CtActions.Unblock, CtEntityTypes.Device, d.DeviceId.ToString(), $"Unblocked device “{d.Name}”");
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct)
    {
        var s = await Db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct) ?? new CtSettings();
        return Done(new { reportingFeePercent = s.ReportingFeePercent, loginId = s.LoginId, updatedAt = s.UpdatedAt, updatedByName = s.UpdatedByName });
    }

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings([FromBody] SettingsInput input, CancellationToken ct)
    {
        if (input.ReportingFeePercent is null or < 0 or > 100) return Bad("The reporting fee must be between 0% and 100%.");
        var s = await Db.Settings.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (s == null) { s = new CtSettings(); Db.Settings.Add(s); }
        var pct = Math.Round(input.ReportingFeePercent.Value, 2);
        if (pct == s.ReportingFeePercent) return Done(new { reportingFeePercent = pct });
        var old = s.ReportingFeePercent;
        s.ReportingFeePercent = pct;
        s.UpdatedAt = DateTime.UtcNow;
        s.UpdatedByName = Who;
        Log(CtActions.Settings, CtEntityTypes.Settings, "1", "Reporting fee changed", null,
            CtLog.Diff(new Dictionary<string, string?> { ["Reporting fee"] = $"{old:0.##}%" }, new Dictionary<string, string?> { ["Reporting fee"] = $"{pct:0.##}%" }));
        await Db.SaveChangesAsync(ct);
        return Done(new { reportingFeePercent = pct });
    }

    /// <summary>Change the shared password. Everyone else is signed out; this device stays in.</summary>
    [HttpPost("settings/password")]
    [_1RadAPI.Authorization.DistributedRateLimit("ct-password", 10, 600)]
    public async Task<IActionResult> ChangePassword([FromBody] PasswordInput input, CancellationToken ct)
    {
        var s = await Db.Settings.FirstOrDefaultAsync(x => x.Id == 1, ct) ?? new CtSettings();
        if (string.IsNullOrEmpty(input.Current) || !CtSecurity.PasswordMatches(s, input.Current))
            return CtResults.Fail(400, "CT_BAD_PASSWORD", "The current password is wrong.");
        var next = input.Next ?? "";
        if (next.Length < 6 || next.Length > 64) return Bad("Use 6 to 64 characters for the new password.");
        if (next == CtDefaults.Password) return Bad("Pick a password other than the default one.");
        if (Db.Entry(s).State == EntityState.Detached) Db.Settings.Add(s);
        s.PasswordHash = CtSecurity.HashPassword(next);
        s.UpdatedAt = DateTime.UtcNow;
        s.UpdatedByName = Who;
        var now = DateTime.UtcNow;
        foreach (var session in await Db.Sessions.Where(x => x.RevokedAt == null && x.SessionId != Caller.Session.SessionId).ToListAsync(ct))
            session.RevokedAt = now;
        Log(CtActions.Settings, CtEntityTypes.Settings, "1", "Changed the shared password and signed out every other device");
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }
}
