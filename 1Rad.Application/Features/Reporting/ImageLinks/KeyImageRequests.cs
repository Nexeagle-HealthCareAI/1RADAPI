using _1Rad.Application.Interfaces;
using _1Rad.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace _1Rad.Application.Features.Reporting.ImageLinks;

/// <summary>Which report the key images belong to: a visit study, or a PACS study.</summary>
public record ReportOwner(Guid? AppointmentId, Guid? AppointmentServiceId, Guid? ImagingStudyId)
{
    public bool IsStudy => ImagingStudyId is Guid g && g != Guid.Empty;
    public bool IsVisit => AppointmentId is Guid g && g != Guid.Empty;

    public IQueryable<ReportKeyImage> Filter(IQueryable<ReportKeyImage> q) => IsStudy
        ? q.Where(k => k.ImagingStudyId == ImagingStudyId)
        : q.Where(k => k.AppointmentId == AppointmentId && k.AppointmentServiceId == AppointmentServiceId);
}

public record KeyImageDto(Guid Id, Guid? StudyAssetId, string? SeriesInstanceUid, string SopInstanceUid, int? FrameIndex, int? SliceIndex, string? Note, DateTime CreatedAt,
    string? MarksJson = null, double? WindowCenter = null, double? WindowWidth = null, string? PartKey = null, bool InReport = false, int SortOrder = 0);

public record GetKeyImagesQuery(ReportOwner Owner) : IRequest<IReadOnlyList<KeyImageDto>>;

public class GetKeyImagesQueryHandler : IRequestHandler<GetKeyImagesQuery, IReadOnlyList<KeyImageDto>>
{
    private readonly IApplicationDbContext _db;
    public GetKeyImagesQueryHandler(IApplicationDbContext db) => _db = db;

    public async Task<IReadOnlyList<KeyImageDto>> Handle(GetKeyImagesQuery q, CancellationToken ct)
    {
        if (!q.Owner.IsStudy && !q.Owner.IsVisit) return Array.Empty<KeyImageDto>();
        return await q.Owner.Filter(_db.ReportKeyImages.AsNoTracking())
            .OrderBy(k => k.SortOrder).ThenBy(k => k.CreatedAt)
            .Select(k => new KeyImageDto(k.Id, k.StudyAssetId, k.SeriesInstanceUid, k.SopInstanceUid, k.FrameIndex, k.SliceIndex, k.Note, k.CreatedAt,
                k.MarksJson, k.WindowCenter, k.WindowWidth, k.PartKey, k.InReport, k.SortOrder))
            .ToListAsync(ct);
    }
}

/// <summary>Mark an image as key (idempotent per instance + frame). At most 24 per report.</summary>
public record AddKeyImageCommand(ReportOwner Owner, Guid? StudyAssetId, string? SeriesInstanceUid, string SopInstanceUid, int? FrameIndex, int? SliceIndex, string? Note,
    bool InReport = false, string? PartKey = null, double? WindowCenter = null, double? WindowWidth = null) : IRequest<KeyImageDto>;

public class AddKeyImageCommandHandler : IRequestHandler<AddKeyImageCommand, KeyImageDto>
{
    public const int MaxPerReport = 24;
    private readonly IApplicationDbContext _db;
    public AddKeyImageCommandHandler(IApplicationDbContext db) => _db = db;

