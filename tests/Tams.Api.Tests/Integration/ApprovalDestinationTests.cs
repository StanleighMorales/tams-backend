namespace Tams.Api.Tests.Integration;

/// <summary>A loan can only be sent to a room with an active room station, so the item can be checked in there.</summary>
[Collection("api")]
public class ApprovalDestinationTests(ApiFixture api)
{
    [Fact]
    public async Task A_room_without_a_room_station_is_not_offered_and_cannot_be_chosen()
    {
        var rig = await KioskRig.Create(api);
        var noReader = await Seed.Room(rig.Admin);
        var asset = await rig.Asset();
        var s = KioskRig.SessionId(await rig.Start("CHECKOUT"));
        await rig.Fingerprint(s);
        await rig.Tap(s, asset.RfidTag);
        await rig.Photo(s);

        var options = (await rig.Instructor.GetAsync("/api/approvals/pending").Ok()).GetProperty("items")[0]
            .GetProperty("roomOptions").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(rig.DestinationRoomId, options);
        Assert.DoesNotContain(noReader, options);

        await rig.Instructor.PostRawAsync($"/api/approvals/{s}/approve", $$"""{"destinationRoomId":"{{noReader}}","classLengthMinutes":90}""")
            .Expect(400, "destinationRoomId");
        await rig.Approve(s); // still pending, so the right room works
    }
}
