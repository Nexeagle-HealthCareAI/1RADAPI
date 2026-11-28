using _1Rad.Infrastructure.CtCalc;
using _1RadAPI.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace _1RadAPI.Controllers.CtCalc;

/// <summary>
/// Sign-in for the CT Calculations pages: one shared ID and password for the centre,
/// then "who is using this device?" the first time a browser signs in. The browser
/// keeps a device token (id.secret) so the next sign-in on it is recognised.
/// </summary>
[Route("api/v1/ct/auth")]
public class CtAuthController : CtControllerBase
{
    public CtAuthController(CtDbContext db) : base(db) { }

    public record LoginRequest(string? LoginId, string? Password, string? DeviceToken, bool Remember = true);
    public record PersonRequest(Guid? PersonId, string? Name, string? DeviceName);

    [HttpPost("login")]
    [DistributedRateLimit("ct-login", 20, 300)]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        var settings = await EnsureSettings(ct);
        var loginOk = string.Equals((req.LoginId ?? "").Trim(), settings.LoginId, StringComparison.OrdinalIgnoreCase);
        if (!loginOk || string.IsNullOrEmpty(req.Password) || !CtSecurity.PasswordMatches(settings, req.Password))
            return CtResults.Fail(401, "CT_BAD_LOGIN", "The user ID or password is wrong.");

        if (string.IsNullOrEmpty(settings.PasswordHash))
            settings.PasswordHash = CtSecurity.HashPassword(req.Password); // store the default as a hash from now on

