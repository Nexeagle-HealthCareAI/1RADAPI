using _1Rad.Infrastructure.CtCalc;
using FluentAssertions;
using Xunit;

namespace _1Rad.UnitTests.CtCalc;

public class CtMathTests
{
    static readonly DateOnly Nov28 = new(2026, 11, 28);

    static CtRevenueEntry Patient(DateOnly d, decimal amount, decimal less = 0, decimal incentive = 0, string? study = null,
        string? doctor = null, bool film = true, bool deleted = false) =>
        new() { EntryDate = d, PatientName = "P", Amount = amount, LessAmount = less, Incentive = incentive, Study = study,
                ReferredBy = doctor, FilmDelivered = film, IsDeleted = deleted, PaymentMode = "CASH" };

    static CtConstantCost Monthly(string name, decimal amount, DateOnly from, DateOnly? to = null) =>
        new() { ConstantCostId = Guid.NewGuid(), SeriesId = Guid.NewGuid(), Name = name, MonthlyAmount = amount, FromMonth = from, ToMonth = to };

    /// <summary>The design's sample day: 7 patients, ₹27,000 amount, ₹1,000 less, ₹4,800 incentive.</summary>
    static List<CtRevenueEntry> SampleDay() => new()
    {
        Patient(Nov28, 2500, 0, 500, "NCCT Head", "Dr S. Kumar"),
        Patient(Nov28, 6500, 500, 1200, "CECT Abdomen", "Dr A. Rahman"),
        Patient(Nov28, 4000, 0, 800, "HRCT Temporal", "Dr P. Singh", film: false),
        Patient(Nov28, 2500, 200, 0, "NCCT Head", "Self"),
        Patient(Nov28, 6000, 0, 1200, "CECT Chest", "Dr S. Kumar"),
        Patient(Nov28, 3000, 300, 600, "NCCT KUB", "Dr N. Jha"),
        Patient(Nov28, 2500, 0, 500, "ncct head", "Dr A. Rahman", film: false),
    };

    [Fact]
    public void Revenue_SumsTheDayAndLeavesDeletedRowsOut()
    {
        var rows = SampleDay();
        rows.Add(Patient(Nov28, 99999, deleted: true));

        var r = CtMath.Revenue(rows, Nov28, Nov28);

        r.Totals.Patients.Should().Be(7);
        r.Totals.Amount.Should().Be(27000);
        r.Totals.Less.Should().Be(1000);
        r.Totals.Incentive.Should().Be(4800);
        r.Totals.Net.Should().Be(21200);
        r.Totals.Films.Should().Be(5);
        r.Days.Should().ContainSingle().Which.Net.Should().Be(21200);
    }

    [Fact]
    public void Revenue_GroupsStudiesWithoutCaringAboutCase_AndRanksDoctorsByIncentive()
    {
        var r = CtMath.Revenue(SampleDay(), Nov28, Nov28);

        r.Studies.First().Should().Match<CtNameTotal>(s => s.Name == "NCCT Head" && s.Patients == 3 && s.Amount == 7500);
        r.Doctors.First().Should().Match<CtNameTotal>(d => d.Incentive == 1700); // Rahman 1200+500 = Kumar 500+1200 → tie on 1700
    }

    [Fact]
    public void Revenue_FillsEmptyDaysWithZeros_AndRollsUpMonths()
    {
        var rows = new List<CtRevenueEntry> { Patient(new(2026, 10, 31), 1000), Patient(new(2026, 11, 2), 2000) };

        var r = CtMath.Revenue(rows, new(2026, 10, 30), new(2026, 11, 2));

        r.Days.Select(d => d.Net).Should().Equal(0, 1000, 0, 2000);
        r.Months.Select(m => m.Month).Should().Equal("2026-10", "2026-11");
        r.Months.Select(m => m.Net).Should().Equal(1000, 2000);
    }

