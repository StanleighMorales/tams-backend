using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Tams.Api.Assets;
using Tams.Api.Common;
using Tams.Api.Data;
using Tams.Api.Data.Entities;
using Tams.Api.Http;
using Tams.Api.Kiosk;
using Tams.Api.Live;
using Tams.Api.Settings;
using static Tams.Api.Kiosk.KioskSessions;

namespace Tams.Api.Loans;

/// <param name="RoomStationDown">True when the destination room's station cannot verify the item: custody is not required.</param>
/// <param name="Reason">Why the kiosk was bypassed (required, up to 200 characters).</param>
/// <param name="PaperRef">Paper slip number, if one was filled in (up to 40 characters).</param>
/// <param name="Photo">Optional photo proof (the slip, or the student with the item): base64 of a JPEG up to 2 MB. Stored like a
/// kiosk checkout photo, shared by every loan of the request.</param>
public sealed record ManualLoanRequest(Guid? StudentId, Guid[]? AssetIds, Guid? DestinationRoomId, short? ClassLengthMinutes,
    bool RoomStationDown, string? Reason, string? PaperRef, string? Photo = null);

/// <summary>
/// E13: staff record a loan from the web when the counter kiosk, the room station, or both are down. Staff attestation and a
/// reason replace the fingerprint, photo and instructor approval. The student is liable; no instructor is set, so none is
/// frozen. The same student and item rules as the kiosk apply, with no override.
/// </summary>
public static class ManualLoans
{
    const int MaxPhotoBytes = 2 * 1024 * 1024; // the kiosk photo limit

    public static async Task<IResult> Create(ManualLoanRequest req, HttpContext http, TamsDbContext db, ISettings settings,
        IConfiguration cfg, IHubContext<LiveHub> hub, CancellationToken ct)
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
        byte[]? photo = null;
        if (!string.IsNullOrWhiteSpace(req.Photo))
        {
            var buf = new byte[MaxPhotoBytes];
            if (Convert.TryFromBase64String(req.Photo, buf, out var n) && MediaStore.IsJpeg(buf[..n])) photo = buf[..n];
            else errors["photo"] = ["Optional: base64 of a JPEG up to 2 MB."];
        }
        var room = req.DestinationRoomId is not Guid rid ? null : await db.Rooms.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == rid && r.DeletedAt == null && r.Status == RecordStatus.Active && !r.IsStorage, ct);
        if (room is null) errors["destinationRoomId"] = ["Required: an active room that is not the counter."];
        if (errors.Count > 0) return Problems.Validation(errors);

        var student = await db.Students.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.StudentId, ct);
        if (student is null) return Problems.NotFound("STUDENT_NOT_FOUND", "Student not found.");
        // Loans and sessions need a station: the loan is made at the counter, so use the counter kiosk even while it is down.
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
            // Only the loan cap: max_items_per_transaction is a kiosk limit and this is not a kiosk transaction.
            : await db.Loans.CountAsync(l => l.StudentId == student.Id
                && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue), ct) + ids.Count
                > await settings.GetIntAsync(SettingKeys.MaxActiveLoans, ct) ? "LOAN_LIMIT_REACHED" // FR-1.9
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

        // Saved only once every check passed, so a refused request leaves no file behind.
        var media = photo is null ? null : await MediaStore.SaveAsync(db, cfg, MediaKind.CheckoutPhoto, "checkout", photo, "image/jpeg", "jpg", ct);
        var session = new CheckoutSession
        {
            Id = Guid.NewGuid(), StationId = station.Id, Type = SessionType.Manual, Status = SessionStatus.Completed,
            StudentId = student.Id, DestinationRoomId = room!.Id, ClassLengthMinutes = req.ClassLengthMinutes, PhotoFileId = media?.Id,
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
                StudentId = student.Id, SessionId = session.Id, CheckoutStationId = station.Id, DestinationRoomId = room.Id, PhotoFileId = media?.Id,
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
                new { loan.LoanNo, assetId = asset.Id, studentId = student.Id, reason, paperRef, req.RoomStationDown, photoFileId = media?.Id },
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
