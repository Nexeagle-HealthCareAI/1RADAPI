using _1Rad.Infrastructure.CtCalc;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>
/// Money paid out, each marked Variable (goes up with patients: contrast, films, diesel)
/// or Constant (the same every month: rent, salaries, EMI). Monthly constant costs are set
/// once and repeat; paying one for a month records an expense linked to it.
/// </summary>
[Route("api/v1/ct")]
[CtAuth]
public class CtExpensesController : CtControllerBase
{
    public CtExpensesController(CtDbContext db) : base(db) { }

    public record ExpenseInput(Guid? Id, DateOnly? Date, string? Item, string? Category, string? CostType, string? PaidTo,
        string? PaymentMode, decimal? Amount, string? Note, string? RowVersion);
    public record ConstantInput(string? Name, string? Category, decimal? MonthlyAmount, byte? DueDay, string? FromMonth);
    public record PayInput(string? Month, DateOnly? Date, decimal? Amount, string? PaymentMode, string? PaidTo);

    public static object Dto(CtExpense e) => new
    {
        id = e.ExpenseId,
        date = e.ExpenseDate,
        item = e.Item,
        category = e.Category,
        costType = e.CostType,
        paidTo = e.PaidTo,
        paymentMode = e.PaymentMode,
        amount = e.Amount,
        note = e.Note,
        constantCostId = e.ConstantCostId,
        forMonth = e.ForMonth,
        createdAt = e.CreatedAt,
        createdByName = e.CreatedByName,
        updatedAt = e.UpdatedAt,
        updatedByName = e.UpdatedByName,
        isDeleted = e.IsDeleted,
        rowVersion = RowVersionOf(e.RowVersion),
    };

    // ── The day's expenses ───────────────────────────────────────────────────

    [HttpGet("expenses")]
    public async Task<IActionResult> ForDay([FromQuery] DateOnly? date, CancellationToken ct)
    {
        var d = date ?? TodayIst;
        var rows = await Db.Expenses.Where(e => e.ExpenseDate == d && !e.IsDeleted).OrderBy(e => e.CreatedAt).ToListAsync(ct);
        var month = CtMath.MonthStart(d);
        var costs = await Db.ConstantCosts.Where(c => !c.IsDeleted).ToListAsync(ct);
        var share = CtMath.ConstantShare(costs, d);
        return Done(new
        {
            date = d,
            items = rows.Select(Dto),
            totals = new
            {
                variable = rows.Where(r => r.CostType == CtCostType.Variable).Sum(r => r.Amount),
                constantPaid = rows.Where(r => r.CostType == CtCostType.Constant).Sum(r => r.Amount),
                spent = rows.Sum(r => r.Amount),
                count = rows.Count,
                constantShare = Math.Round(share, 2),
            },
            constants = await MonthCosts(month, costs, ct),
        });
    }

