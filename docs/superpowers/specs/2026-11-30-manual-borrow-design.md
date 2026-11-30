# Manual borrow (staff-created loans)

Lets staff record a loan from the web when the counter kiosk, the room station, or both are down, so the system keeps tracking.

## Decisions

- **Proof.** Staff attestation plus a required reason replaces the instructor approval and the checkout photo. No instructor approval. A photo proof (base64 JPEG in `photo`) is optional, added 2026-11-30.
- **Room check.** Staff choose per request with `roomStationDown`. When true, custody is `NotRequired`: no transit deadline, no late-arrival anomaly. When false, the normal room tap-in applies.
- **Liability.** `ApprovedByUserId` stays null, so the student is liable and no instructor is frozen over an approval they never gave. The creating staff member is stored in `created_by_user_id`.
- **Rules not bypassed.** Holds, freezes, the active-loan limit, DAMAGED items and unavailable items are refused exactly as at the kiosk. There is no override on this endpoint.

## Web flow

1. Staff opens **Manual borrow** and searches a student by name or ID number. The screen shows standing (hold, freeze, active-loan limit).
2. Staff add items by typing or scanning the asset code. Each is validated inline: borrowable, at the counter, not DAMAGED.
3. Staff set room and class length, choose a reason (`Kiosk down`, `Room reader down`, `Both down`, `Other` with free text), tick **Room station is down** if it applies, and may enter a paper slip number.
4. A review screen shows **Recorded by: <staff name>**, the due time and the items. Submit returns the loan numbers.
5. The loans list gets a **Manual** badge and filter. The detail view shows creator, reason and slip number.
6. Returns use the existing `POST /loans/{id}/return`.

## Endpoint

`POST /loans/manual`, Staff role.

Request: `studentId`, `assetIds[]`, `destinationRoomId`, `classLengthMinutes`, `roomStationDown`, `reason` (required), `paperRef` (optional).

Behaviour, in one transaction:

- One loan per item, same due-time rules as the kiosk (`CreateLoanAsync` in `KioskEndpoints.cs`): class length plus grace.
- Asset moves to `InTransit` normally; with `roomStationDown` it becomes `InRoomVerified` in the destination room, as event loans without a venue station do.
- The limit is the active-loan cap only (`max_active_loans_per_student`); `max_items_per_transaction` is a kiosk setting and does not apply.
- Ledger row `Checkout` per loan: actor is the staff member, details include `manual: true` and the reason.
- Audit entry `MANUAL_LOAN_CREATED`.
- Emits the usual `loan.created` and `asset.statusChanged` live events and updates room occupancy.

Errors reuse the kiosk error codes (`ASSET_NOT_AVAILABLE`, the DAMAGED code, hold/freeze/limit codes).

## Schema

- `LoanType.Manual`. `ck_loans_standard_photo` only constrains `STANDARD`, so the photo can stay optional.
- New `loans` columns: `created_by_user_id`, `manual_reason`, `manual_ref`.
- `SessionId` and `CheckoutStationId` are non-null foreign keys. Each request writes one COMPLETED `MANUAL` session on the active counter kiosk station (oldest), so no fake station shows in station health or offline notices.

## Testing

Integration tests for: single item; several items in one request; DAMAGED item; item not at the counter; student with an active hold; room station down versus up; audit and ledger rows record the staff member.

## Out of scope

Instructor approval, bulk or offline-queue mode, hold/freeze override.
