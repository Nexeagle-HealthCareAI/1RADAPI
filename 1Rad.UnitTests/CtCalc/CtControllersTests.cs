using System.Text.Json;
using _1Rad.Infrastructure.CtCalc;
using _1RadAPI.Controllers.CtCalc;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace _1Rad.UnitTests.CtCalc;

public class CtControllersTests
{
    static CtDbContext NewDb() => new(new DbContextOptionsBuilder<CtDbContext>()
        .UseInMemoryDatabase("ct-" + Guid.NewGuid()).Options);

    static T With<T>(T controller, CtDbContext db, string ua = "Mozilla/5.0 (Linux; Android 14) Chrome/130.0 Mobile Safari/537.36") where T : ControllerBase
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.UserAgent = ua;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    /// <summary>The JSON the browser would get, so tests read fields by name.</summary>
    static JsonElement Body(IActionResult result)
    {
        var obj = result.Should().BeAssignableTo<ObjectResult>().Subject;
        return JsonSerializer.SerializeToElement(obj.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    static int Status(IActionResult r) => (r as ObjectResult)?.StatusCode ?? 200;

    static async Task<CtCaller> SignedIn(CtDbContext db, string name = "Ravi Kumar")
    {
        var person = new CtPerson { Name = name };
        var device = new CtDevice { Name = "Reception PC", SecretHash = CtSecurity.Hash("s"), LastPersonId = person.PersonId };
        var session = new CtSession { TokenHash = CtSecurity.Hash(Guid.NewGuid().ToString()), DeviceId = device.DeviceId, PersonId = person.PersonId, ExpiresAt = DateTime.UtcNow.AddDays(1) };
        db.AddRange(person, device, session);
        await db.SaveChangesAsync();
        return new CtCaller { Session = session, Device = device, Person = person };
    }

    static T As<T>(T controller, CtCaller caller) where T : ControllerBase
    {
        controller.HttpContext.Items[CtAuthAttribute.ItemKey] = caller;
        return controller;
    }

    [Fact]
    public async Task Login_WithTheDefaultPassword_RegistersANewDevice_ThenAsksWhoIsUsingIt()
    {
        using var db = NewDb();
        var auth = With(new CtAuthController(db), db);

        var res = await auth.Login(new("ADMIN@123 ", "123456", null), default);

        Status(res).Should().Be(200);
        var data = Body(res).GetProperty("data");
        data.GetProperty("isNewDevice").GetBoolean().Should().BeTrue();
        data.GetProperty("person").ValueKind.Should().Be(JsonValueKind.Null);
        data.GetProperty("deviceToken").GetString().Should().Contain(".");
        data.GetProperty("device").GetProperty("name").GetString().Should().Be("Chrome on Android");
        (await db.Settings.SingleAsync()).PasswordHash.Should().StartWith("$2"); // stored as a hash from now on
        (await db.Sessions.SingleAsync()).TokenHash.Should().NotBe(data.GetProperty("token").GetString());
    }

    [Fact]
    public async Task Login_WithAWrongPassword_IsRefused()
    {
        using var db = NewDb();
        var res = await With(new CtAuthController(db), db).Login(new("admin@123", "654321", null), default);
        Status(res).Should().Be(401);
        (await db.Sessions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task PickingAName_IsLoggedAsANewDevice_AndTheNextSignInRemembersThePerson()
    {
        using var db = NewDb();
        var first = Body(await With(new CtAuthController(db), db).Login(new("admin@123", "123456", null), default)).GetProperty("data");
        var deviceToken = first.GetProperty("deviceToken").GetString();

        // The filter would normally put the caller in place; do the same here.
        var session = await db.Sessions.SingleAsync();
        var device = await db.Devices.SingleAsync();
        var pick = As(With(new CtAuthController(db), db), new CtCaller { Session = session, Device = device });
        var picked = await pick.SetPerson(new(null, "  Imran   Ali ", "Imran’s phone"), default);
        Status(picked).Should().Be(200);

        var log = await db.Activity.SingleAsync();
        log.Action.Should().Be(CtActions.NewDevice);
        log.PersonName.Should().Be("Imran Ali");
        log.DeviceName.Should().Be("Imran’s phone");

        var again = Body(await With(new CtAuthController(db), db).Login(new("admin@123", "123456", deviceToken), default)).GetProperty("data");
        again.GetProperty("isNewDevice").GetBoolean().Should().BeFalse();
        again.GetProperty("person").GetProperty("name").GetString().Should().Be("Imran Ali");
        (await db.Activity.OrderBy(a => a.LogId).LastAsync()).Action.Should().Be(CtActions.SignIn);
    }

    [Fact]
    public async Task ABlockedDevice_CannotSignIn()
    {
        using var db = NewDb();
        var first = Body(await With(new CtAuthController(db), db).Login(new("admin@123", "123456", null), default)).GetProperty("data");
        (await db.Devices.SingleAsync()).IsBlocked = true;
        await db.SaveChangesAsync();

        var res = await With(new CtAuthController(db), db).Login(new("admin@123", "123456", first.GetProperty("deviceToken").GetString()), default);

        Status(res).Should().Be(403);
        Body(res).GetProperty("errorCode").GetString().Should().Be("CT_DEVICE_BLOCKED");
    }

    [Fact]
    public async Task EveryAddChangeAndDelete_IsLoggedUnderThePersonsName_AndADeleteCanBeUndone()
    {
        using var db = NewDb();
        var caller = await SignedIn(db, "Neha Singh");
        var c = As(With(new CtRevenueController(db), db), caller);
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

        var added = Body(await c.Create(new(null, day, "Sunita Devi", 38, "f", "CECT Abdomen", "Pain abdomen", "Dr A. Rahman", true, 6500, 0, 1200, "upi", null), default)).GetProperty("data");
        var id = added.GetProperty("id").GetGuid();
        added.GetProperty("gender").GetString().Should().Be("F");
        added.GetProperty("createdByName").GetString().Should().Be("Neha Singh");

        var row = await db.Revenue.SingleAsync();
        var changed = await c.Update(id, new(null, null, "Sunita Devi", 38, "F", "CECT Abdomen", "Pain abdomen", "Dr A. Rahman", true, 6500, 500, 1200, "UPI", null), default);
        Status(changed).Should().Be(200);
        row.LessAmount.Should().Be(500);
        row.UpdatedByName.Should().Be("Neha Singh");

        await c.Delete(id, default);
        (await db.Revenue.SingleAsync()).IsDeleted.Should().BeTrue();
        Body(await c.ForDay(day, false, default)).GetProperty("data").GetArrayLength().Should().Be(0);
        await c.Restore(id, default);

        var log = await db.Activity.OrderBy(a => a.LogId).ToListAsync();
        log.Select(a => a.Action).Should().Equal(CtActions.Add, CtActions.Edit, CtActions.Delete, CtActions.Restore);
        log.Should().OnlyContain(a => a.PersonName == "Neha Singh" && a.DeviceName == "Reception PC");
        log[1].ChangesJson.Should().Contain("\"Less\":{\"from\":\"₹0\",\"to\":\"₹500\"}");
        log[0].Summary.Should().Be("Patient · Sunita Devi · CECT Abdomen · ₹6,500");
    }

    [Fact]
    public async Task AnEditOfAnOlderCopy_IsRefusedWithTheLatestRow()
    {
        using var db = NewDb();
        var caller = await SignedIn(db);
        var c = As(With(new CtRevenueController(db), db), caller);
        var created = Body(await c.Create(new(null, null, "Anil", null, null, null, null, null, null, 2500, null, null, null, null), default)).GetProperty("data");
        var row = await db.Revenue.SingleAsync();
        row.RowVersion = new byte[] { 1, 2, 3 }; // someone else saved meanwhile
        await db.SaveChangesAsync();

        var res = await c.Update(created.GetProperty("id").GetGuid(),
            new(null, null, "Anil Paswan", null, null, null, null, null, null, 2500, null, null, null, "AAAA"), default);

        Status(res).Should().Be(409);
    }

    [Fact]
    public async Task AMonthlyCost_CanBePaidOncePerMonth_AndAChangeOfAmountKeepsEarlierMonths()
    {
        using var db = NewDb();
        var caller = await SignedIn(db);
        var c = As(With(new CtExpensesController(db), db), caller);

        var added = Body(await c.AddConstant(new("Rent", "Premises", 31000, 1, "2026-01"), default)).GetProperty("data");
        var id = added.GetProperty("id").GetGuid();

        Status(await c.Pay(id, new("2026-10", new DateOnly(2026, 10, 1), null, "BANK", null), default)).Should().Be(200);
        var twice = await c.Pay(id, new("2026-10", new DateOnly(2026, 10, 2), null, "BANK", null), default);
        Status(twice).Should().Be(409);

        Status(await c.UpdateConstant(id, new(null, null, 45000, null, "2026-11"), default)).Should().Be(200);
        var versions = await db.ConstantCosts.OrderBy(x => x.FromMonth).ToListAsync();
        versions.Should().HaveCount(2);
        versions[0].ToMonth.Should().Be(new DateOnly(2026, 10, 1));
        versions[1].MonthlyAmount.Should().Be(45000);
        versions.Select(v => v.SeriesId).Distinct().Should().ContainSingle();

        // Paying October again through the new version is still "already paid" (same cost).
        Status(await c.Pay(versions[0].ConstantCostId, new("2026-10", null, null, null, null), default)).Should().Be(409);
        CtMath.ConstantShare(versions, new DateOnly(2026, 10, 15)).Should().Be(1000);
        CtMath.ConstantShare(versions, new DateOnly(2026, 11, 15)).Should().Be(1500);

        var payment = await db.Expenses.SingleAsync();
        payment.CostType.Should().Be(CtCostType.Constant);
        payment.ForMonth.Should().Be(new DateOnly(2026, 10, 1));
        (await db.Activity.CountAsync(a => a.Action == CtActions.Pay)).Should().Be(1);
    }

    [Fact]
    public async Task ChangingThePassword_SignsOutEveryOtherDevice()
    {
        using var db = NewDb();
        var me = await SignedIn(db, "Imran Ali");
        var other = await SignedIn(db, "Ravi Kumar");
        var c = As(With(new CtAdminController(db), db), me);

        Status(await c.ChangePassword(new("wrong", "newpass1"), default)).Should().Be(400);
        Status(await c.ChangePassword(new("123456", "newpass1"), default)).Should().Be(200);

        (await db.Sessions.SingleAsync(s => s.SessionId == other.Session.SessionId)).RevokedAt.Should().NotBeNull();
        (await db.Sessions.SingleAsync(s => s.SessionId == me.Session.SessionId)).RevokedAt.Should().BeNull();
        var login = await With(new CtAuthController(db), db).Login(new("admin@123", "123456", null), default);
        Status(login).Should().Be(401);
    }
}
