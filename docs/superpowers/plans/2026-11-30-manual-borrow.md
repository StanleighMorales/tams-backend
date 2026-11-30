# Manual Borrow Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Staff can record a loan from the web (`POST /loans/manual`) when the counter kiosk, the room station, or both are down, with the creating staff member, a reason and an optional paper slip number stored on the loan.

**Architecture:** One new handler in `src/Tams.Api/Loans/ManualLoans.cs`, routed from `LoanEndpoints`. It reuses the kiosk's student checks, `LimitAsync`, `NextLoanNoAsync`, `LoanRules.Ledger`/`Audit` and the `Outbox`. Loans and sessions need foreign keys to `checkout_sessions` and `stations`, so each request writes one COMPLETED `MANUAL` session on the active counter kiosk station. New enum labels `MANUAL` on `loan_type` and `session_type`, and three new `loans` columns.

**Tech Stack:** .NET 10 minimal APIs, EF Core 10 + Npgsql (native PostgreSQL enums), xUnit integration tests on Testcontainers PostgreSQL (Docker must be running).

**Spec:** `docs/superpowers/specs/2026-11-30-manual-borrow-design.md`

**Deviation from the spec (decided while planning):** the spec proposed a built-in "Manual desk" station. A fake station would show up in station health, the dashboard strip and station-offline notices. Use the active counter kiosk station instead (oldest by `CreatedAt`); the loan really is made at the counter. Task 6 updates the spec line.

---

## File map

| File | Change |
|---|---|
| `src/Tams.Api/Data/Enums.cs` | `LoanType.Manual`, `SessionType.Manual` |
| `src/Tams.Api/Data/Entities/Transactions.cs` | `Loan.CreatedByUserId`, `ManualReason`, `ManualRef` |
| `src/Tams.Api/Data/Migrations/<ts>_ManualLoans.cs` | generated, plus two `ALTER TYPE ... ADD VALUE` lines |
| `src/Tams.Api/Loans/ManualLoans.cs` | new: request record and handler |
| `src/Tams.Api/Loans/LoanEndpoints.cs` | route, `type` filter message, three DTO fields |
| `src/Tams.Api/Kiosk/KioskEndpoints.cs` | refuse `type: MANUAL` at session start; `LoanCreated` made `internal` |
| `src/Tams.Api/Auth/PERMISSIONS.md` | add `POST /loans/manual` to the staff row |
| `tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs` | new |
| `docs/API-SAMPLES.md`, `docs/PRD-GAPS.md`, `docs/PRD-GAP-LOG.md`, `docs/FLOW.md`, spec | status and samples |

Test command used throughout (from the repo root):

```
dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"
```

---

### Task 1: Schema (enums, columns, migration)

**Files:**
- Modify: `src/Tams.Api/Data/Enums.cs:14,17`
- Modify: `src/Tams.Api/Data/Entities/Transactions.cs` (class `Loan`, after `Notes`)
- Create: `src/Tams.Api/Data/Migrations/<timestamp>_ManualLoans.cs` (generated)

- [ ] **Step 1: Add the enum labels**

In `src/Tams.Api/Data/Enums.cs` replace lines 14 and 17:

```csharp
public enum LoanType { Standard, Event, Manual }
```

```csharp
public enum SessionType { Checkout, Return, EventBatch, EventReturn, Enrollment, Manual }
```

- [ ] **Step 2: Add the loan columns**

In `src/Tams.Api/Data/Entities/Transactions.cs`, class `Loan`, after `public string? Notes { get; set; }`:

```csharp
    // E13 manual borrow: the staff member who recorded it, why the kiosk was bypassed, and the paper slip number if any.
    public Guid? CreatedByUserId { get; set; }
    [MaxLength(200)] public string? ManualReason { get; set; }
    [MaxLength(40)] public string? ManualRef { get; set; }
```

`WireForeignKeys` in `TamsDbContext.cs` turns `CreatedByUserId` into an FK to `users` by its `User` suffix; no DbContext change.

- [ ] **Step 3: Generate the migration**

```
dotnet tool restore
dotnet ef migrations add ManualLoans --project src/Tams.Api
```

Expected: `Done.` and a new `src/Tams.Api/Data/Migrations/<timestamp>_ManualLoans.cs` with `AddColumn` for `created_by_user_id`, `manual_reason`, `manual_ref`, an index and `fk_loans_created_by_user_id`.

