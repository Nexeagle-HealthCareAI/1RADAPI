namespace _1Rad.Infrastructure.CtCalc;

// CT Calculations — a standalone day book for the CT room (pages at /ct).
// These tables are not linked to any other 1Rad table: their own sign-in, people,
// devices and data. Schema: 1RADDatabase/schema/122_ct_calculations.sql.

public class CtSettings
{
    public int Id { get; set; } = 1;
    public string LoginId { get; set; } = CtDefaults.LoginId;
    public string? PasswordHash { get; set; }
    public decimal ReportingFeePercent { get; set; } = 20m;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedByName { get; set; }
}

public static class CtDefaults
{
    public const string LoginId = "admin@123";
    /// <summary>Used until someone sets a new password; its hash is stored on the first sign-in.</summary>
    public const string Password = "123456";
}

public class CtPerson
{
    public Guid PersonId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class CtDevice
{
    public Guid DeviceId { get; set; } = Guid.NewGuid();
    public string SecretHash { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Platform { get; set; }
    public string? UserAgent { get; set; }
    public Guid? LastPersonId { get; set; }
    public DateTime FirstSeenAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
    public bool IsBlocked { get; set; }
    public DateTime? BlockedAt { get; set; }
    public string? BlockedByName { get; set; }
}

public class CtSession
{
    public Guid SessionId { get; set; } = Guid.NewGuid();
    public string TokenHash { get; set; } = "";
    public Guid DeviceId { get; set; }
    public Guid? PersonId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

public class CtStudy
{
    public Guid StudyId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public decimal Rate { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class CtRevenueEntry
{
    public Guid EntryId { get; set; } = Guid.NewGuid();
    public DateOnly EntryDate { get; set; }
    public string PatientName { get; set; } = "";
    public int? Age { get; set; }
    public string? Gender { get; set; }
    public string? Study { get; set; }
    public string? History { get; set; }
    public string? ReferredBy { get; set; }
    public bool FilmDelivered { get; set; } = true;
    public decimal Amount { get; set; }
    public decimal LessAmount { get; set; }
    public decimal Incentive { get; set; }
    public string? PaymentMode { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByPersonId { get; set; }
    public string? CreatedByName { get; set; }
    public Guid? CreatedDeviceId { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedByName { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    /// <summary>Amount − Less − Incentive.</summary>
    public decimal Net => Amount - LessAmount - Incentive;
}

public class CtConstantCost
{
    public Guid ConstantCostId { get; set; } = Guid.NewGuid();
    /// <summary>Groups the versions of one cost (a change of amount closes one row and opens the next).</summary>
    public Guid SeriesId { get; set; }
    public string Name { get; set; } = "";
    public string? Category { get; set; }
    public decimal MonthlyAmount { get; set; }
    public byte? DueDay { get; set; }
    /// <summary>First day of the first month this version counts.</summary>
    public DateOnly FromMonth { get; set; }
    /// <summary>First day of the last month this version counts; null while it runs.</summary>
    public DateOnly? ToMonth { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedByName { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
    public bool IsDeleted { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public bool CountsIn(DateOnly monthStart) =>
        !IsDeleted && FromMonth <= monthStart && (ToMonth == null || ToMonth >= monthStart);
}

public class CtExpense
{
    public Guid ExpenseId { get; set; } = Guid.NewGuid();
    public DateOnly ExpenseDate { get; set; }
    public string Item { get; set; } = "";
    public string? Category { get; set; }
    public string CostType { get; set; } = CtCostType.Variable;
    public string? PaidTo { get; set; }
    public string? PaymentMode { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public Guid? ConstantCostId { get; set; }
    public DateOnly? ForMonth { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByPersonId { get; set; }
    public string? CreatedByName { get; set; }
    public Guid? CreatedDeviceId { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? DeletedByName { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

public static class CtCostType
{
    public const string Variable = "VARIABLE";
    public const string Constant = "CONSTANT";
}

public class CtActivity
{
    public long LogId { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    public Guid? PersonId { get; set; }
    public string? PersonName { get; set; }
    public Guid? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityId { get; set; }
    public DateOnly? ForDate { get; set; }
    public string Summary { get; set; } = "";
    public string? ChangesJson { get; set; }
}

public static class CtActions
{
    public const string Add = "ADD", Edit = "EDIT", Delete = "DELETE", Restore = "RESTORE",
        SignIn = "SIGN_IN", NewDevice = "NEW_DEVICE", Switch = "SWITCH", Block = "BLOCK", Unblock = "UNBLOCK",
        Pay = "PAY", Settings = "SETTINGS", SignOut = "SIGN_OUT";
}

public static class CtEntityTypes
{
    public const string Revenue = "REVENUE", Expense = "EXPENSE", Constant = "CONSTANT", Study = "STUDY",
        Device = "DEVICE", Person = "PERSON", Settings = "SETTINGS";
}
