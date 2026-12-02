using _1Rad.Domain.Common;

namespace _1Rad.Domain.Entities;

public static class StudySharePurpose
{
    public const string Referrer = "REFERRER"; // the doctor who sent the patient: report with the pictures
    public const string Anyone = "ANYONE";     // patient, family or any doctor: view only
    public const string Outside = "OUTSIDE";   // an outside doctor writes and signs the report through the link
    public static readonly string[] All = { Referrer, Anyone, Outside };
}

/// <summary>
/// One share link for one imaging study (Dec 2026). Unlike the older stateless
/// 24-hour token, a share is a row: it can be listed ("who can see it now"),
/// stopped, given a 4-digit code, and it records when it was opened.
/// Table dbo.StudyShares (DB script 123). Only a SHA-256 hash of the link's
/// secret is stored, so the link itself cannot be read back from the database.
/// </summary>
public class StudyShare : IHospitalContext
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HospitalId { get; set; }
    public Guid ImagingStudyId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string Purpose { get; set; } = StudySharePurpose.Anyone;
    public string? RecipientName { get; set; }
    public string? RecipientMobile { get; set; }
    public bool IncludeReport { get; set; } = true;
    public bool IncludePictures { get; set; } = true;
    public bool IncludeHistory { get; set; }
    public string? PinHash { get; set; }
    public int FailedPinCount { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FirstOpenedAt { get; set; }
    public DateTime? LastOpenedAt { get; set; }
    public int OpenCount { get; set; }
    // OUTSIDE only: set when the outside doctor signs. From then on the link is read-only.
    public DateTime? CompletedAt { get; set; }
    public Guid? ReportId { get; set; }
}