- [ ] **Step 4: Add the enum labels by hand**

EF only records enum labels in the snapshot (see `20261116100000_VoidLoans.cs`). At the top of `Up` in the new migration add:

```csharp
            migrationBuilder.Sql("ALTER TYPE loan_type ADD VALUE IF NOT EXISTS 'MANUAL';");
            migrationBuilder.Sql("ALTER TYPE session_type ADD VALUE IF NOT EXISTS 'MANUAL';");
```

and above the class:

```csharp
    /// <summary>E13 manual borrow: MANUAL loan and session type, and who recorded the loan and why. EF only records enum
    /// labels in the model snapshot, so the labels are added to the native enums by hand.</summary>
```

Leave the generated `Down` as is and add the comment `// PostgreSQL cannot drop an enum label; the unused labels are harmless.`

- [ ] **Step 5: Refuse MANUAL at the kiosk**

In `src/Tams.Api/Kiosk/KioskEndpoints.cs:90` the start request parses any `SessionType`. Change:

```csharp
            if (!Support.TryParse<SessionType>(req.Type, out var t) || t == SessionType.Enrollment)
```

to:

```csharp
            if (!Support.TryParse<SessionType>(req.Type, out var t) || t is SessionType.Enrollment or SessionType.Manual)
```

- [ ] **Step 6: Build and run the existing suite**

```
dotnet build
dotnet test tests/Tams.Api.Tests
```

Expected: build succeeds, all existing tests pass (the fixture applies the new migration).

- [ ] **Step 7: Commit**

```
git add src/Tams.Api/Data src/Tams.Api/Kiosk/KioskEndpoints.cs
git commit -m "Add MANUAL loan and session type and the manual loan columns"
```

---

### Task 2: Happy path, room station up

**Files:**
- Create: `tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs`
- Create: `src/Tams.Api/Loans/ManualLoans.cs`
- Modify: `src/Tams.Api/Loans/LoanEndpoints.cs` (route, DTO)
- Modify: `src/Tams.Api/Kiosk/KioskEndpoints.cs:674` (`LoanCreated` to `internal`)

- [ ] **Step 1: Write the failing test**

`tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs`:

```csharp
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
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"`
Expected: FAIL, `POST /api/loans/manual: expected 201 but got 404` (or 405).

- [ ] **Step 3: Make `LoanCreated` reachable**

`src/Tams.Api/Kiosk/KioskEndpoints.cs:674`, change `static object LoanCreated(Loan loan, Asset asset) => new` to:

```csharp
    internal static object LoanCreated(Loan loan, Asset asset) => new
```

- [ ] **Step 4: Write the handler**

`src/Tams.Api/Loans/ManualLoans.cs`:

