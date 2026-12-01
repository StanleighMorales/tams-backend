using Tams.Api.Live;

namespace Tams.Api.Tests.Integration;

/// <summary>
/// The mobile app's My Loans screen listens on the instructor's own user:{id} group, so loan.created and asset.statusChanged
/// must reach that group as well as "staff" (PRD 6.4). Real checkout and room-scan flows, events read from the hub recorder.
/// </summary>
[Collection("api")]
public class InstructorLoanEventTests(ApiFixture api)
{
    [Fact]
    public async Task Checkout_tells_the_approving_instructor_and_staff_about_the_new_loan()
    {
        var rig = await KioskRig.Create(api);
        var asset = await rig.Asset();
        api.Hub.Clear();
        await rig.Checkout(asset.RfidTag);

        var id = asset.Id.ToString();
        foreach (var evt in new[] { "loan.created", "asset.statusChanged" })
        {
            var groups = api.Hub.GroupsReceiving(evt, id);
            Assert.Contains(LiveHub.StaffGroup, groups);
            Assert.Contains(LiveHub.UserGroup(rig.InstructorId), groups);
        }
    }

    [Fact]
    public async Task The_instructor_hears_an_approved_request_wait_for_confirm_then_complete()
    {
        var rig = await KioskRig.Create(api);
        var asset = await rig.Asset();
        api.Hub.Clear();
        await rig.Checkout(asset.RfidTag);

        var me = LiveHub.UserGroup(rig.InstructorId);
        Assert.Equal([me], api.Hub.GroupsReceiving("approval.statusChanged", "\"status\":\"AWAITING_CONFIRM\""));
        Assert.Equal([me], api.Hub.GroupsReceiving("approval.statusChanged", "\"status\":\"COMPLETED\""));
        Assert.Contains(me, api.Hub.GroupsReceiving("approval.statusChanged", asset.Id.ToString()));
    }

    [Fact]
    public async Task An_approved_request_is_listed_until_the_student_confirms()
    {
        var rig = await KioskRig.Create(api);
        var asset = await rig.Asset();
        var id = KioskRig.SessionId(await rig.Start("CHECKOUT"));
        await rig.Fingerprint(id);
        await rig.Tap(id, asset.RfidTag);
        await rig.Photo(id);
        await rig.Approve(id);

        var waiting = (await rig.Instructor.GetAsync("/api/approvals/awaiting-confirm").Ok()).GetProperty("items");
        Assert.Equal(id, waiting[0].GetProperty("sessionId").GetGuid());
        Assert.Equal("AWAITING_CONFIRM", waiting[0].GetProperty("status").GetString());
        // Another instructor does not see it.
        var other = await api.As("INSTRUCTOR");
        Assert.DoesNotContain((await other.GetAsync("/api/approvals/awaiting-confirm").Ok()).GetProperty("items").EnumerateArray(),
            x => x.GetProperty("sessionId").GetGuid() == id);

        Assert.Equal("COMPLETED", KioskRig.Status(await rig.Confirm(id)));
        Assert.Equal(0, (await rig.Instructor.GetAsync("/api/approvals/awaiting-confirm").Ok()).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_room_check_in_reaches_the_instructor_who_approved_the_loan_and_nobody_else()
    {
        var rig = await KioskRig.Create(api);
        var asset = await rig.Asset();
        await rig.Checkout(asset.RfidTag);
        var (_, reader) = await Seed.Station(rig.Admin, rig.DestinationRoomId, "ROOM_STATION");
        api.Hub.Clear();

        var scan = await api.NoAuth().PostRawAsync($"/api/stations/{reader}/scans", $$"""{"tagUid":"{{asset.RfidTag}}"}""").Ok();
        Assert.Equal("VERIFIED", scan.GetProperty("result").GetString());

        var groups = api.Hub.GroupsReceiving("asset.statusChanged", asset.Id.ToString());
        Assert.Contains(LiveHub.StaffGroup, groups);
        Assert.Contains(LiveHub.UserGroup(rig.InstructorId), groups);
        // Another instructor's group never hears about this loan.
        Assert.DoesNotContain(LiveHub.UserGroup(api.UserIds["INSTRUCTOR"]), groups);
    }
}
