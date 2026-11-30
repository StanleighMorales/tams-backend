using System.Text.Json;

namespace Tams.Api.Tests.Integration;

/// <summary>E13: staff record a loan from the web when the kiosk or the room station is down.</summary>
[Collection("api")]
public class ManualBorrowTests(ApiFixture api)
{
    /// <summary>The kiosk rig gives a counter station, rooms, a category and a student; the staff user is a fresh TECH_STAFF.</summary>
    async Task<(KioskRig Rig, ApiClient Staff, Guid StaffId)> Setup()
    {
        var rig = await KioskRig.Create(api);
        var (staffId, email, password) = await Seed.User(rig.Admin, "TECH_STAFF");
        var login = await api.NoAuth().PostRawAsync("/api/auth/login", $$"""{"email":"{{email}}","password":"{{password}}"}""").Ok();
        return (rig, api.WithToken(login.GetProperty("accessToken").GetString()!), staffId);
    }

    static string Body(KioskRig rig, IEnumerable<Guid> assets, bool roomDown = false, string reason = "Kiosk down", string? paperRef = null) =>
        JsonSerializer.Serialize(new
        {
            studentId = rig.StudentId, assetIds = assets, destinationRoomId = rig.DestinationRoomId, classLengthMinutes = 90,
            roomStationDown = roomDown, reason, paperRef,
        });

    [Fact]
    public async Task Staff_record_a_manual_loan_that_still_needs_the_room_tap()
    {
        var (rig, staff, staffId) = await Setup();
        var item = await rig.Asset();

        var body = await staff.PostRawAsync("/api/loans/manual", Body(rig, [item.Id], paperRef: "SLIP-7")).Ok(201);

        var loan = body.GetProperty("items")[0];
        Assert.Equal("MANUAL", loan.GetProperty("type").GetString());
        Assert.Equal("ACTIVE", loan.GetProperty("status").GetString());
        Assert.Equal("AWAITING_ARRIVAL", loan.GetProperty("custodyState").GetString());
        Assert.NotEqual(JsonValueKind.Null, loan.GetProperty("transitDeadlineAt").ValueKind);
        Assert.Equal(staffId, loan.GetProperty("createdBy").Id());
        Assert.Equal("Kiosk down", loan.GetProperty("manualReason").GetString());
        Assert.Equal("SLIP-7", loan.GetProperty("manualRef").GetString());
        Assert.Equal(JsonValueKind.Null, loan.GetProperty("approvedBy").ValueKind);
        Assert.Equal(rig.StudentId, loan.GetProperty("student").Id());
        Assert.Equal("IN_TRANSIT", await rig.AssetStatus(item.Id));
    }

    [Fact]
    public async Task With_the_room_station_down_the_loan_skips_the_room_tap()
    {
        var (rig, staff, _) = await Setup();
        var item = await rig.Asset();

        var loan = (await staff.PostRawAsync("/api/loans/manual", Body(rig, [item.Id], roomDown: true, reason: "Both down")).Ok(201))
            .GetProperty("items")[0];

        Assert.Equal("NOT_REQUIRED", loan.GetProperty("custodyState").GetString());
        Assert.Equal(JsonValueKind.Null, loan.GetProperty("transitDeadlineAt").ValueKind);
        Assert.Equal("IN_ROOM_VERIFIED", await rig.AssetStatus(item.Id));
    }

    [Fact]
    public async Task Several_items_make_one_loan_each_with_ledger_and_audit_naming_the_staff_member()
    {
        var (rig, staff, staffId) = await Setup();
        await using var _ = await rig.Settings(maxItems: 1, maxActive: 3); // the per-transaction setting is a kiosk limit; the loan cap binds
        var a = await rig.Asset();
        var b = await rig.Asset();

        var items = (await staff.PostRawAsync("/api/loans/manual", Body(rig, [a.Id, b.Id])).Ok(201)).GetProperty("items");

        Assert.Equal(2, items.GetArrayLength());
        var loanId = items[0].Id();
        var detail = await rig.Admin.GetAsync($"/api/loans/{loanId}").Ok();
        var checkout = detail.GetProperty("ledger").EnumerateArray().Single(x => x.GetProperty("event").GetString() == "CHECKOUT");
        Assert.Equal(staffId, checkout.GetProperty("actorUserId").GetGuid());
        Assert.True(checkout.GetProperty("details").GetProperty("manual").GetBoolean());
        var audit = await rig.Admin.GetAsync($"/api/audit-log?entityType=loan&entityId={loanId}").Ok();
        var row = audit.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("action").GetString() == "MANUAL_LOAN_CREATED");
        Assert.Equal(staffId, row.GetProperty("actorUserId").GetGuid());
        var listed = await rig.Admin.GetAsync($"/api/loans?type=MANUAL&studentId={rig.StudentId}").Ok();
        Assert.Equal(2, listed.GetProperty("total").GetInt32());
    }
}