```csharp
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Tams.Api.Assets;
using Tams.Api.Common;
using Tams.Api.Data;
using Tams.Api.Data.Entities;
using Tams.Api.Facilities;
using Tams.Api.Http;
using Tams.Api.Kiosk;
using Tams.Api.Live;
using Tams.Api.Settings;
using static Tams.Api.Kiosk.KioskSessions;

namespace Tams.Api.Loans;

/// <param name="RoomStationDown">True when the destination room's station cannot verify the item: custody is not required.</param>
/// <param name="Reason">Why the kiosk was bypassed (required, up to 200 characters).</param>
/// <param name="PaperRef">Paper slip number, if one was filled in (up to 40 characters).</param>
public sealed record ManualLoanRequest(Guid? StudentId, Guid[]? AssetIds, Guid? DestinationRoomId, short? ClassLengthMinutes,
    bool RoomStationDown, string? Reason, string? PaperRef);

/// <summary>
/// E13: staff record a loan from the web when the counter kiosk, the room station, or both are down. Staff attestation and a
/// reason replace the fingerprint, photo and instructor approval. The student is liable; no instructor is set, so none is
/// frozen. The same student and item rules as the kiosk apply, with no override.
/// </summary>
public static class ManualLoans
{
    public static async Task<IResult> Create(ManualLoanRequest req, HttpContext http, TamsDbContext db, ISettings settings,
        IHubContext<LiveHub> hub, CancellationToken ct)
    {
        var reason = req.Reason?.Trim();
        var paperRef = string.IsNullOrWhiteSpace(req.PaperRef) ? null : req.PaperRef.Trim();
        var ids = req.AssetIds?.Distinct().ToList() ?? [];
        var errors = new Dictionary<string, string[]>();
        if (req.StudentId is null) errors["studentId"] = ["Required."];
        if (ids.Count == 0) errors["assetIds"] = ["Required: at least one item."];
        if (req.ClassLengthMinutes is not (>= 90 and <= 180)) errors["classLengthMinutes"] = ["Required: 90 to 180."];
        if (string.IsNullOrEmpty(reason) || reason.Length > 200) errors["reason"] = ["Required, up to 200 characters."];
        if (paperRef is { Length: > 40 }) errors["paperRef"] = ["Up to 40 characters."];
        var room = req.DestinationRoomId is not Guid rid ? null : await db.Rooms.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == rid && r.DeletedAt == null && r.Status == RecordStatus.Active && !r.IsStorage, ct);
        if (room is null) errors["destinationRoomId"] = ["Required: an active room that is not the counter."];
        if (errors.Count > 0) return Problems.Validation(errors);

        var student = await db.Students.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.StudentId, ct);
        if (student is null) return Problems.NotFound("STUDENT_NOT_FOUND", "Student not found.");
        var station = await db.Stations.AsNoTracking()
            .Where(s => s.Type == StationType.CounterKiosk && s.DeletedAt == null && s.Status == RecordStatus.Active)
            .OrderBy(s => s.CreatedAt).FirstOrDefaultAsync(ct);
        if (station is null) return Problems.Conflict("NO_COUNTER_STATION", "No active counter kiosk station is registered.");

        var now = DateTimeOffset.UtcNow;
        var actor = AssetAudit.ActorId(http.User)!.Value;
        var outbox = new Outbox();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The same student checks as the kiosk fingerprint step (F1 step 3, FR-1.9).
        var block = await settings.GetIntAsync(SettingKeys.MarksBeforeBlock, ct);
        var fail = student.Status != RecordStatus.Active ? "STUDENT_INACTIVE"
            : await db.NonComplianceMarks.CountAsync(m => m.StudentId == student.Id && m.Status == PenaltyStatus.Active, ct) >= block
                ? ErrorCodes.StudentBlocked
            : await db.ProfileHolds.AnyAsync(h => h.StudentId == student.Id && h.Status == PenaltyStatus.Active, ct) ? "STUDENT_ON_HOLD"
            : (await LimitAsync(db, settings, student.Id, ct)).Limit < ids.Count ? "LOAN_LIMIT_REACHED"
            : null;
        if (fail is not null) return Problems.Conflict(fail, $"The student cannot borrow: {fail}.");

        // The same item checks as the kiosk tap (F1 step 4), on locked rows so a kiosk tap cannot take the item meanwhile.
        var assets = await db.Assets.FromSqlInterpolated($"SELECT * FROM assets WHERE id = ANY({ids.ToArray()}) FOR UPDATE").ToListAsync(ct);
        foreach (var id in ids)
        {
            var asset = assets.FirstOrDefault(a => a.Id == id && a.DeletedAt == null);
            var borrowable = asset is not null && asset.Type == AssetType.Borrowable
                && await db.AssetCategories.AnyAsync(c => c.Id == asset.CategoryId && c.IsBorrowable, ct);
            var refusal = asset is null ? "ASSET_NOT_FOUND" : !borrowable ? "ASSET_NOT_BORROWABLE"
                : asset.Condition == AssetCondition.Damaged ? ErrorCodes.AssetDamaged
                : asset.Status != AssetStatus.InStorage ? ErrorCodes.AssetNotAvailable : null;
            if (refusal is not null)
                return Problems.Conflict(refusal, $"Item {asset?.AssetCode ?? id.ToString()} cannot be lent: {refusal}.",
                    new Dictionary<string, object?> { ["assetId"] = id });
        }

        var session = new CheckoutSession
        {
            Id = Guid.NewGuid(), StationId = station.Id, Type = SessionType.Manual, Status = SessionStatus.Completed,
            StudentId = student.Id, DestinationRoomId = room!.Id, ClassLengthMinutes = req.ClassLengthMinutes,
            CreatedAt = now, ExpiresAt = now, CompletedAt = now,
        };
        db.CheckoutSessions.Add(session);

        var transit = await settings.GetIntAsync(SettingKeys.TransitWindow, ct);
        var grace = (short)await settings.GetIntAsync(SettingKeys.Grace, ct);
        var minutes = req.ClassLengthMinutes!.Value;
        var loans = new List<(Loan Loan, Asset Asset, AssetStatus From)>();
        foreach (var asset in ids.Select(id => assets.First(a => a.Id == id)))
        {
            var loan = new Loan
            {
                Id = Guid.NewGuid(), LoanNo = await NextLoanNoAsync(db, now, ct), Type = LoanType.Manual, AssetId = asset.Id,
                StudentId = student.Id, SessionId = session.Id, CheckoutStationId = station.Id, DestinationRoomId = room.Id,
                Status = LoanStatus.Active,
                CustodyState = req.RoomStationDown ? CustodyState.NotRequired : CustodyState.AwaitingArrival,
                CheckedOutAt = now, TransitDeadlineAt = req.RoomStationDown ? null : now.AddMinutes(transit),
                ClassLengthMinutes = minutes, ClassEndsAt = now.AddMinutes(minutes), GraceMinutes = grace,
                DueAt = now.AddMinutes(minutes + grace), CreatedByUserId = actor, ManualReason = reason, ManualRef = paperRef,
            };
            db.Loans.Add(loan);
            var from = asset.Status;
            // ponytail: as for event loans without a venue station, an unverifiable item reads as verified in its room.
            asset.Status = req.RoomStationDown ? AssetStatus.InRoomVerified : AssetStatus.InTransit;
            asset.CurrentRoomId = req.RoomStationDown ? room.Id : null;
            asset.UpdatedAt = now;
            LoanRules.Ledger(db, LedgerEvent.Checkout, loan, now, station.Id, actor,
                new { sessionId = session.Id, manual = true, reason, paperRef, req.RoomStationDown, loan.DestinationRoomId, loan.DueAt });
            LoanRules.Audit(db, "MANUAL_LOAN_CREATED", "loan", loan.Id,
                new { loan.LoanNo, assetId = asset.Id, studentId = student.Id, reason, paperRef, req.RoomStationDown },
                actor, ip: http.Connection.RemoteIpAddress?.ToString());
            await db.SaveChangesAsync(ct); // saved per loan so the next loan number sees this one
            loans.Add((loan, asset, from));
        }
        await tx.CommitAsync(ct);

        foreach (var (loan, asset, from) in loans)
        {
            outbox.ForLoan(loan, "loan.created", KioskEndpoints.LoanCreated(loan, asset));
            outbox.ForLoan(loan, "asset.statusChanged", LoanRules.StatusChanged(asset.Id, from, asset.Status, asset.CurrentRoomId));
        }
        await LoanRules.OccupancyChangedAsync(db, outbox, room.Id, now, ct);
        await outbox.FlushAsync(hub);
        return Results.Json(new { items = await LoanEndpoints.DtosAsync(db, loans.Select(x => x.Loan).ToList(), ct) },
            statusCode: StatusCodes.Status201Created);
    }
}
```