    [Fact]
    public void Profit_TakesTheReportingFee_VariableCost_AndTheDaysShareOfMonthlyCosts()
    {
        var costs = new List<CtConstantCost> { Monthly("Rent", 45000, new(2026, 1, 1)), Monthly("Salaries", 329000, new(2026, 1, 1)) };
        var expenses = new List<CtExpense>
        {
            new() { ExpenseDate = Nov28, Item = "Contrast", Category = "Consumables", CostType = CtCostType.Variable, Amount = 6300 },
            // A payment of a monthly cost marks it paid; it must not be counted a second time.
            new() { ExpenseDate = Nov28, Item = "Rent", CostType = CtCostType.Constant, Amount = 45000, ConstantCostId = costs[0].ConstantCostId, ForMonth = new(2026, 11, 1) },
        };

        var p = CtMath.Profit(SampleDay(), expenses, costs, 20m, Nov28, Nov28);

        p.Totals.Net.Should().Be(21200);
        p.Totals.Fee.Should().Be(4240);
        p.Totals.Variable.Should().Be(6300);
        p.Totals.Constant.Should().Be(12466.67m);            // ₹3,74,000 ÷ 30 days
        p.Totals.Profit.Should().Be(-1806.67m);              // 21200 − 4240 − 6300 − 12466.67
        p.Totals.LossDays.Should().Be(1);
        p.Costs.Should().Contain(c => c.Type == "FEE" && c.Amount == 4240);
        p.Costs.Should().Contain(c => c.Name == "Consumables" && c.Type == CtCostType.Variable);
    }

    [Fact]
    public void Profit_CountsAOneOffConstantExpenseOnItsDay()
    {
        var expenses = new List<CtExpense> { new() { ExpenseDate = Nov28, Item = "Licence renewal", CostType = CtCostType.Constant, Amount = 5000 } };

        var p = CtMath.Profit(new List<CtRevenueEntry>(), expenses, new List<CtConstantCost>(), 20m, Nov28, Nov28);

        p.Totals.Constant.Should().Be(5000);
        p.Totals.Profit.Should().Be(-5000);
        p.Totals.MarginPercent.Should().BeNull();
        p.Totals.BreakEvenPatientsPerDay.Should().BeNull();
    }

    [Fact]
    public void Profit_KeepsTheOldAmountForMonthsBeforeAChange()
    {
        var series = Guid.NewGuid();
        var costs = new List<CtConstantCost>
        {
            new() { ConstantCostId = Guid.NewGuid(), SeriesId = series, Name = "Rent", MonthlyAmount = 31000, FromMonth = new(2026, 1, 1), ToMonth = new(2026, 10, 1) },
            new() { ConstantCostId = Guid.NewGuid(), SeriesId = series, Name = "Rent", MonthlyAmount = 45000, FromMonth = new(2026, 11, 1) },
        };

        CtMath.ConstantShare(costs, new(2026, 10, 15)).Should().Be(1000);   // 31000 ÷ 31
        CtMath.ConstantShare(costs, new(2026, 11, 15)).Should().Be(1500);   // 45000 ÷ 30
        CtMath.ConstantShare(costs, new(2025, 12, 15)).Should().Be(0);      // before it started
    }

    [Fact]
    public void Profit_BreakEvenIsDailyConstantCostOverWhatEachPatientLeaves()
    {
        // 10 patients on one day, ₹1,000 net each; fee 20% → ₹800 left; ₹100 variable each → ₹700 kept.
        var day = new DateOnly(2026, 11, 1);
        var rows = Enumerable.Range(0, 10).Select(_ => Patient(day, 1000)).ToList();
        var expenses = new List<CtExpense> { new() { ExpenseDate = day, Item = "Films", CostType = CtCostType.Variable, Amount = 1000 } };
        var costs = new List<CtConstantCost> { Monthly("Rent", 210000, new(2026, 11, 1)) }; // ₹7,000 a day

        var p = CtMath.Profit(rows, expenses, costs, 20m, day, day);

        p.Totals.ConstantPerDay.Should().Be(7000);
        p.Totals.BreakEvenPatientsPerDay.Should().Be(10);
        p.Totals.Profit.Should().Be(0);
        p.Totals.MarginPercent.Should().Be(0);
    }
}
