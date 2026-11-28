namespace _1Rad.Infrastructure.CtCalc;

// The sums behind the CT analytics pages. Pure functions over rows already loaded,
// so they are easy to test and the controllers stay thin.
//
//   Net revenue = Amount − Less − Incentive                       (per patient, summed)
//   Reporting fee = Net revenue × fee% (CtSettings, 20 by default)
//   Variable cost = VARIABLE expenses on the day they were paid
//   Constant cost = each monthly cost spread evenly over the days of its month
//                   (₹3,74,000 in a 30-day month = ₹12,466.67 a day), plus any
//                   CONSTANT expense that is NOT a payment of a monthly cost, on its day.
//                   Payments of monthly costs (ConstantCostId set) only mark them paid —
//                   counting them too would count the rent twice.
//   Profit = Net revenue − Reporting fee − Variable cost − Constant cost

public record CtRevenueTotals(int Patients, decimal Amount, decimal Less, decimal Incentive, decimal Net, int Films, decimal AvgPerPatient);
public record CtRevenueDay(DateOnly Date, int Patients, decimal Amount, decimal Less, decimal Incentive, decimal Net);
public record CtRevenueMonth(string Month, int Patients, decimal Amount, decimal Less, decimal Incentive, decimal Net);
public record CtNameTotal(string Name, int Patients, decimal Amount, decimal Incentive);
public record CtModeTotal(string Mode, int Patients, decimal Collected);
public record CtRevenueReport(DateOnly From, DateOnly To, CtRevenueTotals Totals, List<CtRevenueDay> Days, List<CtRevenueMonth> Months,
    List<CtNameTotal> Studies, List<CtNameTotal> Doctors, List<CtModeTotal> Modes);

public record CtProfitTotals(int Patients, int Days, decimal Net, decimal Fee, decimal Variable, decimal Constant, decimal Profit,
    decimal? MarginPercent, decimal FeePercent, decimal VariablePerPatient, decimal ConstantPerDay, decimal AvgPatientsPerDay,
    int? BreakEvenPatientsPerDay, int LossDays);
public record CtProfitDay(DateOnly Date, int Patients, decimal Net, decimal Fee, decimal Variable, decimal Constant, decimal Profit);
public record CtProfitMonth(string Month, int Patients, decimal Net, decimal Fee, decimal Variable, decimal Constant, decimal Profit);
public record CtCostLine(string Name, string Type, decimal Amount);
public record CtProfitReport(DateOnly From, DateOnly To, CtProfitTotals Totals, List<CtProfitDay> Days, List<CtProfitMonth> Months, List<CtCostLine> Costs);

public static class CtMath
{
    public const int MaxRangeDays = 3700; // ~10 years: keeps one request bounded