Notes for the implementer:
- `Problems.Conflict(code, detail, extra)` exists (`src/Tams.Api/Http/Problems.cs:17`).
- If `FromSqlInterpolated` with `ANY({array})` fails to translate, lock one row at a time with `SELECT * FROM assets WHERE id = {id} FOR UPDATE` inside the `foreach`, as `ChangeRoom` does for loans.
- `ux_loans_open_asset` is the last guard against a double loan; the row lock makes hitting it unlikely, so no catch is added.

- [ ] **Step 5: Route it and add the DTO fields**

In `src/Tams.Api/Loans/LoanEndpoints.cs`:

After line 40 (`loans.MapPost("{id:guid}/void", ...)`):

```csharp
        loans.MapPost("manual", ManualLoans.Create).RequireRoles(Staff);
```

Line 78, the `type` filter message:

```csharp
            else errors["type"] = ["STANDARD, EVENT or MANUAL."];
```

Line 171, include the creator in the user lookup:

```csharp
        var userIds = loans.SelectMany(l => new[] { l.ApprovedByUserId, l.CoordinatorUserId, l.CreatedByUserId }).OfType<Guid>().Distinct().ToList();
```

In the DTO (after the `coordinator = ...` line, 190):

```csharp
            createdBy = l.CreatedByUserId is Guid cb && users.TryGetValue(cb, out var u3) ? u3 : null,
            l.ManualReason, l.ManualRef,
```