    public async Task<KeyImageDto> Handle(AddKeyImageCommand c, CancellationToken ct)
    {
        var sop = (c.SopInstanceUid ?? string.Empty).Trim();
        if (sop.Length == 0 || sop.Length > 64) throw new ArgumentException("A key image needs the image's DICOM instance UID.");
        await EnsureOwnerAsync(c.Owner, ct);

        var existing = await c.Owner.Filter(_db.ReportKeyImages)
            .FirstOrDefaultAsync(k => k.SopInstanceUid == sop && k.FrameIndex == c.FrameIndex, ct);
        if (existing != null) return Dto(existing);

        if (await c.Owner.Filter(_db.ReportKeyImages).CountAsync(ct) >= MaxPerReport)
            throw new ArgumentException($"A report can have up to {MaxPerReport} key images.");

        // Fill series / asset from the slice index when the viewer didn't send them.
        var slice = await _db.StudySliceIndexes.AsNoTracking()
            .Where(s => s.SopInstanceUID == sop)
            .Select(s => new { s.AssetId, s.SeriesUID })
            .FirstOrDefaultAsync(ct);

        var uc = _db.UserContext;
        var row = new ReportKeyImage
        {
            HospitalId = uc.HospitalId,
            AppointmentId = c.Owner.IsStudy ? null : c.Owner.AppointmentId,
            AppointmentServiceId = c.Owner.IsStudy ? null : c.Owner.AppointmentServiceId,
            ImagingStudyId = c.Owner.IsStudy ? c.Owner.ImagingStudyId : null,
            StudyAssetId = c.StudyAssetId ?? slice?.AssetId,
            SeriesInstanceUid = Trim(c.SeriesInstanceUid, 64) ?? slice?.SeriesUID,
            SopInstanceUid = sop,
            FrameIndex = c.FrameIndex,
            SliceIndex = c.SliceIndex,
            Note = Trim(c.Note, 200),
            InReport = c.InReport,
            PartKey = Trim(c.PartKey, 80),
            WindowCenter = c.WindowCenter,
            WindowWidth = c.WindowWidth is double w && w > 0 ? w : null,
            // New pictures go last in the print order.
            SortOrder = await c.Owner.Filter(_db.ReportKeyImages).CountAsync(ct),
            CreatedByUserId = uc.UserId == Guid.Empty ? null : uc.UserId,
        };
        _db.ReportKeyImages.Add(row);
        await _db.SaveChangesAsync(ct);
        return Dto(row);
    }

    private async Task EnsureOwnerAsync(ReportOwner o, CancellationToken ct)
    {
        if (o.IsStudy)
        {
            if (!await _db.ImagingStudies.AnyAsync(s => s.Id == o.ImagingStudyId, ct))
                throw new KeyNotFoundException("Study not found.");
            return;
        }
        if (!o.IsVisit) throw new ArgumentException("Say which visit or study the key image belongs to.");
        if (!await _db.Appointments.AnyAsync(a => a.AppointmentId == o.AppointmentId, ct))
            throw new KeyNotFoundException("Visit not found.");
        if (o.AppointmentServiceId is Guid sid &&
            !await _db.AppointmentServices.AnyAsync(s => s.Id == sid && s.AppointmentId == o.AppointmentId, ct))
            throw new ArgumentException("That study is not on this visit.");
    }

    internal static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : (s.Trim().Length > max ? s.Trim()[..max] : s.Trim());

    internal static KeyImageDto Dto(ReportKeyImage k) =>
        new(k.Id, k.StudyAssetId, k.SeriesInstanceUid, k.SopInstanceUid, k.FrameIndex, k.SliceIndex, k.Note, k.CreatedAt,
            k.MarksJson, k.WindowCenter, k.WindowWidth, k.PartKey, k.InReport, k.SortOrder);
}

/// <summary>Is the report these pictures belong to already signed? Its pictures are then locked.</summary>
internal static class KeyImageLock
{
    public static Task<bool> IsSignedAsync(IApplicationDbContext db, ReportKeyImage k, CancellationToken ct) =>
        k.ImagingStudyId is Guid study
            ? db.DiagnosticReports.AsNoTracking().AnyAsync(r => r.ImagingStudyId == study && r.IsFinalized, ct)
            : db.DiagnosticReports.AsNoTracking().AnyAsync(r => r.AppointmentId == k.AppointmentId
                && r.AppointmentServiceId == k.AppointmentServiceId && r.IsFinalized, ct);
}

/// <summary>
/// Change a kept picture: its caption, the marks drawn on it, the part it belongs to, whether it
/// prints and in what order, and its brightness. A value left null is not changed; an empty caption,
/// part or marks text clears it. Refused once the report is signed.
/// </summary>
public record UpdateKeyImageCommand(Guid Id, string? Note, string? MarksJson, string? PartKey, bool? InReport, int? SortOrder,
    double? WindowCenter, double? WindowWidth) : IRequest<KeyImageDto?>;

public class UpdateKeyImageCommandHandler : IRequestHandler<UpdateKeyImageCommand, KeyImageDto?>
{
    public const int MaxMarksLength = 8000;
    public const int MaxInReport = 6;
    private readonly IApplicationDbContext _db;
    public UpdateKeyImageCommandHandler(IApplicationDbContext db) => _db = db;