    [HttpPost("expenses")]
    public async Task<IActionResult> Create([FromBody] ExpenseInput input, CancellationToken ct)
    {
        if (input.Id is Guid id && await Db.Expenses.FirstOrDefaultAsync(x => x.ExpenseId == id, ct) is { } existing)
            return Done(Dto(existing));
        var e = new CtExpense { ExpenseId = input.Id ?? Guid.NewGuid() };
        var error = Apply(e, input);
        if (error != null) return Bad(error);
        Stamp(e);
        Db.Expenses.Add(e);
        Log(CtActions.Add, CtEntityTypes.Expense, e.ExpenseId.ToString(), CtLog.Describe(e), e.ExpenseDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    [HttpPut("expenses/{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] ExpenseInput input, CancellationToken ct)
    {
        var e = await Db.Expenses.FirstOrDefaultAsync(x => x.ExpenseId == id, ct);
        if (e == null || e.IsDeleted) return Missing("That expense");
        if (IsStale(e.RowVersion, input.RowVersion))
            return CtResults.Fail(409, "CT_CHANGED", $"{e.UpdatedByName ?? e.CreatedByName ?? "Someone"} changed this expense just now. Here is the latest copy.", Dto(e));
        var before = CtLog.Snapshot(e);
        var linked = e.ConstantCostId != null;
        var error = Apply(e, input with { Date = input.Date ?? e.ExpenseDate });
        if (error != null) return Bad(error);
        if (linked) e.CostType = CtCostType.Constant; // a monthly-cost payment stays constant
        var changes = CtLog.Diff(before, CtLog.Snapshot(e));
        if (changes == null) return Done(Dto(e));
        e.UpdatedAt = DateTime.UtcNow;
        e.UpdatedByName = Who;
        if (!string.IsNullOrEmpty(input.RowVersion))
            Db.Entry(e).Property(x => x.RowVersion).OriginalValue = Convert.FromBase64String(input.RowVersion);
        Log(CtActions.Edit, CtEntityTypes.Expense, e.ExpenseId.ToString(), $"Expense · {e.Item}", e.ExpenseDate, changes);
        try { await Db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            var fresh = await Db.Expenses.AsNoTracking().FirstAsync(x => x.ExpenseId == id, ct);
            return CtResults.Fail(409, "CT_CHANGED", "Someone changed this expense just now. Here is the latest copy.", Dto(fresh));
        }
        return Done(Dto(e));
    }

    [HttpDelete("expenses/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var e = await Db.Expenses.FirstOrDefaultAsync(x => x.ExpenseId == id, ct);
        if (e == null) return Missing("That expense");
        if (e.IsDeleted) return Done(Dto(e));
        e.IsDeleted = true;
        e.DeletedAt = DateTime.UtcNow;
        e.DeletedByName = Who;
        Log(CtActions.Delete, CtEntityTypes.Expense, e.ExpenseId.ToString(), CtLog.Describe(e), e.ExpenseDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    [HttpPost("expenses/{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken ct)
    {
        var e = await Db.Expenses.FirstOrDefaultAsync(x => x.ExpenseId == id, ct);
        if (e == null) return Missing("That expense");
        if (!e.IsDeleted) return Done(Dto(e));
        if (e.ConstantCostId != null && await Db.Expenses.AnyAsync(x => x.ConstantCostId == e.ConstantCostId && x.ForMonth == e.ForMonth && !x.IsDeleted, ct))
            return Bad("That monthly cost has been paid again for the same month, so this payment can't come back.");
        e.IsDeleted = false;
        e.DeletedAt = null;
        e.DeletedByName = null;
        e.UpdatedAt = DateTime.UtcNow;
        e.UpdatedByName = Who;
        Log(CtActions.Restore, CtEntityTypes.Expense, e.ExpenseId.ToString(), CtLog.Describe(e), e.ExpenseDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    // ── Monthly constant costs ───────────────────────────────────────────────

    [HttpGet("constant-costs")]
    public async Task<IActionResult> Constants([FromQuery] string? month, CancellationToken ct)
    {
        var m = TryMonth(month, out var ms) ? ms : CtMath.MonthStart(TodayIst);
        var costs = await Db.ConstantCosts.Where(c => !c.IsDeleted).ToListAsync(ct);
        return Done(await MonthCosts(m, costs, ct));
    }

    [HttpPost("constant-costs")]
    public async Task<IActionResult> AddConstant([FromBody] ConstantInput input, CancellationToken ct)
    {
        var from = TryMonth(input.FromMonth, out var fm) ? fm : CtMath.MonthStart(TodayIst);
        var c = new CtConstantCost { ConstantCostId = Guid.NewGuid(), FromMonth = from, CreatedAt = DateTime.UtcNow, CreatedByName = Who };
        c.SeriesId = c.ConstantCostId;
        var error = ApplyConstant(c, input);
        if (error != null) return Bad(error);
        Db.ConstantCosts.Add(c);
        Log(CtActions.Add, CtEntityTypes.Constant, c.SeriesId.ToString(), CtLog.Describe(c) + $" from {from:MMM yyyy}");
        await Db.SaveChangesAsync(ct);
        return Done(ConstantDto(c, null));
    }

    /// <summary>
    /// Change a monthly cost from a month onwards (this month by default). Months before
    /// keep the old amount: the current version is closed and a new one opened.
    /// </summary>
    [HttpPut("constant-costs/{id:guid}")]
    public async Task<IActionResult> UpdateConstant(Guid id, [FromBody] ConstantInput input, CancellationToken ct)
    {
        var c = await Db.ConstantCosts.FirstOrDefaultAsync(x => x.ConstantCostId == id && !x.IsDeleted, ct);
        if (c == null) return Missing("That monthly cost");
        var from = TryMonth(input.FromMonth, out var fm) ? fm : CtMath.MonthStart(TodayIst);
        if (c.ToMonth != null && from > c.ToMonth) return Bad("This cost has stopped. Add it again as a new cost.");

        var before = CtLog.Snapshot(c);
        var probe = new CtConstantCost { Name = c.Name, Category = c.Category, MonthlyAmount = c.MonthlyAmount, DueDay = c.DueDay };
        var error = ApplyConstant(probe, input);
        if (error != null) return Bad(error);
        var changes = CtLog.Diff(before, CtLog.Snapshot(probe));
        if (changes == null) return Done(ConstantDto(c, null));

        CtConstantCost result;
        var amountChanged = probe.MonthlyAmount != c.MonthlyAmount;
        if (amountChanged && from > c.FromMonth)
        {
            // Close the current version at the month before, open a new one.
            result = new CtConstantCost
            {
                ConstantCostId = Guid.NewGuid(), SeriesId = c.SeriesId, Name = probe.Name, Category = probe.Category,
                MonthlyAmount = probe.MonthlyAmount, DueDay = probe.DueDay, FromMonth = from, ToMonth = c.ToMonth,
                CreatedAt = DateTime.UtcNow, CreatedByName = Who,
            };
            c.ToMonth = from.AddMonths(-1);
            c.UpdatedAt = DateTime.UtcNow;
            c.UpdatedByName = Who;
            Db.ConstantCosts.Add(result);
        }
        else
        {
            c.Name = probe.Name; c.Category = probe.Category; c.MonthlyAmount = probe.MonthlyAmount; c.DueDay = probe.DueDay;
            c.UpdatedAt = DateTime.UtcNow; c.UpdatedByName = Who;
            result = c;
        }
        Log(CtActions.Edit, CtEntityTypes.Constant, c.SeriesId.ToString(),
            $"Monthly cost · {result.Name}" + (amountChanged ? $" (from {from:MMM yyyy})" : ""), null, changes);
        await Db.SaveChangesAsync(ct);
        return Done(ConstantDto(result, null));
    }

    /// <summary>Stop counting a monthly cost from a month (this month by default).</summary>
    [HttpDelete("constant-costs/{id:guid}")]
    public async Task<IActionResult> StopConstant(Guid id, [FromQuery] string? fromMonth, CancellationToken ct)
    {
        var c = await Db.ConstantCosts.FirstOrDefaultAsync(x => x.ConstantCostId == id && !x.IsDeleted, ct);
        if (c == null) return Missing("That monthly cost");
        var from = TryMonth(fromMonth, out var fm) ? fm : CtMath.MonthStart(TodayIst);
        if (from <= c.FromMonth) c.IsDeleted = true;   // never counted before that month
        else c.ToMonth = from.AddMonths(-1);
        c.UpdatedAt = DateTime.UtcNow;
        c.UpdatedByName = Who;
        Log(CtActions.Delete, CtEntityTypes.Constant, c.SeriesId.ToString(), $"Monthly cost · {c.Name} stopped from {from:MMM yyyy}");
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }

    /// <summary>Record that a monthly cost was paid for a month.</summary>
    [HttpPost("constant-costs/{id:guid}/pay")]
    public async Task<IActionResult> Pay(Guid id, [FromBody] PayInput input, CancellationToken ct)
    {
        var c = await Db.ConstantCosts.FirstOrDefaultAsync(x => x.ConstantCostId == id && !x.IsDeleted, ct);
        if (c == null) return Missing("That monthly cost");
        var month = TryMonth(input.Month, out var ms) ? ms : CtMath.MonthStart(input.Date ?? TodayIst);
        if (!c.CountsIn(month)) return Bad($"{c.Name} doesn't count in {month:MMMM yyyy}.");
        var series = await Db.ConstantCosts.Where(x => x.SeriesId == c.SeriesId).Select(x => x.ConstantCostId).ToListAsync(ct);
        if (await Db.Expenses.AnyAsync(x => x.ConstantCostId != null && series.Contains(x.ConstantCostId.Value) && x.ForMonth == month && !x.IsDeleted, ct))
            return CtResults.Fail(409, "CT_ALREADY_PAID", $"{c.Name} is already marked paid for {month:MMMM yyyy}.");

        var mode = Clean(input.PaymentMode, 10)?.ToUpperInvariant();
        if (mode != null && mode is not ("CASH" or "UPI" or "CARD" or "BANK")) return Bad("Paid by must be Cash, UPI, Card or Bank.");
        var amount = input.Amount ?? c.MonthlyAmount;
        if (amount is < 0 or > 10_000_000) return Bad("Amount must be between 0 and 1,00,00,000.");
        var e = new CtExpense
        {
            ExpenseId = Guid.NewGuid(),
            ExpenseDate = input.Date ?? TodayIst,
            Item = c.Name,
            Category = c.Category,
            CostType = CtCostType.Constant,
            PaidTo = Clean(input.PaidTo, 150),
            PaymentMode = mode,
            Amount = Math.Round(amount, 2),
            ConstantCostId = c.ConstantCostId,
            ForMonth = month,
        };
        Stamp(e);
        Db.Expenses.Add(e);
        Log(CtActions.Pay, CtEntityTypes.Constant, c.SeriesId.ToString(), $"Monthly cost · {c.Name} paid for {month:MMM yyyy} · {CtLog.Rupees(e.Amount)}", e.ExpenseDate);
        await Db.SaveChangesAsync(ct);
        return Done(Dto(e));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    async Task<object> MonthCosts(DateOnly month, List<CtConstantCost> costs, CancellationToken ct)
    {
        var active = costs.Where(c => c.CountsIn(month)).OrderByDescending(c => c.MonthlyAmount).ToList();
        var ids = costs.Select(c => c.ConstantCostId).ToList();
        var payments = await Db.Expenses.Where(e => e.ConstantCostId != null && e.ForMonth == month && !e.IsDeleted && ids.Contains(e.ConstantCostId!.Value)).ToListAsync(ct);
        var seriesOf = costs.ToDictionary(c => c.ConstantCostId, c => c.SeriesId);
        var total = active.Sum(c => c.MonthlyAmount);
        var dim = DateTime.DaysInMonth(month.Year, month.Month);
        return new
        {
            month = CtMath.MonthKey(month),
            total,
            perDay = Math.Round(total / dim, 2),
            items = active.Select(c => ConstantDto(c, payments.FirstOrDefault(p => seriesOf.GetValueOrDefault(p.ConstantCostId!.Value) == c.SeriesId))),
        };
    }

    static object ConstantDto(CtConstantCost c, CtExpense? paid) => new
    {
        id = c.ConstantCostId,
        seriesId = c.SeriesId,
        name = c.Name,
        category = c.Category,
        monthlyAmount = c.MonthlyAmount,
        dueDay = c.DueDay,
        fromMonth = CtMath.MonthKey(c.FromMonth),
        toMonth = c.ToMonth == null ? null : CtMath.MonthKey(c.ToMonth.Value),
        paid = paid == null ? null : new { expenseId = paid.ExpenseId, date = paid.ExpenseDate, amount = paid.Amount, byName = paid.CreatedByName, paymentMode = paid.PaymentMode },
    };

    void Stamp(CtExpense e)
    {
        e.CreatedAt = DateTime.UtcNow;
        e.CreatedByPersonId = Caller.Person?.PersonId;
        e.CreatedByName = Who;
        e.CreatedDeviceId = Caller.Device.DeviceId;
    }

    static string? Apply(CtExpense e, ExpenseInput i)
    {
        var today = TodayIst;
        var d = i.Date ?? today;
        if (d < new DateOnly(2000, 1, 1) || d > today.AddDays(1)) return "Pick a date up to today.";
        var item = Clean(i.Item, 150);
        if (item == null) return "Say what the money was for.";
        if (i.Amount is null or < 0 or > 10_000_000) return "Type the amount (up to 1,00,00,000).";
        var type = (Clean(i.CostType, 10) ?? CtCostType.Variable).ToUpperInvariant();
        if (type is not (CtCostType.Variable or CtCostType.Constant)) return "Type must be Variable or Constant.";
        var mode = Clean(i.PaymentMode, 10)?.ToUpperInvariant();
        if (mode != null && mode is not ("CASH" or "UPI" or "CARD" or "BANK")) return "Paid by must be Cash, UPI, Card or Bank.";
        e.ExpenseDate = d;
        e.Item = item;
        e.Category = Clean(i.Category, 80);
        e.CostType = type;
        e.PaidTo = Clean(i.PaidTo, 150);
        e.PaymentMode = mode;
        e.Amount = Math.Round(i.Amount.Value, 2);
        e.Note = Clean(i.Note, 300);
        return null;
    }

    static string? ApplyConstant(CtConstantCost c, ConstantInput i)
    {
        var name = Clean(i.Name, 150) ?? c.Name;
        if (string.IsNullOrWhiteSpace(name)) return "Name the monthly cost (e.g. Rent).";
        var amount = i.MonthlyAmount ?? c.MonthlyAmount;
        if (amount is < 0 or > 10_000_000) return "Monthly amount must be between 0 and 1,00,00,000.";
        if (i.DueDay is 0 or > 31) return "Due day must be 1 to 31.";
        c.Name = name;
        c.Category = i.Category == null ? c.Category : Clean(i.Category, 80);
        c.MonthlyAmount = Math.Round(amount, 2);
        if (i.DueDay != null) c.DueDay = i.DueDay;
        return null;
    }
}
