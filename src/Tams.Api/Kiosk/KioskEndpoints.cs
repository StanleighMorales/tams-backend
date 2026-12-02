using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tams.Api.Auth;
using Tams.Api.Common;
using Tams.Api.Data;
using Tams.Api.Data.Entities;
using Tams.Api.Enrollment;
using Tams.Api.Facilities;
using Tams.Api.Http;
using Tams.Api.Live;
using Tams.Api.Push;
using Tams.Api.Loans;
using Tams.Api.Settings;
using static Tams.Api.Enrollment.EnrollmentSessions;
using static Tams.Api.Kiosk.KioskSessions;

namespace Tams.Api.Kiosk;

/// <param name="CardUid">Instructor or coordinator card. Not needed for RETURN.</param>
/// <param name="Type">Optional: CHECKOUT, RETURN, EVENT_BATCH or EVENT_RETURN. Without it a card opens
/// CHECKOUT, or EVENT_BATCH when its owner coordinates an event running now (FR-5.2).</param>
public sealed record StartKioskSessionRequest(string? CardUid, string? Type);

/// <param name="Template">Legacy (RAW_V1): base64 of the sensor template. Never echoed back or logged.</param>
/// <param name="Image">TAMS-128: base64 of the raw 8-bit grayscale sensor image (Width x Height bytes), processed in
/// memory and never stored or logged. Send this or Template.</param>
public sealed record KioskFingerprintRequest(string? Template, string? SensorModel, short? QualityScore,
    string? Image = null, int? Width = null, int? Height = null);

public sealed record KioskAssetRequest(string? TagUid);

/// <summary>
/// PRD 6.2 kiosk protocol. No user credentials: every call carries X-Station-Code (StationAuth) and works
/// through a session id. A denial is a FAILED session with a failure_code and LCD text (FR-1.6), so the
/// kiosk always gets the same shape back; problem responses mean a protocol error (bad input, wrong state).
/// ENROLLMENT sessions answer on the same /kiosk/sessions/{id}/... paths (and still on /kiosk/enrollment/...).
/// </summary>
public static class KioskEndpoints
{
    const long MaxPhotoBytes = 2 * 1024 * 1024;
    const int MaxTemplateBytes = 4096;

