using Microsoft.EntityFrameworkCore;

namespace _1Rad.Infrastructure.CtCalc;

/// <summary>
/// Its own context (same database, separate tables) so CT Calculations never touches the
/// centre-scoped 1Rad model, its tenant filters or its audit trail.
/// </summary>
public class CtDbContext : DbContext
{
    public CtDbContext(DbContextOptions<CtDbContext> options) : base(options) { }

    public DbSet<CtSettings> Settings => Set<CtSettings>();
    public DbSet<CtPerson> People => Set<CtPerson>();
    public DbSet<CtDevice> Devices => Set<CtDevice>();
    public DbSet<CtSession> Sessions => Set<CtSession>();
    public DbSet<CtStudy> Studies => Set<CtStudy>();
    public DbSet<CtRevenueEntry> Revenue => Set<CtRevenueEntry>();
    public DbSet<CtConstantCost> ConstantCosts => Set<CtConstantCost>();
    public DbSet<CtExpense> Expenses => Set<CtExpense>();
    public DbSet<CtActivity> Activity => Set<CtActivity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<CtSettings>(e =>
        {
            e.ToTable("CtSettings");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.LoginId).HasMaxLength(100);
            e.Property(x => x.PasswordHash).HasMaxLength(200);
            e.Property(x => x.ReportingFeePercent).HasPrecision(5, 2);
            e.Property(x => x.UpdatedByName).HasMaxLength(100);
        });
        b.Entity<CtPerson>(e =>
        {
            e.ToTable("CtPeople");
            e.HasKey(x => x.PersonId);
            e.Property(x => x.Name).HasMaxLength(100);
        });
        b.Entity<CtDevice>(e =>
        {
            e.ToTable("CtDevices");
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.SecretHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Platform).HasMaxLength(100);
            e.Property(x => x.UserAgent).HasMaxLength(400);
            e.Property(x => x.BlockedByName).HasMaxLength(100);
            e.HasOne<CtPerson>().WithMany().HasForeignKey(x => x.LastPersonId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CtSession>(e =>
        {
            e.ToTable("CtSessions");
            e.HasKey(x => x.SessionId);
            e.Property(x => x.TokenHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            e.HasIndex(x => x.TokenHash).IsUnique();
            // The foreign keys must be known here too, so a new person or device is
            // saved before the rows that point at it (SQL Server checks the order).
            e.HasOne<CtDevice>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CtPerson>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CtStudy>(e =>
        {
            e.ToTable("CtStudies");
            e.HasKey(x => x.StudyId);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Rate).HasPrecision(12, 2);
        });
        b.Entity<CtRevenueEntry>(e =>
        {
            e.ToTable("CtRevenueEntries");
            e.HasKey(x => x.EntryId);
            e.Property(x => x.EntryId).ValueGeneratedNever();
            e.Property(x => x.PatientName).HasMaxLength(150);
            e.Property(x => x.Gender).HasMaxLength(1);
            e.Property(x => x.Study).HasMaxLength(100);
            e.Property(x => x.History).HasMaxLength(300);
            e.Property(x => x.ReferredBy).HasMaxLength(150);
            e.Property(x => x.PaymentMode).HasMaxLength(10);
            e.Property(x => x.CreatedByName).HasMaxLength(100);
            e.Property(x => x.UpdatedByName).HasMaxLength(100);
            e.Property(x => x.DeletedByName).HasMaxLength(100);
            e.Property(x => x.Amount).HasPrecision(12, 2);
            e.Property(x => x.LessAmount).HasPrecision(12, 2);
            e.Property(x => x.Incentive).HasPrecision(12, 2);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Ignore(x => x.Net);
            e.HasIndex(x => new { x.EntryDate, x.IsDeleted });
        });
        b.Entity<CtConstantCost>(e =>
        {
            e.ToTable("CtConstantCosts");
            e.HasKey(x => x.ConstantCostId);
            e.Property(x => x.ConstantCostId).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(150);
            e.Property(x => x.Category).HasMaxLength(80);
            e.Property(x => x.MonthlyAmount).HasPrecision(12, 2);
            e.Property(x => x.CreatedByName).HasMaxLength(100);
            e.Property(x => x.UpdatedByName).HasMaxLength(100);
            e.Property(x => x.RowVersion).IsRowVersion();
        });
        b.Entity<CtExpense>(e =>
        {
            e.ToTable("CtExpenses");
            e.HasKey(x => x.ExpenseId);
            e.Property(x => x.ExpenseId).ValueGeneratedNever();
            e.Property(x => x.Item).HasMaxLength(150);
            e.Property(x => x.Category).HasMaxLength(80);
            e.Property(x => x.CostType).HasMaxLength(10);
            e.Property(x => x.PaidTo).HasMaxLength(150);
            e.Property(x => x.PaymentMode).HasMaxLength(10);
            e.Property(x => x.Note).HasMaxLength(300);
            e.Property(x => x.Amount).HasPrecision(12, 2);
            e.Property(x => x.CreatedByName).HasMaxLength(100);
            e.Property(x => x.UpdatedByName).HasMaxLength(100);
            e.Property(x => x.DeletedByName).HasMaxLength(100);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.ExpenseDate, x.IsDeleted });
            e.HasOne<CtConstantCost>().WithMany().HasForeignKey(x => x.ConstantCostId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CtActivity>(e =>
        {
            e.ToTable("CtActivityLog", t => t.HasTrigger("TR_CtActivityLog_AppendOnly"));
            e.HasKey(x => x.LogId);
            e.Property(x => x.LogId).ValueGeneratedOnAdd();
            e.Property(x => x.PersonName).HasMaxLength(100);
            e.Property(x => x.DeviceName).HasMaxLength(100);
            e.Property(x => x.Action).HasMaxLength(20);
            e.Property(x => x.EntityType).HasMaxLength(20);
            e.Property(x => x.EntityId).HasMaxLength(50);
            e.Property(x => x.Summary).HasMaxLength(400);
        });
    }
}
