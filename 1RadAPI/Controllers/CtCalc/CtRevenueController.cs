using _1Rad.Infrastructure.CtCalc;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>The day sheet: one row per patient. Every change is saved under the person's name.</summary>
[Route("api/v1/ct/revenue")]
[CtAuth]
public class CtRevenueController : CtControllerBase
{
    public CtRevenueController(CtDbContext db) : base(db) { }

    public record RevenueInput(Guid? Id, DateOnly? Date, string? PatientName, int? Age, string? Gender, string? Study, string? History,
        string? ReferredBy, bool? FilmDelivered, decimal? Amount, decimal? Less, decimal? Incentive, string? PaymentMode, string? RowVersion);
    public record BulkInput(DateOnly Date, List<RevenueInput> Rows);

    public static object Dto(CtRevenueEntry e) => new
    {
        id = e.EntryId,
        date = e.EntryDate,
        patientName = e.PatientName,
        age = e.Age,
        gender = e.Gender,
        study = e.Study,
        history = e.History,
        referredBy = e.ReferredBy,
        filmDelivered = e.FilmDelivered,
        amount = e.Amount,
        less = e.LessAmount,
        incentive = e.Incentive,
        net = e.Net,
        paymentMode = e.PaymentMode,
        createdAt = e.CreatedAt,
        createdByName = e.CreatedByName,
        updatedAt = e.UpdatedAt,
        updatedByName = e.UpdatedByName,
        isDeleted = e.IsDeleted,
        rowVersion = RowVersionOf(e.RowVersion),
    };

