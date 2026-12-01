namespace Tams.Api.Tests.Integration;

/// <summary>TAMS-119: damaged items are refused at the kiosk in both flows, and the kiosk always gets the item's name and condition.</summary>
[Collection("api")]
public class KioskConditionTests(ApiFixture api)
{
    [Fact]
    public async Task Checkout_refuses_a_damaged_item_with_its_own_code_and_lcd_text()
    {
        var rig = await KioskRig.Create(api);
        var damaged = await rig.Asset("DAMAGED");
        var start = await rig.Start();
        var id = KioskRig.SessionId(start);
        await rig.Fingerprint(id);

        var denied = await rig.Tap(id, damaged.RfidTag);

        Assert.Equal("FAILED", KioskRig.Status(denied));
        Assert.Equal("ASSET_DAMAGED", denied.GetProperty("failureCode").GetString());
        Assert.Equal(["Item damaged", "See lab staff", "", ""], KioskRig.Lcd(denied));
        Assert.Equal("DAMAGED", denied.GetProperty("item").GetProperty("condition").GetString());
        Assert.Equal(damaged.Code, denied.GetProperty("item").GetProperty("assetCode").GetString());
        Assert.Equal("IN_STORAGE", await rig.AssetStatus(damaged.Id)); // never held at the counter
    }

    [Fact]
    public async Task Checkout_of_a_good_item_shows_name_and_condition()
    {
        var rig = await KioskRig.Create(api);
        var good = await rig.Asset("FAIR");
        var id = KioskRig.SessionId(await rig.Start());
        await rig.Fingerprint(id);

        var view = await rig.Tap(id, good.RfidTag);

        Assert.Equal("PHOTO", view.GetProperty("nextStep").GetString());
        var item = view.GetProperty("item");
        Assert.Equal(good.Code, item.GetProperty("assetCode").GetString());
        Assert.Equal("FAIR", item.GetProperty("condition").GetString());
        Assert.EndsWith(" - FAIR", KioskRig.Lcd(view)[1]);
        Assert.All(KioskRig.Lcd(view), l => Assert.True(l.Length <= 20));
        // The polled view and the idle poll carry the same item.
        Assert.Equal("FAIR", (await rig.Poll(id)).GetProperty("item").GetProperty("condition").GetString());
    }

    [Fact]
    public async Task Event_batch_refuses_a_damaged_item_and_carries_on()
    {
        var rig = await KioskRig.Create(api);
        await rig.RunningEvent();
        var damaged = await rig.Asset("DAMAGED");
        var good = await rig.Asset();
        var start = await rig.Start();
        Assert.Equal("EVENT_BATCH", start.GetProperty("type").GetString());
        var id = KioskRig.SessionId(start);

        var refused = await rig.Tap(id, damaged.RfidTag);
        Assert.Equal("AWAITING_ASSET", KioskRig.Status(refused));
        Assert.Equal(["Item damaged", "See lab staff", "0 borrowed", "OK when done"], KioskRig.Lcd(refused));
        Assert.Equal("DAMAGED", refused.GetProperty("item").GetProperty("condition").GetString());
        Assert.Equal("IN_STORAGE", await rig.AssetStatus(damaged.Id));

        var lent = await rig.Tap(id, good.RfidTag);
        Assert.Equal("AWAITING_ASSET", KioskRig.Status(lent));
        Assert.Equal($"Borrowed {good.Code}", KioskRig.Lcd(lent)[0]);
        Assert.EndsWith(" - GOOD", KioskRig.Lcd(lent)[1]);
        Assert.Equal("1 borrowed", KioskRig.Lcd(lent)[2]);
        Assert.NotEqual("IN_STORAGE", await rig.AssetStatus(good.Id));
    }
}

/// <summary>GET /kiosk/sessions: the staff list the counter page and status board poll.</summary>
[Collection("api")]
public class ActiveKioskSessionTests(ApiFixture api)
{
    [Fact]
    public async Task Staff_see_an_open_session_with_its_station_and_instructor()
    {
        var rig = await KioskRig.Create(api);
        var id = KioskRig.SessionId(await rig.Start());

        var list = await (await api.As("CUSTODIAN")).GetAsync("/api/kiosk/sessions?active=true").Ok();
        var mine = list.EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == id);
        Assert.Equal("AWAITING_FINGERPRINT", mine.GetProperty("status").GetString());
        Assert.Equal(rig.StationCode, mine.GetProperty("station").GetProperty("stationCode").GetString());
        Assert.Equal(rig.InstructorId, mine.GetProperty("instructor").GetProperty("id").GetGuid());

        await rig.Kiosk(HttpMethod.Post, $"sessions/{id}/cancel");
        var after = await (await api.As("CUSTODIAN")).GetAsync("/api/kiosk/sessions").Ok();
        Assert.DoesNotContain(after.EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);

        await rig.Instructor.GetAsync("/api/kiosk/sessions").Expect(403);
        await api.NoAuth().GetAsync("/api/kiosk/sessions").Expect(401);
    }
}

/// <summary>The counter computer is a staff browser: it reads results, uploads the webcam photo, and reports a dead camera.</summary>
[Collection("api")]
public class CounterStaffKioskTests(ApiFixture api)
{
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 0xFF, 0xD9];

    async Task<(KioskRig Rig, Guid Id)> AtPhotoStep()
    {
        var rig = await KioskRig.Create(api);
        var item = await rig.Asset();
        var id = KioskRig.SessionId(await rig.Start());
        await rig.Fingerprint(id);
        await rig.Tap(id, item.RfidTag);
        return (rig, id);
    }

    [Fact]
    public async Task Staff_upload_the_photo_and_read_the_session_as_a_dto()
    {
        var (rig, id) = await AtPhotoStep();
        var custodian = await api.As("CUSTODIAN");

        await custodian.PostFileAsync($"/api/kiosk/sessions/{id}/photo", "shot.jpg", Jpeg, "image/jpeg", field: "photo").Expect(200);

        var dto = await custodian.GetAsync($"/api/kiosk/sessions/{id}").Ok();
        Assert.Equal(id, dto.GetProperty("id").GetGuid());
        Assert.Equal("AWAITING_APPROVAL", dto.GetProperty("status").GetString());
        Assert.Equal(rig.StationCode, dto.GetProperty("station").GetProperty("stationCode").GetString());
        Assert.Equal($"/api/approvals/{id}/photo", dto.GetProperty("photoUrl").GetString());

        await rig.Instructor.GetAsync($"/api/kiosk/sessions/{id}").Expect(403, "STATION_NOT_AUTHENTICATED");
        Assert.Equal("AWAITING_APPROVAL", KioskRig.Status(await rig.Poll(id))); // the kiosk still gets its own view
    }

    [Fact]
    public async Task Staff_fail_ends_the_borrow_with_photo_failed()
    {
        var (rig, id) = await AtPhotoStep();

        await rig.Instructor.PostRawAsync($"/api/kiosk/sessions/{id}/fail", """{"failureCode":"PHOTO_FAILED","reason":"x"}""").Expect(403);
        var custodian = await api.As("CUSTODIAN");
        await custodian.PostRawAsync($"/api/kiosk/sessions/{id}/fail", """{"failureCode":"PHOTO_FAILED","reason":"Camera error"}""").Expect(200);

        var dto = await custodian.GetAsync($"/api/kiosk/sessions/{id}").Ok();
        Assert.Equal("FAILED", dto.GetProperty("status").GetString());
        Assert.Equal("PHOTO_FAILED", dto.GetProperty("failureCode").GetString());
    }
}