    public async Task<KeyImageDto?> Handle(UpdateKeyImageCommand c, CancellationToken ct)
    {
        var row = await _db.ReportKeyImages.FirstOrDefaultAsync(k => k.Id == c.Id, ct);
        if (row == null) return null;
        if (await KeyImageLock.IsSignedAsync(_db, row, ct))
            throw new InvalidOperationException("This report is signed, so its pictures can no longer be changed.");

        if (c.Note != null) row.Note = AddKeyImageCommandHandler.Trim(c.Note, 200);
        if (c.PartKey != null) row.PartKey = AddKeyImageCommandHandler.Trim(c.PartKey, 80);
        if (c.MarksJson != null)
        {
            var marks = c.MarksJson.Trim();
            if (marks.Length == 0) row.MarksJson = null;
            else
            {
                if (marks.Length > MaxMarksLength) throw new ArgumentException("There are too many marks on this picture.");
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(marks);
                    if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                        throw new ArgumentException("The marks must be a list.");
                }
                catch (System.Text.Json.JsonException) { throw new ArgumentException("The marks could not be read."); }
                row.MarksJson = marks;
            }
        }
        if (c.InReport is bool inReport && inReport != row.InReport)
        {
            if (inReport)
            {
                var owner = new ReportOwner(row.AppointmentId, row.AppointmentServiceId, row.ImagingStudyId);
                if (await owner.Filter(_db.ReportKeyImages).CountAsync(k => k.InReport, ct) >= MaxInReport)
                    throw new ArgumentException($"A report can print up to {MaxInReport} pictures.");
            }
            row.InReport = inReport;
        }
        if (c.SortOrder is int order) row.SortOrder = Math.Clamp(order, 0, 999);
        if (c.WindowCenter is double wc && c.WindowWidth is double ww && ww > 0)
        {
            row.WindowCenter = wc;
            row.WindowWidth = ww;
        }
        await _db.SaveChangesAsync(ct);
        return AddKeyImageCommandHandler.Dto(row);
    }
}

/// <summary>The kept picture as a JPEG, for the report on screen and on paper. Null when it cannot be found or read.</summary>
public record GetKeyImagePictureQuery(Guid Id, int MaxDim = 1200) : IRequest<byte[]?>;

public class GetKeyImagePictureQueryHandler : IRequestHandler<GetKeyImagePictureQuery, byte[]?>
{
    public const int MaxCopies = 6;
    private readonly IApplicationDbContext _db;
    private readonly IReportPictureRenderer _renderer;
    public GetKeyImagePictureQueryHandler(IApplicationDbContext db, IReportPictureRenderer renderer)
    {
        _db = db;
        _renderer = renderer;
    }

    public async Task<byte[]?> Handle(GetKeyImagePictureQuery q, CancellationToken ct)
    {
        var key = await _db.ReportKeyImages.AsNoTracking().FirstOrDefaultAsync(k => k.Id == q.Id, ct);
        if (key == null) return null;
        // The same picture can be stored more than once (a study uploaded twice), and an older
        // copy's file may be gone. Start with the copy the doctor was looking at, then try the rest.
        var copies = await _db.StudySliceIndexes.AsNoTracking()
            .Where(s => s.SopInstanceUID == key.SopInstanceUid)
            .OrderByDescending(s => s.ExtractedAt)
            .Select(s => new { s.AssetId, s.BlobUrl })
            .Take(MaxCopies)
            .ToListAsync(ct);
        var urls = copies
            .OrderByDescending(c => key.StudyAssetId != null && c.AssetId == key.StudyAssetId)
            .Select(c => c.BlobUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct()
            .ToList();
        var maxDim = Math.Clamp(q.MaxDim, 200, 2000);
        foreach (var url in urls)
        {
            var jpeg = await _renderer.RenderAsync(url, key.FrameIndex ?? 0, maxDim, key.WindowCenter, key.WindowWidth, ct);
            if (jpeg != null) return jpeg;
        }
        return null;
    }
}

public record RemoveKeyImageCommand(Guid Id) : IRequest<bool>;

public class RemoveKeyImageCommandHandler : IRequestHandler<RemoveKeyImageCommand, bool>
{
    private readonly IApplicationDbContext _db;
    public RemoveKeyImageCommandHandler(IApplicationDbContext db) => _db = db;

    public async Task<bool> Handle(RemoveKeyImageCommand c, CancellationToken ct)
    {
        var row = await _db.ReportKeyImages.FirstOrDefaultAsync(k => k.Id == c.Id, ct);
        if (row == null) return false;
        // A picture printed in a signed report stays with it.
        if (row.InReport && await KeyImageLock.IsSignedAsync(_db, row, ct))
            throw new InvalidOperationException("This picture is printed in a signed report, so it cannot be removed.");
        _db.ReportKeyImages.Remove(row);
        await _db.SaveChangesAsync(ct);
        return true;
    }
}