    [HttpGet]
    public async Task<IActionResult> ForDay([FromQuery] DateOnly? date, [FromQuery] bool includeDeleted = false, CancellationToken ct = default)
    {
        var d = date ?? TodayIst;
        var q = Db.Revenue.Where(r => r.EntryDate == d);
        if (!includeDeleted) q = q.Where(r => !r.IsDeleted);
        var rows = await q.OrderBy(r => r.CreatedAt).ToListAsync(ct);
        return Done(rows.Select(Dto));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] RevenueInput input, CancellationToken ct)
    {
        // A client-made id makes a retried save harmless: the second one finds the row.
        if (input.Id is Guid id && await Db.Revenue.FirstOrDefaultAsync(r => r.EntryId == id, ct) is { } existing)
            return Done(Dto(existing));

        var e = new CtRevenueEntry { EntryId = input.Id ?? Guid.NewGuid() };
        var error = Apply(e, input, isNew: true);
        if (error != null) return Bad(error);
        Stamp(e);
        Db.Revenue.Add(e);
        Log(CtActions.Add, CtEntityTypes.Revenue, e.EntryId.ToString(), CtLog.Describe(e), e.EntryDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    /// <summary>Several rows at once (pasted from Excel). All or nothing.</summary>
    [HttpPost("bulk")]
    public async Task<IActionResult> Bulk([FromBody] BulkInput input, CancellationToken ct)
    {
        if (input.Rows == null || input.Rows.Count == 0) return Bad("Nothing to add.");
        if (input.Rows.Count > 300) return Bad("Add up to 300 rows at a time.");
        var created = new List<CtRevenueEntry>();
        for (var i = 0; i < input.Rows.Count; i++)
        {
            var e = new CtRevenueEntry { EntryId = Guid.NewGuid() };
            var error = Apply(e, input.Rows[i] with { Date = input.Date, Id = null }, isNew: true);
            if (error != null) return Bad($"Row {i + 1}: {error}");
            Stamp(e);
            e.CreatedAt = e.CreatedAt.AddTicks(i); // keep the pasted order
            created.Add(e);
        }
        Db.Revenue.AddRange(created);
        foreach (var e in created)
            Log(CtActions.Add, CtEntityTypes.Revenue, e.EntryId.ToString(), CtLog.Describe(e) + " (pasted)", e.EntryDate);
        await Db.SaveChangesAsync(ct);
        return Done(created.Select(Dto));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] RevenueInput input, CancellationToken ct)
    {
        var e = await Db.Revenue.FirstOrDefaultAsync(r => r.EntryId == id, ct);
        if (e == null || e.IsDeleted) return Missing("That patient row");
        if (IsStale(e.RowVersion, input.RowVersion))
            return CtResults.Fail(409, "CT_CHANGED", $"{e.UpdatedByName ?? e.CreatedByName ?? "Someone"} changed this row just now. Here is the latest copy.", Dto(e));

        var before = CtLog.Snapshot(e);
        // The client always sends the whole row, so an empty box clears that field.
        var error = Apply(e, input with { Date = input.Date ?? e.EntryDate }, isNew: true);
        if (error != null) return Bad(error);
        var changes = CtLog.Diff(before, CtLog.Snapshot(e));
        if (changes == null) return Done(Dto(e));

        e.UpdatedAt = DateTime.UtcNow;
        e.UpdatedByName = Who;
        if (!string.IsNullOrEmpty(input.RowVersion))
            Db.Entry(e).Property(x => x.RowVersion).OriginalValue = Convert.FromBase64String(input.RowVersion);
        Log(CtActions.Edit, CtEntityTypes.Revenue, e.EntryId.ToString(), $"Patient · {e.PatientName}", e.EntryDate, changes);
        try { await Db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            var fresh = await Db.Revenue.AsNoTracking().FirstAsync(r => r.EntryId == id, ct);
            return CtResults.Fail(409, "CT_CHANGED", "Someone changed this row just now. Here is the latest copy.", Dto(fresh));
        }
        return Done(Dto(e));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var e = await Db.Revenue.FirstOrDefaultAsync(r => r.EntryId == id, ct);
        if (e == null) return Missing("That patient row");
        if (e.IsDeleted) return Done(Dto(e));
        e.IsDeleted = true;
        e.DeletedAt = DateTime.UtcNow;
        e.DeletedByName = Who;
        Log(CtActions.Delete, CtEntityTypes.Revenue, e.EntryId.ToString(), CtLog.Describe(e), e.EntryDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    [HttpPost("{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken ct)
    {
        var e = await Db.Revenue.FirstOrDefaultAsync(r => r.EntryId == id, ct);
        if (e == null) return Missing("That patient row");
        if (!e.IsDeleted) return Done(Dto(e));
        e.IsDeleted = false;
        e.DeletedAt = null;
        e.DeletedByName = null;
        e.UpdatedAt = DateTime.UtcNow;
        e.UpdatedByName = Who;
        Log(CtActions.Restore, CtEntityTypes.Revenue, e.EntryId.ToString(), CtLog.Describe(e), e.EntryDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    void Stamp(CtRevenueEntry e)
    {
        e.CreatedAt = DateTime.UtcNow;
        e.CreatedByPersonId = Caller.Person?.PersonId;
        e.CreatedByName = Who;
        e.CreatedDeviceId = Caller.Device.DeviceId;
    }

    /// <summary>Copies the input onto the row. On an update, a field left out (null) keeps its value.</summary>
    static string? Apply(CtRevenueEntry e, RevenueInput i, bool isNew)
    {
        var today = TodayIst;
        if (isNew || i.Date != null)
        {
            var d = i.Date ?? today;
            if (d < new DateOnly(2000, 1, 1) || d > today.AddDays(1)) return "Pick a date up to today.";
            e.EntryDate = d;
        }
        if (isNew || i.PatientName != null)
        {
            var name = Clean(i.PatientName, 150);
            if (name == null) return "Type the patient's name.";
            e.PatientName = name;
        }
        if (isNew || i.Age != null)
        {
            if (i.Age is < 0 or > 130) return "Age must be between 0 and 130.";
            e.Age = i.Age;
        }
        if (isNew || i.Gender != null)
        {
            var g = Clean(i.Gender, 10)?.ToUpperInvariant();
            g = g switch { null or "" => null, "MALE" => "M", "FEMALE" => "F", "OTHER" => "O", _ => g[..1] };
            if (g != null && g is not ("M" or "F" or "O")) return "Sex must be M, F or O.";
            e.Gender = g;
        }
        if (isNew || i.Study != null) e.Study = Clean(i.Study, 100);
        if (isNew || i.History != null) e.History = Clean(i.History, 300);
        if (isNew || i.ReferredBy != null) e.ReferredBy = Clean(i.ReferredBy, 150);
        if (isNew || i.FilmDelivered != null) e.FilmDelivered = i.FilmDelivered ?? true;
        foreach (var (v, label) in new[] { (i.Amount, "Amount"), (i.Less, "Less"), (i.Incentive, "Incentive") })
            if (v is < 0 or > 10_000_000) return $"{label} must be between 0 and 1,00,00,000.";
        if (isNew || i.Amount != null) e.Amount = Math.Round(i.Amount ?? 0, 2);
        if (isNew || i.Less != null) e.LessAmount = Math.Round(i.Less ?? 0, 2);
        if (isNew || i.Incentive != null) e.Incentive = Math.Round(i.Incentive ?? 0, 2);
        if (isNew || i.PaymentMode != null)
        {
            var m = Clean(i.PaymentMode, 10)?.ToUpperInvariant();
            if (m == "") m = null;
            if (m != null && m is not ("CASH" or "UPI" or "CARD")) return "Paid by must be Cash, UPI or Card.";
            e.PaymentMode = m;
        }
        return null;
    }
}
