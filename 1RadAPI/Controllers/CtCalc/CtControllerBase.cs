using _1Rad.Infrastructure.CtCalc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>Who is calling: the CT session, its device and (once picked) the person.</summary>
public sealed class CtCaller
{
    public required CtSession Session { get; init; }
    public required CtDevice Device { get; init; }
    public CtPerson? Person { get; set; }
}

/// <summary>
/// CT Calculations has its own shared sign-in, separate from 1Rad staff accounts. The
/// browser sends its session token in X-CT-Token (never Authorization, so the 1Rad JWT
/// pipeline is not involved). Sessions are stored hashed; a blocked device's sessions
/// stop working at once. Most actions also need a person picked for the device, so that
/// every change is saved under a name.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class CtAuthAttribute : Attribute, IAsyncActionFilter
{
    public const string Header = "X-CT-Token";
    public const string ItemKey = "ct-caller";
    public bool RequirePerson { get; set; } = true;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // A method-level attribute overrides the class-level one.
        var own = context.ActionDescriptor.EndpointMetadata.OfType<CtAuthAttribute>().LastOrDefault();
        if (own != null && !ReferenceEquals(own, this)) { await next(); return; }

        var http = context.HttpContext;
        var token = http.Request.Headers[Header].ToString();
        if (string.IsNullOrWhiteSpace(token))
        {
            context.Result = CtResults.Fail(401, "CT_SIGNED_OUT", "Please sign in.");
            return;
        }

        var db = http.RequestServices.GetRequiredService<CtDbContext>();
        var hash = CtSecurity.Hash(token.Trim());
        var now = DateTime.UtcNow;
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.TokenHash == hash, http.RequestAborted);
        if (session == null || session.RevokedAt != null || session.ExpiresAt <= now)
        {
            context.Result = CtResults.Fail(401, "CT_SIGNED_OUT", "Your session has ended. Please sign in again.");
            return;
        }
        var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == session.DeviceId, http.RequestAborted);
        if (device == null || device.IsBlocked)
        {
            context.Result = CtResults.Fail(403, "CT_DEVICE_BLOCKED", "This device has been blocked. Ask someone at the centre to unblock it.");
            return;
        }
        CtPerson? person = session.PersonId == null ? null
            : await db.People.FirstOrDefaultAsync(p => p.PersonId == session.PersonId, http.RequestAborted);
        if ((own ?? this).RequirePerson && person == null)
        {
            context.Result = CtResults.Fail(403, "CT_PERSON_REQUIRED", "Tell us who is using this device first.");
            return;
        }

        // Touch "last seen" at most every five minutes, not on every keystroke save.
        if (now - session.LastSeenAt > TimeSpan.FromMinutes(5))
        {
            session.LastSeenAt = now;
            device.LastSeenAt = now;
            await db.SaveChangesAsync(http.RequestAborted);
        }

        http.Items[ItemKey] = new CtCaller { Session = session, Device = device, Person = person };
        await next();
    }
}

public static class CtResults
{
    public static ObjectResult Fail(int status, string code, string message, object? data = null) =>
        new(new { success = false, error = message, errorCode = code, data }) { StatusCode = status };
}

[ApiController]
[AllowAnonymous] // not a 1Rad staff endpoint: CtAuth does the checking
public abstract class CtControllerBase : ControllerBase
{
    protected readonly CtDbContext Db;
    protected CtControllerBase(CtDbContext db) { Db = db; }

    protected CtCaller Caller => (CtCaller)HttpContext.Items[CtAuthAttribute.ItemKey]!;
    protected string Who => Caller.Person?.Name ?? "Unknown";

    protected IActionResult Done(object? data) => Ok(new { success = true, data });
    protected IActionResult Bad(string message, string code = "CT_INVALID") => CtResults.Fail(400, code, message);
    protected IActionResult Missing(string what = "That entry") => CtResults.Fail(404, "CT_NOT_FOUND", $"{what} was not found.");

    /// <summary>Queue one activity line; it is saved in the same SaveChanges as the change itself.</summary>
    protected void Log(string action, string entityType, string? entityId, string summary, DateOnly? forDate = null, string? changesJson = null)
    {
        var c = HttpContext.Items[CtAuthAttribute.ItemKey] as CtCaller;
        Db.Activity.Add(new CtActivity
        {
            At = DateTime.UtcNow,
            PersonId = c?.Person?.PersonId,
            PersonName = c?.Person?.Name,
            DeviceId = c?.Device.DeviceId,
            DeviceName = c?.Device.Name,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            ForDate = forDate,
            Summary = summary.Length > 400 ? summary[..400] : summary,
            ChangesJson = changesJson,
        });
    }

    /// <summary>Today on the India clock.</summary>
    protected static DateOnly TodayIst => DateOnly.FromDateTime(_1Rad.Application.Common.IstDateRange.NowIst());

    protected static bool TryMonth(string? s, out DateOnly monthStart)
    {
        monthStart = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (DateOnly.TryParseExact(s.Trim() + "-01", "yyyy-MM-dd", out var d)) { monthStart = d; return true; }
        if (DateOnly.TryParse(s, out d)) { monthStart = CtMath.MonthStart(d); return true; }
        return false;
    }

    protected static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length > max ? t[..max] : t;
    }

    protected static string RowVersionOf(byte[] v) => Convert.ToBase64String(v ?? Array.Empty<byte>());

    /// <summary>True when the client edited an older copy of the row than the one saved now.</summary>
    protected static bool IsStale(byte[] current, string? clientVersion) =>
        !string.IsNullOrEmpty(clientVersion) && clientVersion != RowVersionOf(current);
}