    public static DateOnly MonthStart(DateOnly d) => new(d.Year, d.Month, 1);
    public static string MonthKey(DateOnly d) => $"{d.Year:D4}-{d.Month:D2}";
    static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    public static IEnumerable<DateOnly> EachDay(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1)) yield return d;
    }

    public static CtRevenueReport Revenue(IEnumerable<CtRevenueEntry> source, DateOnly from, DateOnly to)
    {
        var rows = source.Where(r => !r.IsDeleted && r.EntryDate >= from && r.EntryDate <= to).ToList();
        var byDate = rows.GroupBy(r => r.EntryDate).ToDictionary(g => g.Key, g => g.ToList());

        var days = EachDay(from, to).Select(d =>
        {
            var list = byDate.TryGetValue(d, out var l) ? l : new List<CtRevenueEntry>();
            return new CtRevenueDay(d, list.Count, list.Sum(x => x.Amount), list.Sum(x => x.LessAmount), list.Sum(x => x.Incentive), list.Sum(x => x.Net));
        }).ToList();

        var months = days.GroupBy(d => MonthKey(d.Date)).Select(g => new CtRevenueMonth(g.Key,
            g.Sum(x => x.Patients), g.Sum(x => x.Amount), g.Sum(x => x.Less), g.Sum(x => x.Incentive), g.Sum(x => x.Net))).ToList();

        var n = rows.Count;
        var amount = rows.Sum(x => x.Amount);
        var totals = new CtRevenueTotals(n, amount, rows.Sum(x => x.LessAmount), rows.Sum(x => x.Incentive), rows.Sum(x => x.Net),
            rows.Count(x => x.FilmDelivered), n == 0 ? 0 : R2(amount / n));

        static string Label(string? s, string blank) => string.IsNullOrWhiteSpace(s) ? blank : s.Trim();
        var studies = rows.GroupBy(r => Label(r.Study, "Not given"), StringComparer.OrdinalIgnoreCase)
            .Select(g => new CtNameTotal(g.First().Study?.Trim() ?? g.Key, g.Count(), g.Sum(x => x.Amount), g.Sum(x => x.Incentive)))
            .OrderByDescending(x => x.Patients).ThenByDescending(x => x.Amount).ToList();
        var doctors = rows.GroupBy(r => Label(r.ReferredBy, "Not given"), StringComparer.OrdinalIgnoreCase)
            .Select(g => new CtNameTotal(Label(g.First().ReferredBy, "Not given"), g.Count(), g.Sum(x => x.Amount), g.Sum(x => x.Incentive)))
            .OrderByDescending(x => x.Incentive).ThenByDescending(x => x.Patients).ToList();
        var modes = rows.GroupBy(r => string.IsNullOrWhiteSpace(r.PaymentMode) ? "NOT_GIVEN" : r.PaymentMode!)
            .Select(g => new CtModeTotal(g.Key, g.Count(), g.Sum(x => x.Amount - x.LessAmount)))
            .OrderByDescending(x => x.Collected).ToList();

        return new CtRevenueReport(from, to, totals, days, months, studies, doctors, modes);
    }

    /// <summary>The constant cost that falls on one day (monthly amounts spread over the month).</summary>
    public static decimal ConstantShare(IEnumerable<CtConstantCost> costs, DateOnly day)
    {
        var month = MonthStart(day);
        var dim = DateTime.DaysInMonth(day.Year, day.Month);
        return costs.Where(c => c.CountsIn(month)).Sum(c => c.MonthlyAmount) / dim;
    }

    public static CtProfitReport Profit(IEnumerable<CtRevenueEntry> revenueSource, IEnumerable<CtExpense> expenseSource,
        IEnumerable<CtConstantCost> costSource, decimal feePercent, DateOnly from, DateOnly to)
    {
        var fee = feePercent / 100m;
        var revenue = revenueSource.Where(r => !r.IsDeleted && r.EntryDate >= from && r.EntryDate <= to).ToList();
        var expenses = expenseSource.Where(e => !e.IsDeleted && e.ExpenseDate >= from && e.ExpenseDate <= to).ToList();
        var costs = costSource.Where(c => !c.IsDeleted).ToList();

        var revByDay = revenue.GroupBy(r => r.EntryDate).ToDictionary(g => g.Key, g => (n: g.Count(), net: g.Sum(x => x.Net)));
        var varByDay = expenses.Where(e => e.CostType == CtCostType.Variable).GroupBy(e => e.ExpenseDate).ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));
        var oneOffConstByDay = expenses.Where(e => e.CostType == CtCostType.Constant && e.ConstantCostId == null)
            .GroupBy(e => e.ExpenseDate).ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var days = new List<CtProfitDay>();
        var costShare = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in EachDay(from, to))
        {
            var (n, net) = revByDay.TryGetValue(d, out var r) ? r : (0, 0m);
            var v = varByDay.GetValueOrDefault(d);
            var month = MonthStart(d);
            var dim = DateTime.DaysInMonth(d.Year, d.Month);
            decimal c = oneOffConstByDay.GetValueOrDefault(d);
            foreach (var cost in costs.Where(x => x.CountsIn(month)))
            {
                var share = cost.MonthlyAmount / dim;
                c += share;
                costShare[cost.Name] = costShare.GetValueOrDefault(cost.Name) + share;
            }
            var f = net * fee;
            days.Add(new CtProfitDay(d, n, R2(net), R2(f), R2(v), R2(c), R2(net - f - v - c)));
        }

        var months = days.GroupBy(d => MonthKey(d.Date)).Select(g => new CtProfitMonth(g.Key, g.Sum(x => x.Patients),
            g.Sum(x => x.Net), g.Sum(x => x.Fee), g.Sum(x => x.Variable), g.Sum(x => x.Constant), g.Sum(x => x.Profit))).ToList();

        var patients = days.Sum(x => x.Patients);
        var totNet = revenue.Sum(x => x.Net);
        var totFee = totNet * fee;
        var totVar = expenses.Where(e => e.CostType == CtCostType.Variable).Sum(x => x.Amount);
        var totConst = days.Sum(x => x.Constant);
        var profit = totNet - totFee - totVar - totConst;
        var dayCount = days.Count;
        var netPer = patients == 0 ? 0 : totNet / patients;
        var varPer = patients == 0 ? 0 : totVar / patients;
        var constPerDay = dayCount == 0 ? 0 : totConst / dayCount;
        // What each patient leaves after the fee and their variable cost; the constant cost
        // of a day divided by that is how many patients a day pay for the fixed costs.
        var keepPer = netPer * (1 - fee) - varPer;
        int? breakEven = patients == 0 || keepPer <= 0 ? null : (int)Math.Ceiling(constPerDay / keepPer);

        var totals = new CtProfitTotals(patients, dayCount, R2(totNet), R2(totFee), R2(totVar), R2(totConst), R2(profit),
            totNet == 0 ? null : Math.Round(profit / totNet * 100, 1), feePercent, R2(varPer), R2(constPerDay),
            dayCount == 0 ? 0 : Math.Round((decimal)patients / dayCount, 1), breakEven, days.Count(x => x.Profit < 0));

        var lines = new List<CtCostLine>();
        if (totFee > 0) lines.Add(new CtCostLine($"Reporting fee ({feePercent:0.##}%)", "FEE", R2(totFee)));
        lines.AddRange(costShare.Select(kv => new CtCostLine(kv.Key, CtCostType.Constant, R2(kv.Value))));
        lines.AddRange(expenses.Where(e => e.CostType == CtCostType.Constant && e.ConstantCostId == null)
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Category) ? e.Item : e.Category!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CtCostLine(g.Key, CtCostType.Constant, R2(g.Sum(x => x.Amount)))));
        lines.AddRange(expenses.Where(e => e.CostType == CtCostType.Variable)
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Category) ? e.Item : e.Category!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CtCostLine(g.Key, CtCostType.Variable, R2(g.Sum(x => x.Amount)))));
        // Same name under both types (rare) stays as two lines; biggest first.
        lines = lines.OrderByDescending(x => x.Amount).ToList();

        return new CtProfitReport(from, to, totals, days, months, lines);
    }
}