- [ ] **Step 6: Run the test to verify it passes**

Run: `dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"`
Expected: PASS (1 test).

- [ ] **Step 7: Commit**

```
git add src/Tams.Api/Loans src/Tams.Api/Kiosk/KioskEndpoints.cs tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs
git commit -m "Add POST /loans/manual for staff-recorded loans"
```

---

### Task 3: Room station down, several items, ledger and audit

**Files:**
- Modify: `tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs`

- [ ] **Step 1: Add the tests**

Append inside the class:

```csharp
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
```

**Decision baked in here:** `LimitAsync` returns `min(max_items_per_transaction, loans left under the cap)`. A manual request is not a kiosk transaction, so the handler must check only the loan cap. Step 2 will fail on that with `LOAN_LIMIT_REACHED`; Step 3 fixes it.

- [ ] **Step 2: Run to see the failure**

Run: `dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"`
Expected: the room-down test PASSES; the several-items test FAILS with `expected 201 but got 409 ... LOAN_LIMIT_REACHED`.

- [ ] **Step 3: Check only the loan cap**

In `src/Tams.Api/Loans/ManualLoans.cs` replace the `LimitAsync` line of the student check:

```csharp
            : (await LimitAsync(db, settings, student.Id, ct)).Limit < ids.Count ? "LOAN_LIMIT_REACHED"
```

with:

```csharp
            : await db.Loans.CountAsync(l => l.StudentId == student.Id
                && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue), ct) + ids.Count
                > await settings.GetIntAsync(SettingKeys.MaxActiveLoans, ct) ? "LOAN_LIMIT_REACHED" // FR-1.9
```

Keep `using static Tams.Api.Kiosk.KioskSessions;`: `NextLoanNoAsync` still needs it.

- [ ] **Step 4: Run to verify both pass**

Run: `dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"`
Expected: PASS (3 tests).

- [ ] **Step 5: Commit**

```
git add src/Tams.Api/Loans/ManualLoans.cs tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs
git commit -m "Cover manual loans with the room station down and several items"
```

---

### Task 4: Refusals and roles

**Files:**
- Modify: `tests/Tams.Api.Tests/Integration/ManualBorrowTests.cs`

These exercise rules already written in Task 2, so they should pass on the first run. If one fails, fix the handler, not the test.

- [ ] **Step 1: Add the tests**

```csharp
    [Fact]
    public async Task A_damaged_item_is_refused_and_nothing_is_lent()
    {
        var (rig, staff, _) = await Setup();
        await using var _ = await rig.Settings(maxItems: 1, maxActive: 3);
        var good = await rig.Asset();
        var damaged = await rig.Asset("DAMAGED");

        await staff.PostRawAsync("/api/loans/manual", Body(rig, [good.Id, damaged.Id])).Expect(409, "ASSET_DAMAGED");

        Assert.Equal("IN_STORAGE", await rig.AssetStatus(good.Id)); // all or nothing
    }

    [Fact]
    public async Task An_item_already_out_is_refused()
    {
        var (rig, staff, _) = await Setup();
        await using var _ = await rig.Settings(maxItems: 1, maxActive: 3);
        var item = await rig.Asset();
        await staff.PostRawAsync("/api/loans/manual", Body(rig, [item.Id])).Ok(201);

        await staff.PostRawAsync("/api/loans/manual", Body(rig, [item.Id])).Expect(409, "ASSET_NOT_AVAILABLE");
    }

    [Fact]
    public async Task A_student_over_the_loan_limit_is_refused()
    {
        var (rig, staff, _) = await Setup(); // default cap is 1 active loan
        var a = await rig.Asset();
        var b = await rig.Asset();

        await staff.PostRawAsync("/api/loans/manual", Body(rig, [a.Id, b.Id])).Expect(409, "LOAN_LIMIT_REACHED");
    }

    [Fact]
    public async Task A_reason_is_required()
    {
        var (rig, staff, _) = await Setup();
        var item = await rig.Asset();

        await staff.PostRawAsync("/api/loans/manual", Body(rig, [item.Id], reason: " ")).Expect(400, "reason");
    }

    [Fact]
    public async Task Custodians_and_instructors_cannot_record_a_manual_loan()
    {
        var (rig, _, _) = await Setup();
        var item = await rig.Asset();

        await (await api.As("CUSTODIAN")).PostRawAsync("/api/loans/manual", Body(rig, [item.Id])).Expect(403);
        await rig.Instructor.PostRawAsync("/api/loans/manual", Body(rig, [item.Id])).Expect(403);
    }
```