        var ua = Request.Headers.UserAgent.ToString();
        var now = DateTime.UtcNow;
        CtDevice? device = null;
        string? newDeviceToken = null;
        if (TryParseDeviceToken(req.DeviceToken, out var deviceId, out var secret))
        {
            var found = await Db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId, ct);
            if (found != null && found.SecretHash == CtSecurity.Hash(secret)) device = found;
        }
        if (device != null && device.IsBlocked)
            return CtResults.Fail(403, "CT_DEVICE_BLOCKED", "This device has been blocked. Ask someone at the centre to unblock it.");

        var isNewDevice = device == null;
        if (device == null)
        {
            var s = CtSecurity.NewSecret();
            device = new CtDevice
            {
                DeviceId = Guid.NewGuid(),
                SecretHash = CtSecurity.Hash(s),
                Platform = CtSecurity.Platform(ua),
                UserAgent = ua.Length > 400 ? ua[..400] : ua,
                FirstSeenAt = now,
            };
            device.Name = device.Platform!;
            Db.Devices.Add(device);
            newDeviceToken = $"{device.DeviceId:N}.{s}";
        }
        device.LastSeenAt = now;

        CtPerson? person = null;
        if (!isNewDevice && device.LastPersonId != null)
            person = await Db.People.FirstOrDefaultAsync(p => p.PersonId == device.LastPersonId && p.IsActive, ct);

        var token = CtSecurity.NewSecret();
        var session = new CtSession
        {
            SessionId = Guid.NewGuid(),
            TokenHash = CtSecurity.Hash(token),
            DeviceId = device.DeviceId,
            PersonId = person?.PersonId,
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + (req.Remember ? TimeSpan.FromDays(30) : TimeSpan.FromHours(16)),
        };
        Db.Sessions.Add(session);

        if (person != null)
        {
            HttpContext.Items[CtAuthAttribute.ItemKey] = new CtCaller { Session = session, Device = device, Person = person };
            Log(CtActions.SignIn, CtEntityTypes.Device, device.DeviceId.ToString(), "Signed in on a known device");
        }
        await Db.SaveChangesAsync(ct);

        return Done(new
        {
            token,
            deviceToken = newDeviceToken,
            isNewDevice,
            device = DeviceDto(device),
            person = person == null ? null : new { id = person.PersonId, name = person.Name },
            people = await PeopleList(ct),
        });
    }

    /// <summary>Pick (or add) the person using this device. Also renames the device the first time.</summary>
    [HttpPost("person")]
    [CtAuth(RequirePerson = false)]
    public async Task<IActionResult> SetPerson([FromBody] PersonRequest req, CancellationToken ct)
    {
        var caller = Caller;
        CtPerson? person = null;
        if (req.PersonId is Guid pid)
            person = await Db.People.FirstOrDefaultAsync(p => p.PersonId == pid && p.IsActive, ct);
        else
        {
            var name = Clean(req.Name, 100);
            if (name == null || name.Length < 2) return Bad("Please type your full name.");
            person = await Db.People.FirstOrDefaultAsync(p => p.Name == name, ct)
                ?? (Db.People.Local.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)));
            if (person == null)
            {
                var all = await Db.People.ToListAsync(ct);
                person = all.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            }
            if (person == null)
            {
                person = new CtPerson { PersonId = Guid.NewGuid(), Name = name, CreatedAt = DateTime.UtcNow };
                Db.People.Add(person);
            }
            else person.IsActive = true;
        }
        if (person == null) return Missing("That person");

        var device = caller.Device;
        var firstTimeOnDevice = device.LastPersonId == null;
        var previous = caller.Person;
        var deviceName = Clean(req.DeviceName, 100);
        if (deviceName != null) device.Name = deviceName;

        caller.Session.PersonId = person.PersonId;
        device.LastPersonId = person.PersonId;
        caller.Person = person;

        if (firstTimeOnDevice)
            Log(CtActions.NewDevice, CtEntityTypes.Device, device.DeviceId.ToString(), $"Signed in from a new device, named it “{device.Name}”");
        else if (previous == null)
            Log(CtActions.SignIn, CtEntityTypes.Device, device.DeviceId.ToString(), "Signed in on a known device");
        else if (previous.PersonId != person.PersonId)
            Log(CtActions.Switch, CtEntityTypes.Person, person.PersonId.ToString(), $"Took over this device from {previous.Name}");

        await Db.SaveChangesAsync(ct);
        return Done(await Me(ct));
    }

    [HttpGet("me")]
    [CtAuth(RequirePerson = false)]
    public async Task<IActionResult> GetMe(CancellationToken ct) => Done(await Me(ct));

    [HttpGet("people")]
    [CtAuth(RequirePerson = false)]
    public async Task<IActionResult> People(CancellationToken ct) => Done(await PeopleList(ct));

    [HttpPost("logout")]
    [CtAuth(RequirePerson = false)]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        Caller.Session.RevokedAt = DateTime.UtcNow;
        await Db.SaveChangesAsync(ct);
        return Done(null);
    }

    async Task<object> Me(CancellationToken ct)
    {
        var c = Caller;
        var settings = await EnsureSettings(ct);
        return new
        {
            person = c.Person == null ? null : new { id = c.Person.PersonId, name = c.Person.Name },
            device = DeviceDto(c.Device),
            reportingFeePercent = settings.ReportingFeePercent,
            usingDefaultPassword = settings.PasswordHash == null || CtSecurity.PasswordMatches(settings, CtDefaults.Password),
        };
    }

    async Task<List<object>> PeopleList(CancellationToken ct)
    {
        var people = await Db.People.Where(p => p.IsActive).OrderBy(p => p.Name).ToListAsync(ct);
        var devices = await Db.Devices.Where(d => d.LastPersonId != null).ToListAsync(ct);
        return people.Select(p => (object)new
        {
            id = p.PersonId,
            name = p.Name,
            lastDevice = devices.Where(d => d.LastPersonId == p.PersonId).OrderByDescending(d => d.LastSeenAt).Select(d => d.Name).FirstOrDefault(),
        }).ToList();
    }

    static object DeviceDto(CtDevice d) => new { id = d.DeviceId, name = d.Name, platform = d.Platform };

    async Task<CtSettings> EnsureSettings(CancellationToken ct)
    {
        var s = await Db.Settings.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (s != null) return s;
        s = new CtSettings { Id = 1 };
        Db.Settings.Add(s);
        return s;
    }

    static bool TryParseDeviceToken(string? token, out Guid id, out string secret)
    {
        id = Guid.Empty; secret = "";
        if (string.IsNullOrWhiteSpace(token)) return false;
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return false;
        secret = token[(dot + 1)..];
        return Guid.TryParse(token[..dot], out id);
    }
}
