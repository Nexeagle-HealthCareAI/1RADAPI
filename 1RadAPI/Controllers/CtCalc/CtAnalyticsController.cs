using _1Rad.Infrastructure.CtCalc;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>
/// Revenue and profit for a day, a month, a custom range or everything. Leave "from" out
/// for "all time" (it starts at the first entry). The sums live in CtMath.
/// </summary>
[Route("api/v1/ct")]
[CtAuth]
public class CtAnalyticsController : CtControllerBase
{
    public CtAnalyticsController(CtDbContext db) : base(db) { }

    [HttpGet("analytics/revenue")]
    public async Task<IActionResult> Revenue([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct)
    {
        var (f, t, error) = await Range(from, to, ct);
        if (error != null) return Bad(error);
        var rows = await Db.Revenue.AsNoTracking().Where(r => !r.IsDeleted && r.EntryDate >= f && r.EntryDate <= t).ToListAsync(ct);
        return Done(CtMath.Revenue(rows, f, t));
    }

    [HttpGet("analytics/profit")]
    public async Task<IActionResult> Profit([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct)
    {
        var (f, t, error) = await Range(from, to, ct);
        if (error != null) return Bad(error);
        var (rev, exp, costs, fee) = await Load(f, t, ct);
        return Done(CtMath.Profit(rev, exp, costs, fee, f, t));
    }

    /// <summary>Excel workbook: every patient, every expense and the day-by-day profit for the range.</summary>
    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct)
    {
        var (f, t, error) = await Range(from, to, ct);
        if (error != null) return Bad(error);
        var (rev, exp, costs, fee) = await Load(f, t, ct);
        var profit = CtMath.Profit(rev, exp, costs, fee, f, t);

        using var wb = new XLWorkbook();
        const string money = "#,##,##0.00";

        var ws = wb.Worksheets.Add("Patients");
        string[] h1 = { "Date", "Patient", "Age", "Sex", "Study", "History", "Referred by", "Film delivered", "Amount", "Less", "Incentive", "Net", "Paid by", "Entered by" };
        for (var i = 0; i < h1.Length; i++) ws.Cell(1, i + 1).Value = h1[i];
        var row = 2;
        foreach (var r in rev.OrderBy(x => x.EntryDate).ThenBy(x => x.CreatedAt))
        {
            ws.Cell(row, 1).Value = r.EntryDate.ToDateTime(TimeOnly.MinValue);
            ws.Cell(row, 2).Value = r.PatientName;
            if (r.Age != null) ws.Cell(row, 3).Value = r.Age.Value;
            ws.Cell(row, 4).Value = r.Gender ?? "";
            ws.Cell(row, 5).Value = r.Study ?? "";
            ws.Cell(row, 6).Value = r.History ?? "";
            ws.Cell(row, 7).Value = r.ReferredBy ?? "";
            ws.Cell(row, 8).Value = r.FilmDelivered ? "Yes" : "No";
            ws.Cell(row, 9).Value = r.Amount;
            ws.Cell(row, 10).Value = r.LessAmount;
            ws.Cell(row, 11).Value = r.Incentive;
            ws.Cell(row, 12).Value = r.Net;
            ws.Cell(row, 13).Value = r.PaymentMode ?? "";
            ws.Cell(row, 14).Value = r.CreatedByName ?? "";
            row++;
        }
        ws.Column(1).Style.DateFormat.Format = "dd-mmm-yyyy";
        ws.Range(2, 9, Math.Max(2, row), 12).Style.NumberFormat.Format = money;

        var we = wb.Worksheets.Add("Expenses");
        string[] h2 = { "Date", "Item", "Category", "Type", "Paid to", "Paid by", "Amount", "For month", "Entered by" };
        for (var i = 0; i < h2.Length; i++) we.Cell(1, i + 1).Value = h2[i];
        row = 2;
        foreach (var e in exp.OrderBy(x => x.ExpenseDate).ThenBy(x => x.CreatedAt))
        {
            we.Cell(row, 1).Value = e.ExpenseDate.ToDateTime(TimeOnly.MinValue);
            we.Cell(row, 2).Value = e.Item;
            we.Cell(row, 3).Value = e.Category ?? "";
            we.Cell(row, 4).Value = e.CostType == CtCostType.Constant ? "Constant" : "Variable";
            we.Cell(row, 5).Value = e.PaidTo ?? "";
            we.Cell(row, 6).Value = e.PaymentMode ?? "";
            we.Cell(row, 7).Value = e.Amount;
            we.Cell(row, 8).Value = e.ForMonth == null ? "" : CtMath.MonthKey(e.ForMonth.Value);
            we.Cell(row, 9).Value = e.CreatedByName ?? "";
            row++;
        }
        we.Column(1).Style.DateFormat.Format = "dd-mmm-yyyy";
        we.Range(2, 7, Math.Max(2, row), 7).Style.NumberFormat.Format = money;

        var wp = wb.Worksheets.Add("Profit by day");
        string[] h3 = { "Date", "Patients", "Net revenue", $"Reporting fee ({fee:0.##}%)", "Variable cost", "Constant cost", "Profit" };
        for (var i = 0; i < h3.Length; i++) wp.Cell(1, i + 1).Value = h3[i];
        row = 2;
        foreach (var d in profit.Days)
        {
            wp.Cell(row, 1).Value = d.Date.ToDateTime(TimeOnly.MinValue);
            wp.Cell(row, 2).Value = d.Patients;
            wp.Cell(row, 3).Value = d.Net;
            wp.Cell(row, 4).Value = d.Fee;
            wp.Cell(row, 5).Value = d.Variable;
            wp.Cell(row, 6).Value = d.Constant;
            wp.Cell(row, 7).Value = d.Profit;
            row++;
        }
        wp.Cell(row, 1).Value = "Total";
        wp.Cell(row, 2).Value = profit.Totals.Patients;
        wp.Cell(row, 3).Value = profit.Totals.Net;
        wp.Cell(row, 4).Value = profit.Totals.Fee;
        wp.Cell(row, 5).Value = profit.Totals.Variable;
        wp.Cell(row, 6).Value = profit.Totals.Constant;
        wp.Cell(row, 7).Value = profit.Totals.Profit;
        wp.Row(row).Style.Font.Bold = true;
        wp.Column(1).Style.DateFormat.Format = "dd-mmm-yyyy";
        wp.Range(2, 3, row, 7).Style.NumberFormat.Format = money;

        foreach (var sheet in wb.Worksheets)
        {
            sheet.Row(1).Style.Font.Bold = true;
            sheet.SheetView.FreezeRows(1);
            sheet.Columns().AdjustToContents(1, 200);
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"ct-calculations-{f:yyyy-MM-dd}-to-{t:yyyy-MM-dd}.xlsx");
    }

    async Task<(List<CtRevenueEntry>, List<CtExpense>, List<CtConstantCost>, decimal)> Load(DateOnly f, DateOnly t, CancellationToken ct)
    {
        var rev = await Db.Revenue.AsNoTracking().Where(r => !r.IsDeleted && r.EntryDate >= f && r.EntryDate <= t).ToListAsync(ct);
        var exp = await Db.Expenses.AsNoTracking().Where(e => !e.IsDeleted && e.ExpenseDate >= f && e.ExpenseDate <= t).ToListAsync(ct);
        var costs = await Db.ConstantCosts.AsNoTracking().Where(c => !c.IsDeleted).ToListAsync(ct);
        var fee = await Db.Settings.AsNoTracking().Where(s => s.Id == 1).Select(s => (decimal?)s.ReportingFeePercent).FirstOrDefaultAsync(ct) ?? 20m;
        return (rev, exp, costs, fee);
    }

    async Task<(DateOnly, DateOnly, string?)> Range(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var t = to ?? TodayIst;
        DateOnly f;
        if (from != null) f = from.Value;
        else
        {
            // "All time": from the first patient or expense (or the first month a cost counts).
            var firstRev = await Db.Revenue.Where(r => !r.IsDeleted).MinAsync(r => (DateOnly?)r.EntryDate, ct);
            var firstExp = await Db.Expenses.Where(e => !e.IsDeleted).MinAsync(e => (DateOnly?)e.ExpenseDate, ct);
            var first = new[] { firstRev, firstExp }.Where(x => x != null).Select(x => x!.Value).DefaultIfEmpty(t).Min();
            f = first > t ? t : first;
        }
        if (f > t) return (f, t, "The start date is after the end date.");
        if (t.DayNumber - f.DayNumber > CtMath.MaxRangeDays) return (f, t, "Pick a range of up to 10 years.");
        return (f, t, null);
    }
}