The hold case is not repeated here: it is the same `ProfileHolds` query the kiosk uses and `HoldTests` already shows how to plant a hold. Add it if review asks.

- [ ] **Step 2: Run**

Run: `dotnet test tests/Tams.Api.Tests --filter "FullyQualifiedName~ManualBorrowTests"`
Expected: PASS (8 tests).

- [ ] **Step 3: Run the whole suite**

Run: `dotnet test tests/Tams.Api.Tests`
Expected: all pass, including `EndpointAuthorizationCoverageTests` and `RoleMatrixTests`. If `RoleMatrixTests` lists every route, add `POST /loans/manual` as ADMIN and TECH_STAFF only, following the `void` row.

- [ ] **Step 4: Commit**

```
git add tests/Tams.Api.Tests
git commit -m "Test manual loan refusals and roles"
```

---

### Task 5: Permissions doc and API sample

**Files:**
- Modify: `src/Tams.Api/Auth/PERMISSIONS.md:37`
- Modify: `docs/API-SAMPLES.md`

- [ ] **Step 1: PERMISSIONS.md**

In line 37 add `` `POST /loans/manual` `` after `` `POST /loans/{id}/void` ``.

- [ ] **Step 2: API sample**

Read `docs/API-SAMPLES.md` and add a "Manual borrow (E13)" section in its existing style with:

Request:

```json
POST /api/loans/manual
{
  "studentId": "8d0c...",
  "assetIds": ["1f2e...", "3a4b..."],
  "destinationRoomId": "77aa...",
  "classLengthMinutes": 90,
  "roomStationDown": false,
  "reason": "Kiosk down",
  "paperRef": "SLIP-0042"
}
```

Response `201`: `{ "items": [ <loan>, ... ] }`, each loan in the usual list shape with `type: "MANUAL"`, `createdBy: { id, fullName }`, `manualReason`, `manualRef`, `approvedBy: null`. Refusals are `409` problems with the kiosk codes (`STUDENT_ON_HOLD`, `STUDENT_BLOCKED`, `STUDENT_INACTIVE`, `LOAN_LIMIT_REACHED`, `ASSET_DAMAGED`, `ASSET_NOT_AVAILABLE`, `ASSET_NOT_BORROWABLE`, `ASSET_NOT_FOUND` with `assetId`), plus `NO_COUNTER_STATION`. Returns use `POST /api/loans/{id}/return`. List manual loans with `GET /api/loans?type=MANUAL`.

- [ ] **Step 3: Commit**

```
git add src/Tams.Api/Auth/PERMISSIONS.md docs/API-SAMPLES.md
git commit -m "Document POST /loans/manual"
```

---

### Task 6: Gap docs and spec status

**Files:**
- Modify: `docs/PRD-GAPS.md` (E13 row), `docs/PRD-GAP-LOG.md` (Part 1c Status, Part 2 row 14), `docs/FLOW.md` (section 5 bullet), `docs/superpowers/specs/2026-11-30-manual-borrow-design.md` (Schema section)

- [ ] **Step 1: Update the status lines**

- `PRD-GAPS.md` E13 Status: `Built on feat/manual-borrow, not merged. PRD wording to add`. Put the real test count from Task 4 Step 3 in it.
- `PRD-GAP-LOG.md` Part 1c: `**Status.** built (feat/manual-borrow, not merged); PRD wording to add.` In the Action bullet replace "a built-in "Manual desk" station" with "the active counter kiosk station". Row 14: `built (E13), see Part 1c; PRD wording to add`.
- `FLOW.md` section 5: change "(decided 2026-11-30, not built yet, E13)" to "(built, E13)".
- Spec, Schema section: replace the "Manual desk" sentence with: "`SessionId` and `CheckoutStationId` are non-null foreign keys. Each request writes one COMPLETED `MANUAL` session on the active counter kiosk station (oldest), so no fake station shows in station health or offline notices."

- [ ] **Step 2: Commit**

```
git add docs
git commit -m "Mark manual borrow (E13) as built in the gap docs"
```

---

## Out of scope (from the spec)

Instructor approval, photo upload, bulk or offline-queue mode, hold/freeze override, dev seed scenario data for manual loans.
