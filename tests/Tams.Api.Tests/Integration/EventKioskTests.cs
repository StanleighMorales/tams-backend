using System.Text.Json;

namespace Tams.Api.Tests.Integration;

/// <summary>"Start borrowing" / "Start return" on an event: staff arm the idle kiosk, the coordinator's card opens the
/// batch for that event (even before it starts), and items are tapped one after another until OK.</summary>
[Collection("api")]
public class EventKioskTests(ApiFixture api)
{
    Task<JsonElement> Poll(string code) =>
        api.NoAuth().SendAsync(HttpMethod.Get, $"/api/kiosk/{code}/session", null, ("X-Station-Code", code)).Ok();

    Task<JsonElement> TapCard(string code, Guid request, string uid) =>
        api.NoAuth().SendAsync(HttpMethod.Post, $"/api/kiosk/{code}/card-enrollment/{request}/tap", $$"""{"cardUid":"{{uid}}"}""",
            ("X-Station-Code", code)).Ok();

    Task<JsonElement> Kiosk(string code, string path, string? body = null) =>
        api.NoAuth().SendAsync(HttpMethod.Post, $"/api/kiosk/sessions/{path}", body ?? "", ("X-Station-Code", code)).Ok();

    [Fact]
    public async Task Staff_arm_the_kiosk_and_the_coordinator_card_opens_a_continuous_batch_then_a_bulk_return()
    {
        var admin = await api.As("ADMIN");
        var (coordinator, _, _) = await Seed.User(admin, "INSTRUCTOR", coordinator: true);
        var card = Seed.Hex(4);
        await admin.PostRawAsync("/api/auth-cards", $$"""{"cardUid":"{{card}}","userId":"{{coordinator}}"}""").Ok(201);
        var (other, _, _) = await Seed.User(admin, "INSTRUCTOR", coordinator: true);
        var otherCard = Seed.Hex(4);
        await admin.PostRawAsync("/api/auth-cards", $$"""{"cardUid":"{{otherCard}}","userId":"{{other}}"}""").Ok(201);
        var room = await Seed.Room(admin, storage: true);
        var (_, station) = await Seed.Station(admin, room);
        var category = await Seed.Category(admin);
        var a1 = await Seed.BorrowableAsset(admin, category, room);
        var a2 = await Seed.BorrowableAsset(admin, category, room);

        // Starts in an hour: the card alone would open a normal checkout, the armed kiosk opens the batch.
        var now = DateTimeOffset.UtcNow;
        var evt = (await admin.PostRawAsync("/api/events", $$"""
            {"title":"Fair {{Seed.Tag()}}","venueText":"Gym","startsAt":"{{now.AddHours(1):O}}","endsAt":"{{now.AddHours(4):O}}","coordinatorUserId":"{{coordinator}}"}
            """).Ok(201)).Id();

        var staff = await api.As("CUSTODIAN");
        var request = await staff.PostRawAsync($"/api/events/{evt}/kiosk", """{"type":"EVENT_BATCH"}""").Ok(201);
        Assert.Equal("WAITING", request.GetProperty("status").GetString());
        Assert.Equal("Event borrowing", (await Poll(station)).GetProperty("lcdLines")[0].GetString());

        // Someone else's card is refused and the request keeps waiting.
        var wrong = await TapCard(station, request.Id(), otherCard);
        Assert.Equal("NOT_EVENT_COORDINATOR", wrong.GetProperty("failureCode").GetString());
        Assert.Equal("WAITING", (await staff.GetAsync($"/api/events/kiosk/{request.Id()}").Ok()).GetProperty("status").GetString());

        var opened = await TapCard(station, request.Id(), card);
        Assert.Equal("EVENT_BATCH", opened.GetProperty("type").GetString());
        Assert.Equal("AWAITING_ASSET", opened.GetProperty("status").GetString());
        var sid = opened.GetProperty("sessionId").GetGuid();
        var done = await staff.GetAsync($"/api/events/kiosk/{request.Id()}").Ok();
        Assert.Equal("COMPLETED", done.GetProperty("status").GetString());
        Assert.Equal(sid, done.GetProperty("sessionId").GetGuid());

        foreach (var tag in new[] { a1.RfidTag, a2.RfidTag })
            Assert.Equal("AWAITING_ASSET", (await Kiosk(station, $"{sid}/asset", $$"""{"tagUid":"{{tag}}"}""")).GetProperty("status").GetString());
        var closed = await Kiosk(station, $"{sid}/confirm");
        Assert.Equal("COMPLETED", closed.GetProperty("status").GetString());
        Assert.Equal("2 items borrowed", closed.GetProperty("lcdLines")[1].GetString());

        var detail = await admin.GetAsync($"/api/events/{evt}").Ok();
        Assert.Equal(2, detail.GetProperty("loanCounts").GetProperty("open").GetInt32());

        // Bulk return the same way.
        var back = await staff.PostRawAsync($"/api/events/{evt}/kiosk", """{"type":"EVENT_RETURN"}""").Ok(201);
        Assert.Equal("Event return", (await Poll(station)).GetProperty("lcdLines")[0].GetString());
        var ret = await TapCard(station, back.Id(), card);
        Assert.Equal("EVENT_RETURN", ret.GetProperty("type").GetString());
        var rid = ret.GetProperty("sessionId").GetGuid();
        foreach (var tag in new[] { a1.RfidTag, a2.RfidTag })
            await Kiosk(station, $"{rid}/asset", $$"""{"tagUid":"{{tag}}"}""");
        Assert.Equal("2 returned", (await Kiosk(station, $"{rid}/confirm")).GetProperty("lcdLines")[1].GetString());
        Assert.Equal(0, (await admin.GetAsync($"/api/events/{evt}").Ok()).GetProperty("loanCounts").GetProperty("open").GetInt32());

        // Nothing left to return: the button is refused up front.
        await staff.PostRawAsync($"/api/events/{evt}/kiosk", """{"type":"EVENT_RETURN"}""").Expect(409, "NO_OPEN_EVENT_LOANS");
    }

    [Fact]
    public async Task A_finished_event_cannot_be_armed_for_borrowing()
    {
        var admin = await api.As("ADMIN");
        var e = await EventScenario.Create(api, loans: 0);
        await admin.PostRawAsync($"/api/events/{e.EventId}/close", "").Ok();
        await admin.PostRawAsync($"/api/events/{e.EventId}/kiosk", """{"type":"EVENT_BATCH"}""").Expect(409, "EVENT_FINISHED");
        await admin.PostRawAsync($"/api/events/{e.EventId}/kiosk", """{"type":"CHECKOUT"}""").Expect(400);
        await (await api.As("INSTRUCTOR")).PostRawAsync($"/api/events/{e.EventId}/kiosk", "{}").Expect(403);
    }
}