    public static IEndpointRouteBuilder MapKioskEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/kiosk").WithTags("Kiosk").AllowAnonymous();
        g.MapGet("/{stationCode}/session", Current);
        g.MapPost("/{stationCode}/sessions", Start);
        g.MapGet("/sessions/{id:guid}", Get);
        g.MapPost("/sessions/{id:guid}/fingerprint", Fingerprint);
        g.MapPost("/sessions/{id:guid}/asset", AssetTap);
        g.MapPost("/sessions/{id:guid}/photo", Photo).Accepts<IFormFile>("multipart/form-data");
        // The web app's "camera failed": the same as a photo POST with no file (PHOTO_FAILED); its body is not read.
        g.MapPost("/sessions/{id:guid}/fail", Photo);
        g.MapPost("/sessions/{id:guid}/confirm", Confirm);
        g.MapPost("/sessions/{id:guid}/cancel", Cancel);
        // Staff side, outside the anonymous group: the counter page and the status board.
        app.MapGet("/kiosk/sessions", Active).WithTags("Kiosk").RequireRoles(Roles.Admin, Roles.TechStaff, Roles.Custodian);
        return app;
    }

    /// <summary>Every open kiosk session (not ENROLLMENT, which has its own staff route), oldest first.
    /// The web app polls this; ?active=true is accepted and is the only mode.</summary>
    static async Task<IResult> Active(TamsDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(await StaffViewsAsync(db,
            db.CheckoutSessions.Where(IsOpenExpr).Where(s => s.Type != SessionType.Enrollment && s.ExpiresAt > now), ct));
    }

    /// <summary>The web app's CheckoutSessionDto: GET /kiosk/sessions, and GET /kiosk/sessions/{id} called by staff.</summary>
    static async Task<List<object>> StaffViewsAsync(TamsDbContext db, IQueryable<CheckoutSession> sessions, CancellationToken ct)
    {
        var rows = await (
            from s in sessions.AsNoTracking()
            join st in db.Stations.AsNoTracking() on s.StationId equals st.Id
            join i in db.Users.AsNoTracking() on s.InstructorUserId equals i.Id into ii
            from i in ii.DefaultIfEmpty()
            join p in db.Students.AsNoTracking() on s.StudentId equals p.Id into pp
            from p in pp.DefaultIfEmpty()
            join a in db.Assets.AsNoTracking() on s.AssetId equals a.Id into aa
            from a in aa.DefaultIfEmpty()
            join r in db.Rooms.AsNoTracking() on s.DestinationRoomId equals r.Id into rr
            from r in rr.DefaultIfEmpty()
            orderby s.CreatedAt
            select new
            {
                s, st.StationCode, i, p, a, r,
                // A multi-item checkout makes several loans; the first stands for the session.
                loanId = db.Loans.Where(l => l.SessionId == s.Id).OrderBy(l => l.CheckedOutAt).Select(l => (Guid?)l.Id).FirstOrDefault(),
            }).ToListAsync(ct);

        return rows.Select(x => (object)new
        {
            id = x.s.Id, type = Support.Label(x.s.Type), status = Support.Label(x.s.Status),
            station = new { id = x.s.StationId, stationCode = x.StationCode },
            instructor = x.i is null ? null : new { x.i.Id, fullName = x.i.FirstName + " " + x.i.LastName },
            student = x.p is null ? null : new { x.p.Id, fullName = x.p.FirstName + " " + x.p.LastName },
            asset = x.a is null ? null : new { x.a.Id, x.a.AssetCode, x.a.Name },
            photoUrl = x.s.PhotoFileId is null ? null : $"/api/approvals/{x.s.Id}/photo",
            destinationRoom = x.r is null ? null : new { x.r.Id, x.r.Code, x.r.Name },
            x.s.ClassLengthMinutes, x.s.FingerprintAttempts, lcdLines = LcdJson.Read(x.s), x.s.FailureCode,
            x.loanId, x.s.EventId, x.s.CreatedAt, x.s.ExpiresAt, x.s.CompletedAt,
        }).ToList();
    }

    /// <summary>The counter computer is a browser signed in as staff, not the kiosk: it reads a session's result
    /// and uploads the webcam photo. A request carrying X-Station-Code is always treated as the kiosk.</summary>
    static bool IsCounterStaff(HttpContext http) =>
        !http.Request.Headers.ContainsKey(StationAuth.StationCodeHeader)
        && (http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.TechStaff) || http.User.IsInRole(Roles.Custodian));

    // ---------------------------------------------------------------- station-scoped

    /// <summary>The open session on this kiosk, if any. The idle kiosk (or the counter computer's camera
    /// screen) polls this to pick up a staff-started enrollment.</summary>
    static async Task<IResult> Current(string stationCode, HttpContext http, TamsDbContext db, ISettings settings, CardEnrollmentDesk cardDesk, CancellationToken ct)
    {
        var station = await StationAsync(db, stationCode, ct);
        if (station is null || !StationAuth.IsStationAuthenticated(http, station)) return NotAuthenticated();
        var now = DateTimeOffset.UtcNow;
        var poll = await settings.GetIntAsync(SettingKeys.PollInterval, ct);
        var s = await db.CheckoutSessions.AsNoTracking().Where(IsOpenExpr)
            .Where(x => x.StationId == station.Id && x.ExpiresAt > now)
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        // An open session always comes first; otherwise a waiting "Add card" request switches the kiosk to card enrollment mode.
        var cardEnrollment = s is null ? cardDesk.Waiting() : null;
        return Results.Ok(new
        {
            session = s is null ? null : View(s, now, poll, await ItemAsync(db, s, ct), await ItemsAsync(db, s, ct)),
            cardEnrollment,
            lcdLines = s is not null ? LcdJson.Read(s) : cardEnrollment is not null ? CardEnrollmentEndpoints.PromptLines(cardEnrollment) : IdleLines,
            pollIntervalSeconds = poll,
        });
    }

    static async Task<IResult> Start(string stationCode, StartKioskSessionRequest req, HttpContext http, TamsDbContext db,
        ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        var station = await StationAsync(db, stationCode, ct);
        if (station is null || !StationAuth.IsStationAuthenticated(http, station)) return NotAuthenticated();

        SessionType? requested = null;
        if (req.Type is not null)
        {
            if (!Support.TryParse<SessionType>(req.Type, out var t) || t is SessionType.Enrollment or SessionType.Manual)
                return Invalid("type", "Must be CHECKOUT, RETURN, EVENT_BATCH or EVENT_RETURN.");
            requested = t;
        }
        var uid = "";
        if (requested != SessionType.Return && !RfidUid.TryNormalize(req.CardUid, out uid))
            return Invalid("cardUid", "Required: the card UID in hex.");
        return (await StartAsync(station, uid, requested, null, db, settings, hub, ct)).Result;
    }

    /// <summary>Opens a session on an authenticated station. With eventId (staff pressed "Start borrowing" or "Start return"
    /// on that event) the event is fixed: it must be this coordinator's, and a batch may open before the event starts.</summary>
    internal static async Task<(CheckoutSession? Session, IResult Result)> StartAsync(Station station, string uid, SessionType? requested,
        Guid? eventId, TamsDbContext db, ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        await EnrollmentSessions.ExpireStaleAsync(db, ct); // an expired enrollment must not keep the station busy
        var now = DateTimeOffset.UtcNow;
        var outbox = new Outbox();
        var idle = TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // A new tap means the kiosk abandoned what it had open; a staff-started enrollment owns the kiosk.
        var openIds = await db.CheckoutSessions.Where(IsOpenExpr).Where(s => s.StationId == station.Id).Select(s => s.Id).ToListAsync(ct);
        foreach (var openId in openIds)
        {
            var open = await LockAsync(db, openId, ct);
            if (open is null || !IsOpen(open.Status)) continue;
            if (open.Type == SessionType.Enrollment)
                return (null, Problems.Conflict("STATION_BUSY", "An enrollment session is open on this kiosk."));
            await EndAsync(db, open, SessionStatus.Cancelled, "SUPERSEDED", ["Cancelled", "", "", ""], outbox, now, ct);
        }
        await db.SaveChangesAsync(ct); // close them before the insert: one open session per station is a unique index

        var session = new CheckoutSession
        {
            Id = Guid.NewGuid(), StationId = station.Id, Type = requested ?? SessionType.Checkout, CreatedAt = now, ExpiresAt = now + idle,
        };
        string[] lcd = [];
        string? fail = null;
        if (session.Type == SessionType.Return)
        {
            session.Status = SessionStatus.AwaitingFingerprint;
            lcd = ["Return an item", "Place finger on", "sensor", ""];
        }
        else
        {
            // A revoked UID can be issued again, so one UID may have several rows: the active one wins, else the newest.
            var card = await db.AuthCards.AsNoTracking().Where(c => c.CardUid == uid)
                .OrderBy(c => c.Status == CardStatus.Active ? 0 : 1).ThenByDescending(c => c.IssuedAt).FirstOrDefaultAsync(ct);
            var user = card is null ? null : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == card.UserId, ct);
            session.AuthCardId = card?.Id;
            session.InstructorUserId = user?.Id;
            fail = card is null ? "CARD_UNKNOWN"
                : card.Status != CardStatus.Active ? "CARD_INACTIVE"
                : user is null || user.DeletedAt != null || user.Status != RecordStatus.Active ? "INSTRUCTOR_INACTIVE"
                : null;

            if (fail is null)
            {
                var running = user!.IsEventCoordinator ? await RunningEventAsync(db, user.Id, now, ct) : null;
                session.Type = requested ?? (running is not null ? SessionType.EventBatch : SessionType.Checkout);
                if (session.Type == SessionType.Checkout)
                {
                    // FR-2.3 / step 2 of F1: a frozen instructor's card is refused at the tap.
                    if (await LoanRules.IsFrozenAsync(db, user.Id, ct)) fail = ErrorCodes.InstructorFrozen;
                    else
                    {
                        session.Status = SessionStatus.AwaitingFingerprint;
                        lcd = [Instr(user), "Place finger on", "sensor", ""];
                    }
                }
                else
                {
                    var batch = session.Type == SessionType.EventBatch;
                    var evt = !user.IsEventCoordinator ? null
                        : eventId is Guid forced ? await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == forced && e.CoordinatorUserId == user.Id
                            && (batch ? (e.Status == EventStatus.Scheduled || e.Status == EventStatus.Active) && e.EndsAt > now
                                : db.Loans.Any(l => l.EventId == e.Id
                                    && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue || l.Status == LoanStatus.Missing))), ct)
                        : batch ? running
                        : await db.Events.AsNoTracking()
                            .Where(e => e.CoordinatorUserId == user.Id && db.Loans.Any(l => l.EventId == e.Id
                                && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue || l.Status == LoanStatus.Missing)))
                            .OrderByDescending(e => e.EndsAt).FirstOrDefaultAsync(ct);
                    if (evt is null) fail = session.Type == SessionType.EventBatch ? "NO_ACTIVE_EVENT" : "NO_EVENT_LOANS";
                    // An overdue or missing event loan freezes the coordinator: no new batch until staff lift it. Returns stay open.
                    else if (session.Type == SessionType.EventBatch && await LoanRules.IsFrozenAsync(db, user.Id, ct)) fail = ErrorCodes.InstructorFrozen;
                    else
                    {
                        session.EventId = evt.Id;
                        session.Status = SessionStatus.AwaitingAsset;
                        lcd = session.Type == SessionType.EventBatch
                            ? [evt.Title, "Tap items to lend", "0 borrowed", "OK when done"]
                            : [evt.Title, "Tap items to return", "0 returned", "OK when done"];
                    }
                }
            }
        }

        if (fail is not null)
        {
            session.Status = SessionStatus.Failed;
            session.FailureCode = fail;
            session.CompletedAt = now;
            lcd = Denied(session, fail);
        }
        session.LcdLines = LcdJson.Write(lcd);
        db.CheckoutSessions.Add(session);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (Support.IsUniqueViolation(ex))
        {
            return (null, Problems.Conflict("STATION_BUSY", "The kiosk already has an open session."));
        }
        await outbox.FlushAsync(hub);
        return (session, Results.Ok(View(session, now, await settings.GetIntAsync(SettingKeys.PollInterval, ct))));
    }

    static Task<Event?> RunningEventAsync(TamsDbContext db, Guid coordinatorId, DateTimeOffset now, CancellationToken ct) =>
        db.Events.AsNoTracking()
            .Where(e => e.CoordinatorUserId == coordinatorId && (e.Status == EventStatus.Scheduled || e.Status == EventStatus.Active)
                && e.StartsAt <= now && e.EndsAt > now)
            .OrderBy(e => e.EndsAt).FirstOrDefaultAsync(ct);

    // ---------------------------------------------------------------- session-scoped

    static async Task<IResult> Get(Guid id, HttpContext http, TamsDbContext db, ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        if (await TypeOfAsync(db, id, ct) == SessionType.Enrollment) return await EnrollmentEndpoints.KioskGet(id, http, db, ct);
        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, _, deny, _) = await OpenAsync(db, http, id, outbox, now, ct, staffOk: true);
        if (deny is not null || !IsCounterStaff(http)) return deny ?? await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);
        await db.SaveChangesAsync(ct); // an expiry found on the way still lands
        await tx.CommitAsync(ct);
        await outbox.FlushAsync(hub);
        return Results.Ok((await StaffViewsAsync(db, db.CheckoutSessions.Where(x => x.Id == id), ct))[0]);
    }

    static async Task<IResult> Fingerprint(Guid id, KioskFingerprintRequest req, HttpContext http, TamsDbContext db,
        ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        if (await TypeOfAsync(db, id, ct) == SessionType.Enrollment)
            return await EnrollmentEndpoints.KioskSubmit(id, new SubmitFingerprintRequest(req.Template, req.SensorModel, req.QualityScore, req.Image, req.Width, req.Height),
                http, db, settings, ct);

        byte[] probe = [];
        SourceAFIS.FingerprintTemplate? probeTemplate = null;
        if (req.Image is not null)
        {
            if (req.Template is not null) return Invalid("template", "Send either image or template, not both.");
            probeTemplate = SourceAfisMatcher.TryExtract(req.Image, req.Width, req.Height, out var imageError);
            if (probeTemplate is null) return Invalid("image", imageError!);
        }
        else
        {
            var buf = new byte[MaxTemplateBytes];
            if (string.IsNullOrWhiteSpace(req.Template) || !Convert.TryFromBase64String(req.Template, buf, out var n) || n == 0)
                return Invalid("image", $"Required: base64 of the raw sensor image with width and height (or, legacy, template of 1 to {MaxTemplateBytes} bytes).");
            probe = buf[..n];
        }

        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, _, deny, expired) = await OpenAsync(db, http, id, outbox, now, ct);
        if (deny is not null) return deny;
        if (expired) return await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);
        if (s!.Status != SessionStatus.AwaitingFingerprint) return InvalidState(s.Status, "submit a fingerprint");

        var idle = TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));
        var studentId = probeTemplate is null
            ? await MatchAsync(db, http.RequestServices, probe, ct)
            : await MatchAsync(db, http.RequestServices, probeTemplate, ct);
        if (studentId is null)
        {
            s.FingerprintAttempts++;
            if (s.FingerprintAttempts >= 3) // F1 step 3: denied after 3 failed matches
                await EndAsync(db, s, SessionStatus.Failed, "FINGERPRINT_NOT_RECOGNIZED", Denied(s, "FINGERPRINT_NOT_RECOGNIZED"), outbox, now, ct);
            else
            {
                s.LcdLines = LcdJson.Write("Not recognized", $"Try again ({s.FingerprintAttempts}/3)", "Place finger on", "sensor");
                s.ExpiresAt = now + idle;
            }
            return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
        }

        var student = await db.Students.AsNoTracking().FirstAsync(x => x.Id == studentId, ct);
        s.StudentId = student.Id;
        string? fail = null;
        if (s.Type == SessionType.Checkout) // returns are always allowed, even for blocked students
        {
            var block = await settings.GetIntAsync(SettingKeys.MarksBeforeBlock, ct);
            var max = await settings.GetIntAsync(SettingKeys.MaxActiveLoans, ct);
            fail = student.Status != RecordStatus.Active ? "STUDENT_INACTIVE"
                : await db.NonComplianceMarks.CountAsync(m => m.StudentId == student.Id && m.Status == PenaltyStatus.Active, ct) >= block
                    ? ErrorCodes.StudentBlocked
                : await db.ProfileHolds.AnyAsync(h => h.StudentId == student.Id && h.Status == PenaltyStatus.Active, ct)
                    ? "STUDENT_ON_HOLD"
                : await db.Loans.CountAsync(l => l.StudentId == student.Id
                    && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue), ct) >= max
                    ? "LOAN_LIMIT_REACHED" // FR-1.9
                : null;
        }

        if (fail is not null) await EndAsync(db, s, SessionStatus.Failed, fail, Denied(s, fail), outbox, now, ct);
        else
        {
            s.Status = SessionStatus.AwaitingAsset;
            s.ExpiresAt = now + idle;
            // E8: the limit is only shown when several items are allowed.
            var (limit, byLoanCap) = s.Type == SessionType.Checkout ? await LimitAsync(db, settings, student.Id, ct) : (1, false);
            s.LcdLines = LcdJson.Write(Hi(student), s.Type == SessionType.Return ? "Tap item to return" : "Tap item tag",
                limit > 1 ? $"Up to {limit} items" : "", limit > 1 && byLoanCap ? "(loan limit)" : "");
        }
        return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
    }

    static async Task<IResult> AssetTap(Guid id, KioskAssetRequest req, HttpContext http, TamsDbContext db,
        ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        if (!RfidUid.TryNormalize(req.TagUid, out var uid)) return Invalid("tagUid", "Required: the tag UID in hex.");

        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, station, deny, expired) = await OpenAsync(db, http, id, outbox, now, ct);
        if (deny is not null) return deny;
        if (expired) return await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);
        if (s!.Status != SessionStatus.AwaitingAsset) return InvalidState(s.Status, "tap an item");

        var idle = TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));
        var asset = await db.Assets.FirstOrDefaultAsync(a => a.RfidTagUid == uid && a.DeletedAt == null, ct);
        var borrowable = asset is not null && asset.Type == AssetType.Borrowable
            && await db.AssetCategories.AnyAsync(c => c.Id == asset.CategoryId && c.IsBorrowable, ct);
        s.AssetId = asset?.Id; // the last tapped item: every response carries its name and condition

        switch (s.Type)
        {
            case SessionType.Checkout:
                await CheckoutTapAsync(db, settings, s, asset, borrowable, outbox, now, idle, ct);
                break;
            case SessionType.Return:
            {
                var loan = asset is null ? null : await OpenLoanAsync(db, asset.Id, null, ct);
                var several = await settings.GetIntAsync(SettingKeys.MaxItems, ct) > 1; // E8: keep taking items until OK
                var returned = several ? await ReturnedByStudentAsync(db, s, ct) : 0;
                if (loan is null)
                {
                    var code = asset is null ? "TAG_UNKNOWN" : "NOT_ON_LOAN";
                    if (returned == 0) await EndAsync(db, s, SessionStatus.Failed, code, Denied(s, code), outbox, now, ct);
                    else
                    {
                        s.ExpiresAt = now + idle;
                        s.LcdLines = LcdJson.Write(Reason(code), "Tap next item", $"{returned} returned", "OK when done");
                    }
                    break;
                }
                await LoanRules.CloseAsync(db, outbox, loan.Id, now, s.StudentId, s.StationId, null, station!.RoomId, null, ct);
                if (!several)
                    await EndAsync(db, s, SessionStatus.Completed, null, ["Returned!", asset!.AssetCode, "Thank you", ""], outbox, now, ct);
                else
                {
                    s.ExpiresAt = now + idle;
                    s.LcdLines = LcdJson.Write($"Returned {asset!.AssetCode}", $"{returned + 1} returned", "Tap next item", "OK when done");
                }
                break;
            }
            case SessionType.EventBatch:
                s.ExpiresAt = now + idle;
                await BatchLendAsync(db, settings, s, asset, borrowable, outbox, now, ct);
                break;
            case SessionType.EventReturn:
            {
                s.ExpiresAt = now + idle;
                var loan = asset is null ? null : await OpenLoanAsync(db, asset.Id, s.EventId, ct);
                if (loan is not null)
                    await LoanRules.CloseAsync(db, outbox, loan.Id, now, null, s.StationId, s.InstructorUserId, station!.RoomId, "Bulk return", ct);
                var returned = await ReturnedInSessionAsync(db, s, ct);
                s.LcdLines = LcdJson.Write(loan is not null ? $"Returned {asset!.AssetCode}" : asset is null ? "Unknown item tag" : "Not in this event",
                    "Tap next item", $"{returned} returned", "OK when done");
                break;
            }
        }
        return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
    }

    /// <summary>
    /// One item tap in a checkout session (F1 step 4, extended by E8). With an effective limit of 1 the first good tap goes
    /// straight to the photo, as in the PRD. Above 1 the item joins the session and the kiosk waits for more taps or OK.
    /// A refused tap fails the borrow only while the session has no item yet.
    /// </summary>
    static async Task CheckoutTapAsync(TamsDbContext db, ISettings settings, CheckoutSession s, Asset? asset, bool borrowable,
        Outbox outbox, DateTimeOffset now, TimeSpan idle, CancellationToken ct)
    {
        var (limit, byLoanCap) = await LimitAsync(db, settings, s.StudentId!.Value, ct);
        var count = await db.CheckoutSessionItems.CountAsync(i => i.SessionId == s.Id, ct);
        var repeat = asset is not null && await db.CheckoutSessionItems.AnyAsync(i => i.SessionId == s.Id && i.AssetId == asset.Id, ct);
        var fail = repeat ? "ALREADY_ADDED" : asset is null ? "TAG_UNKNOWN" : !borrowable ? "ASSET_NOT_BORROWABLE"
            : asset.Condition == AssetCondition.Damaged ? ErrorCodes.AssetDamaged // F1 step 4
            : asset.Status != AssetStatus.InStorage ? ErrorCodes.AssetNotAvailable : null;
        if (fail is not null && count == 0)
        {
            await EndAsync(db, s, SessionStatus.Failed, fail, Denied(s, fail), outbox, now, ct);
            return;
        }
        if (fail is not null) // items already added: say why and carry on
        {
            s.ExpiresAt = now + idle;
            s.LcdLines = LcdJson.Write(Reason(fail), fail == ErrorCodes.AssetDamaged ? "See lab staff" : repeat ? asset!.AssetCode : "Item not added",
                $"{count} of {limit}   X=undo", "Scan item or OK");
            return;
        }

        // Held AT_COUNTER until the loans are created or the session ends (EndAsync releases it).
        db.CheckoutSessionItems.Add(new CheckoutSessionItem { Id = Guid.NewGuid(), SessionId = s.Id, AssetId = asset!.Id, CreatedAt = now });
        asset.Status = AssetStatus.AtCounter;
        asset.UpdatedAt = now;
        outbox.Staff("asset.statusChanged", LoanRules.StatusChanged(asset.Id, AssetStatus.InStorage, AssetStatus.AtCounter, asset.CurrentRoomId));
        count++;
        s.ExpiresAt = now + idle;
        if (limit == 1)
        {
            s.Status = SessionStatus.AwaitingPhoto;
            s.LcdLines = LcdJson.Write(asset.AssetCode, NameAndCondition(asset), "Look at the camera", "Taking photo...");
        }
        else if (count >= limit)
        {
            s.Status = SessionStatus.AwaitingPhoto;
            s.LcdLines = LcdJson.Write($"Added {asset.AssetCode}", $"{count} of {limit} items", byLoanCap ? "Loan limit reached" : "Max reached", "Next: photo");
        }
        else s.LcdLines = LcdJson.Write($"Added {asset.AssetCode}", NameAndCondition(asset), $"{count} of {limit}   X=undo", "Scan item or OK");
    }

    /// <summary>E8: Cancel in the item step takes the last item back out of the session (the pre-loan form of the E7 undo).</summary>
    static async Task UndoItemAsync(TamsDbContext db, ISettings settings, CheckoutSession s, Outbox outbox, DateTimeOffset now, CancellationToken ct)
    {
        var items = await db.CheckoutSessionItems.Where(i => i.SessionId == s.Id).OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        var asset = await db.Assets.FirstAsync(a => a.Id == items[0].AssetId, ct);
        db.CheckoutSessionItems.Remove(items[0]);
        if (asset.Status == AssetStatus.AtCounter)
        {
            asset.Status = AssetStatus.InStorage;
            asset.UpdatedAt = now;
            outbox.Staff("asset.statusChanged", LoanRules.StatusChanged(asset.Id, AssetStatus.AtCounter, AssetStatus.InStorage, asset.CurrentRoomId));
        }
        s.AssetId = asset.Id; // the item view shows what was just taken out
        s.ExpiresAt = now + TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));
        var (limit, _) = await LimitAsync(db, settings, s.StudentId!.Value, ct);
        var left = items.Count - 1;
        s.LcdLines = left == 0
            ? LcdJson.Write($"Removed {asset.AssetCode}", "Tap item tag", $"Up to {limit} items", "")
            : LcdJson.Write($"Removed {asset.AssetCode}", NameAndCondition(asset), $"{left} of {limit}   X=undo", "Scan item or OK");
    }

    static Task<int> ReturnedByStudentAsync(TamsDbContext db, CheckoutSession s, CancellationToken ct) =>
        db.Loans.CountAsync(l => l.ReturnedByStudentId == s.StudentId && l.ReturnStationId == s.StationId && l.ReturnedAt >= s.CreatedAt, ct);

    /// <summary>FR-5.3 to FR-5.5: each tap in batch mode is a loan for the coordinator, due at event end + grace.</summary>
    static async Task BatchLendAsync(TamsDbContext db, ISettings settings, CheckoutSession s, Asset? asset, bool borrowable,
        Outbox outbox, DateTimeOffset now, CancellationToken ct)
    {
        var evt = await db.Events.AsNoTracking().FirstAsync(e => e.Id == s.EventId, ct);
        var lent = await db.Loans.CountAsync(l => l.SessionId == s.Id && l.Status != LoanStatus.Cancelled, ct);
        var refusal = now >= evt.EndsAt || evt.Status is EventStatus.Closed or EventStatus.Cancelled ? "Event has ended"
            : asset is null ? "Unknown item tag"
            : !borrowable ? "Item not borrowable"
            : asset.Condition == AssetCondition.Damaged ? "Item damaged" // FR-5.3
            : asset.Status != AssetStatus.InStorage ? "Item not available"
            : null;
        if (refusal is not null)
        {
            // The batch carries on after a refusal; a damaged item also says who to ask.
            s.LcdLines = LcdJson.Write(refusal, asset?.Condition == AssetCondition.Damaged ? "See lab staff" : "Tap next item",
                $"{lent} borrowed", "OK when done");
            return;
        }

        var stationed = evt.VenueRoomId is Guid venue && await db.Stations.AnyAsync(st => st.RoomId == venue
            && st.Type == StationType.RoomStation && st.DeletedAt == null && st.Status == RecordStatus.Active, ct);
        var grace = (short)await settings.GetIntAsync(SettingKeys.Grace, ct);
        var transit = await settings.GetIntAsync(SettingKeys.TransitWindow, ct);
        var loan = new Loan
        {
            Id = Guid.NewGuid(), LoanNo = await NextLoanNoAsync(db, now, ct), Type = LoanType.Event, AssetId = asset!.Id,
            CoordinatorUserId = s.InstructorUserId, EventId = evt.Id, SessionId = s.Id, CheckoutStationId = s.StationId,
            DestinationRoomId = evt.VenueRoomId, Status = LoanStatus.Active,
            CustodyState = stationed ? CustodyState.AwaitingArrival : CustodyState.NotRequired, // FR-5.5
            CheckedOutAt = now, TransitDeadlineAt = stationed ? now.AddMinutes(transit) : null,
            ClassEndsAt = evt.EndsAt, GraceMinutes = grace, DueAt = evt.EndsAt.AddMinutes(grace), // FR-5.4
        };
        db.Loans.Add(loan);
        var from = asset.Status;
        // ponytail: there is no "out at an event" asset status; without a venue station it reads as verified at the venue.
        asset.Status = stationed ? AssetStatus.InTransit : AssetStatus.InRoomVerified;
        asset.CurrentRoomId = stationed ? null : evt.VenueRoomId;
        asset.UpdatedAt = now;
        LoanRules.Ledger(db, LedgerEvent.Checkout, loan, now, s.StationId, details: new { sessionId = s.Id, eventId = evt.Id, batch = true });
        s.LcdLines = LcdJson.Write($"Borrowed {asset.AssetCode}", NameAndCondition(asset), $"{lent + 1} borrowed", "OK when done");
        await db.SaveChangesAsync(ct);

        outbox.ForLoan(loan, "loan.created", LoanCreated(loan, asset));
        outbox.ForLoan(loan, "asset.statusChanged", LoanRules.StatusChanged(asset.Id, from, asset.Status, asset.CurrentRoomId));
        await LoanRules.OccupancyChangedAsync(db, outbox, loan.DestinationRoomId, now, ct);
    }

    static async Task<IResult> Photo(Guid id, HttpContext http, TamsDbContext db, ISettings settings, IConfiguration cfg,
        IHubContext<LiveHub> hub, ApprovalPushDispatcher push, CancellationToken ct)
    {
        // Read the form by hand so a body-less POST (the kiosk reporting a camera failure) is not a 415.
        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(ct) : null;
        var bytes = await MediaStore.ReadAllAsync(form?.Files["file"] ?? form?.Files.FirstOrDefault(), MaxPhotoBytes, ct);

        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, _, deny, expired) = await OpenAsync(db, http, id, outbox, now, ct, staffOk: true);
        if (deny is not null) return deny;
        if (expired) return await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);
        if (s!.Status != SessionStatus.AwaitingPhoto) return InvalidState(s.Status, "upload a photo");

        // The kiosk retries a failed capture once itself (F1 step 5); a missing or non-JPEG upload ends the borrow.
        if (bytes is null || !MediaStore.IsJpeg(bytes))
        {
            await EndAsync(db, s, SessionStatus.Failed, ErrorCodes.PhotoFailed, Denied(s, ErrorCodes.PhotoFailed), outbox, now, ct);
            return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
        }

        var media = await MediaStore.SaveAsync(db, cfg, MediaKind.CheckoutPhoto, "checkout", bytes, "image/jpeg", "jpg", ct);
        s.PhotoFileId = media.Id;
        s.Status = SessionStatus.AwaitingApproval;
        s.ExpiresAt = now.AddSeconds(await settings.GetIntAsync(SettingKeys.ApprovalTimeout, ct));
        s.LcdLines = LcdJson.Write("Waiting for", "instructor approval", "", "");
        db.Approvals.Add(new Approval { Id = Guid.NewGuid(), SessionId = s.Id, InstructorUserId = s.InstructorUserId!.Value, RequestedAt = now });
        // FR-2.1: the card owner's phone gets the request as soon as the photo lands.
        var request = await ApprovalEndpoints.RequestPayloadAsync(db, settings, s, ct);
        outbox.User(s.InstructorUserId, "approval.requested", request);
        var result = await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
        // After the commit and off the request: a push failure is logged and never reaches the kiosk (TAMS-62).
        push.Enqueue(ApprovalPush.Build(s.InstructorUserId!.Value, request));
        return result;
    }

    static async Task<IResult> Confirm(Guid id, HttpContext http, TamsDbContext db, ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        if (await TypeOfAsync(db, id, ct) == SessionType.Enrollment) return await EnrollmentEndpoints.KioskConfirm(id, http, db, ct);

        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, _, deny, expired) = await OpenAsync(db, http, id, outbox, now, ct);
        if (deny is not null) return deny;
        if (expired) return await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);

        if (s!.Type == SessionType.EventBatch && s.Status == SessionStatus.AwaitingAsset)
        {
            var lent = await db.Loans.CountAsync(l => l.SessionId == s.Id && l.Status != LoanStatus.Cancelled, ct);
            var evt = await db.Events.AsNoTracking().FirstAsync(e => e.Id == s.EventId, ct);
            var grace = await settings.GetIntAsync(SettingKeys.Grace, ct);
            await EndAsync(db, s, SessionStatus.Completed, null,
                ["Done", $"{lent} items borrowed", $"Due {LocalTime.Clock(evt.EndsAt.AddMinutes(grace))}", ""], outbox, now, ct);
            // Whoever presses Done is recorded, not made liable (the borrower record decides that).
            LoanRules.Audit(db, "EVENT_BATCH_CLOSED", "checkout_session", s.Id, new { eventId = evt.Id, lent }, s.InstructorUserId, stationId: s.StationId);
        }
        else if (s.Type == SessionType.EventReturn && s.Status == SessionStatus.AwaitingAsset)
        {
            // FR-5.6 "Done": matched loans closed as they were tapped; the rest stay open and listed on the event.
            var returned = await ReturnedInSessionAsync(db, s, ct);
            var stillOut = await db.Loans.CountAsync(l => l.EventId == s.EventId
                && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue || l.Status == LoanStatus.Missing), ct);
            await EndAsync(db, s, SessionStatus.Completed, null, ["Done", $"{returned} returned", $"{stillOut} still out", ""], outbox, now, ct);
            LoanRules.Audit(db, "EVENT_RETURN_CLOSED", "checkout_session", s.Id, new { eventId = s.EventId, returned, stillOut }, s.InstructorUserId, stationId: s.StationId);
        }
        else if (s.Type == SessionType.Return && s.Status == SessionStatus.AwaitingAsset)
        {
            // E8: OK is Done once the student has returned something; before that it does nothing.
            var returned = await ReturnedByStudentAsync(db, s, ct);
            if (returned > 0)
                await EndAsync(db, s, SessionStatus.Completed, null, ["Done", $"{returned} returned", "Thank you", ""], outbox, now, ct);
        }
        else if (s.Type == SessionType.Checkout && s.Status == SessionStatus.AwaitingAsset)
        {
            // E8: OK ends the item step. With no item yet it does nothing and the hint stays on screen.
            var count = await db.CheckoutSessionItems.CountAsync(i => i.SessionId == s.Id, ct);
            if (count > 0)
            {
                s.Status = SessionStatus.AwaitingPhoto;
                s.ExpiresAt = now + TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));
                s.LcdLines = LcdJson.Write($"{count} item{(count == 1 ? "" : "s")} added", "Look at the camera", "Taking photo...", "");
            }
        }
        else if (s.Type == SessionType.Checkout && s.Status == SessionStatus.AwaitingConfirm)
            await CreateLoanAsync(db, settings, s, outbox, now, ct);
        else
            return InvalidState(s.Status, "confirm");

        return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
    }

    /// <summary>
    /// F1 step 9 / FR-1.5: the loans exist only once the instructor approved and the borrower confirmed. One loan per item
    /// (E8), all sharing the room, class length, due time and approval.
    /// </summary>
    static async Task CreateLoanAsync(TamsDbContext db, ISettings settings, CheckoutSession s, Outbox outbox, DateTimeOffset now, CancellationToken ct)
    {
        var ids = await db.CheckoutSessionItems.Where(i => i.SessionId == s.Id).OrderBy(i => i.CreatedAt).Select(i => i.AssetId).ToListAsync(ct);
        var held = await db.Assets.Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
        var assets = ids.Select(id => held[id]).ToList();
        if (assets.Count == 0 || assets.Any(a => a.Status != AssetStatus.AtCounter)) // staff changed one meanwhile
        {
            await EndAsync(db, s, SessionStatus.Failed, ErrorCodes.AssetNotAvailable, Denied(s, ErrorCodes.AssetNotAvailable), outbox, now, ct);
            return;
        }
        var approval = await db.Approvals.AsNoTracking().FirstAsync(a => a.SessionId == s.Id, ct);
        var transit = await settings.GetIntAsync(SettingKeys.TransitWindow, ct);
        var grace = (short)await settings.GetIntAsync(SettingKeys.Grace, ct);
        var minutes = s.ClassLengthMinutes!.Value;
        var loans = new List<Loan>();
        foreach (var asset in assets)
        {
            var loan = new Loan
            {
                Id = Guid.NewGuid(), LoanNo = await NextLoanNoAsync(db, now, ct), Type = LoanType.Standard, AssetId = asset.Id,
                StudentId = s.StudentId, ApprovedByUserId = s.InstructorUserId, SessionId = s.Id, ApprovalId = approval.Id,
                CheckoutStationId = s.StationId, DestinationRoomId = s.DestinationRoomId, PhotoFileId = s.PhotoFileId,
                Status = LoanStatus.Active, CustodyState = CustodyState.AwaitingArrival, CheckedOutAt = now,
                TransitDeadlineAt = now.AddMinutes(transit), ClassLengthMinutes = minutes, ClassEndsAt = now.AddMinutes(minutes),
                GraceMinutes = grace, DueAt = now.AddMinutes(minutes + grace),
            };
            db.Loans.Add(loan);
            asset.Status = AssetStatus.InTransit;
            asset.CurrentRoomId = null;
            asset.UpdatedAt = now;
            LoanRules.Ledger(db, LedgerEvent.Checkout, loan, now, s.StationId,
                details: new { sessionId = s.Id, loan.DestinationRoomId, loan.ClassLengthMinutes, loan.DueAt }, approvalDecidedAt: approval.DecidedAt);
            await db.SaveChangesAsync(ct); // saved per loan so the next loan number sees this one
            loans.Add(loan);
        }
        var due = LocalTime.Clock(loans[0].DueAt);
        await EndAsync(db, s, SessionStatus.Completed, null, loans.Count == 1
            ? ["Borrowed! Tap item", "at room door within", $"{transit} minutes", $"Due {due}"]
            : [$"Borrowed {loans.Count} items!", "Tap each item at", $"room door in {transit}min", $"Due {due}"], outbox, now, ct);
        await db.SaveChangesAsync(ct);

        foreach (var (loan, asset) in loans.Zip(assets))
        {
            outbox.ForLoan(loan, "loan.created", LoanCreated(loan, asset));
            outbox.ForLoan(loan, "asset.statusChanged", LoanRules.StatusChanged(asset.Id, AssetStatus.AtCounter, AssetStatus.InTransit, loan.DestinationRoomId));
        }
        await LoanRules.OccupancyChangedAsync(db, outbox, s.DestinationRoomId, now, ct);
    }

    static async Task<IResult> Cancel(Guid id, HttpContext http, TamsDbContext db, ISettings settings, IHubContext<LiveHub> hub, CancellationToken ct)
    {
        if (await TypeOfAsync(db, id, ct) == SessionType.Enrollment) return await EnrollmentEndpoints.KioskCancel(id, http, db, ct);

        var (now, outbox) = (DateTimeOffset.UtcNow, new Outbox());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (s, _, deny, expired) = await OpenAsync(db, http, id, outbox, now, ct);
        if (deny is not null) return deny;
        if (expired) return await FinishAsync(db, tx, outbox, hub, s!, settings, now, ct);
        if (!IsOpen(s!.Status)) return InvalidState(s.Status, "cancel");
        // TAMS-120: in batch mode Cancel undoes the last tapped item; only with none left does it leave batch mode.
        if (s.Type == SessionType.EventBatch && s.Status == SessionStatus.AwaitingAsset)
        {
            var last = await db.Loans.AsNoTracking().Where(l => l.SessionId == s.Id && l.Status == LoanStatus.Active)
                .OrderByDescending(l => l.CheckedOutAt).Select(l => l.Id).FirstOrDefaultAsync(ct);
            if (last != Guid.Empty)
            {
                await UndoLastAsync(db, settings, s, last, outbox, now, ct);
                return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
            }
        }
        if (s.Type == SessionType.Checkout && s.Status == SessionStatus.AwaitingAsset
            && await db.CheckoutSessionItems.AnyAsync(i => i.SessionId == s.Id, ct))
        {
            await UndoItemAsync(db, settings, s, outbox, now, ct); // E8: X undoes the last item; only with none left does it cancel
            return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
        }
        await EndAsync(db, s, SessionStatus.Cancelled, "CANCELLED", ["Cancelled", "", "", ""], outbox, now, ct);
        return await FinishAsync(db, tx, outbox, hub, s, settings, now, ct);
    }

    static async Task UndoLastAsync(TamsDbContext db, ISettings settings, CheckoutSession s, Guid loanId, Outbox outbox,
        DateTimeOffset now, CancellationToken ct)
    {
        s.ExpiresAt = now + TimeSpan.FromSeconds(await settings.GetIntAsync(SettingKeys.IdleTimeout, ct));
        var voided = await LoanRules.VoidAsync(db, outbox, loanId, now, s.StationId, s.InstructorUserId, "Undone at the kiosk", ct);
        var lent = await db.Loans.CountAsync(l => l.SessionId == s.Id && l.Status != LoanStatus.Cancelled, ct);
        if (voided is null) // the item already reached the venue: it can no longer be undone here
        {
            s.LcdLines = LcdJson.Write("Cannot undo", "Item already in use", $"{lent} borrowed", "OK when done");
            return;
        }
        var asset = await db.Assets.AsNoTracking().FirstAsync(a => a.Id == voided.AssetId, ct);
        s.AssetId = asset.Id;
        s.LcdLines = LcdJson.Write($"Removed {asset.AssetCode}", NameAndCondition(asset), $"{lent} borrowed", "OK when done");
    }

    // ---------------------------------------------------------------- helpers

    internal static object LoanCreated(Loan loan, Asset asset) => new
    {
        loanId = loan.Id, loan.LoanNo, type = Support.Label(loan.Type), assetId = asset.Id, asset.AssetCode, assetName = asset.Name,
        loan.StudentId, loan.ApprovedByUserId, loan.CoordinatorUserId, loan.EventId, loan.DestinationRoomId,
        loan.TransitDeadlineAt, loan.DueAt,
    };

    static Task<Loan?> OpenLoanAsync(TamsDbContext db, Guid assetId, Guid? eventId, CancellationToken ct) =>
        db.Loans.AsNoTracking()
            .Where(l => l.AssetId == assetId && (eventId == null || l.EventId == eventId)
                && (l.Status == LoanStatus.Active || l.Status == LoanStatus.Overdue || l.Status == LoanStatus.Missing))
            .OrderByDescending(l => l.CheckedOutAt).FirstOrDefaultAsync(ct);

    static Task<int> ReturnedInSessionAsync(TamsDbContext db, CheckoutSession s, CancellationToken ct) =>
        db.Loans.CountAsync(l => l.EventId == s.EventId && l.ReturnStationId == s.StationId && l.ReturnedAt >= s.CreatedAt, ct);

    static Task<Station?> StationAsync(TamsDbContext db, string code, CancellationToken ct)
    {
        var c = code.Trim().ToUpperInvariant();
        return db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.StationCode == c && s.DeletedAt == null, ct);
    }

    static Task<SessionType?> TypeOfAsync(TamsDbContext db, Guid id, CancellationToken ct) =>
        db.CheckoutSessions.Where(s => s.Id == id).Select(s => (SessionType?)s.Type).FirstOrDefaultAsync(ct);

    /// <summary>Locks the session, checks the device and expires the session if its deadline passed.</summary>
    static async Task<(CheckoutSession? S, Station? Station, IResult? Deny, bool Expired)> OpenAsync(TamsDbContext db,
        HttpContext http, Guid id, Outbox outbox, DateTimeOffset now, CancellationToken ct, bool staffOk = false)
    {
        var s = await LockAsync(db, id, ct);
        if (s is null || s.Type == SessionType.Enrollment) return (null, null, NotFound(), false);
        var station = await db.Stations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == s.StationId, ct);
        var allowed = staffOk && IsCounterStaff(http) || station is not null && StationAuth.IsStationAuthenticated(http, station);
        if (station is null || !allowed) return (null, null, NotAuthenticated(), false);
        return (s, station, null, await ExpireIfDueAsync(db, s, outbox, now, ct));
    }

    static async Task<IResult> FinishAsync(TamsDbContext db, IDbContextTransaction tx, Outbox outbox, IHubContext<LiveHub> hub,
        CheckoutSession s, ISettings settings, DateTimeOffset now, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await outbox.FlushAsync(hub);
        return Results.Ok(View(s, now, await settings.GetIntAsync(SettingKeys.PollInterval, ct), await ItemAsync(db, s, ct), await ItemsAsync(db, s, ct)));
    }

    static IResult Invalid(string field, string message) =>
        Problems.Validation(new Dictionary<string, string[]> { [field] = [message] });

    static IResult NotAuthenticated() =>
        Problems.Forbidden("STATION_NOT_AUTHENTICATED", "This device is not allowed to use the kiosk API.");

    static IResult NotFound() => Problems.NotFound("SESSION_NOT_FOUND", "Kiosk session not found.");

    static IResult InvalidState(SessionStatus current, string action) =>
        Problems.Conflict("INVALID_SESSION_STATE", $"Cannot {action} while the session is {Support.Label(current)}.");
}
