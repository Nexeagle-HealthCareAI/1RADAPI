using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using _1Rad.Application.Common;
using _1Rad.Application.Features.Appointments;
using _1Rad.Application.Interfaces;
using _1Rad.Domain.Entities;
using _1Rad.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace _1Rad.Application.Features.Appointments.Commands.UpdateAppointment;

/// <summary>
/// Edit an appointment.
///
/// Two payload shapes, mirroring CreateAppointmentCommand:
///   v1 (legacy) — scalar Service / Modality / Amount / ReferralCutValue.
///                 Handler rewrites the primary AppointmentService row in
///                 place from those scalars; any non-primary services on
///                 the visit are left alone.
///   v2 (multi)  — Services list with optional Id per line. Reconciler
///                 keeps existing rows where Id matches (preserving their
///                 status, TAT timestamps, and the FKs report / study /
///                 commission rows already point at), inserts new lines
///                 with null Id, and soft-deletes existing rows that
///                 aren't present in the incoming list.
/// </summary>
public record UpdateAppointmentCommand(
    Guid AppointmentId,
    string Service,
    string Modality,
    DateTime DateTime,
    string Doctor,
    string? Notes = null,
    string? ReferredBy = null,
    string? ReferredContact = null,
    string? PatientName = null,
    string? Mobile = null,
    string? PatientAge = null,
    string? PatientGender = null,
    string? Village = null,
    string? Block = null,
    string? District = null,
    string? Address = null,
    string? SourceOfInfo = null,
    decimal? Amount = null,
    decimal? ReferralCutValue = null,
    // Clinical urgency: STAT / URGENT / ROUTINE. Null = leave unchanged.
    // Front desk / doctor can bump a walk-in trauma to STAT post-booking.
    string? Priority = null,
    // Multi-service edit (step 2). When supplied this becomes the source
    // of truth for reconciling AppointmentService rows. v1 callers who
    // leave it null get the scalar-only legacy path: only the visit's
    // "primary" service row is touched.
    IReadOnlyList<AppointmentServiceLine>? Services = null,
    // Referral source profile (payee-first model) — kept in sync on edit so
    // changing the referrer here matches the booking flow. The referrer IS the
    // payee; IsDoctor decides which extra fields apply. NULL = the edit didn't
    // touch the referral type, so leave the existing referrer's type alone
    // (don't accidentally flip an agent back to "doctor").
    bool? ReferrerIsDoctor = null,
    string? ReferrerSupportedByDoctor = null,
    string? ReferrerSupportedSpecialty = null,
    string? ReferrerSupportedDegree = null,
    string? ReferrerEmail = null,
    string? ReferrerSpecialty = null,
    string? ReferrerDegree = null,
    string? ReferrerAddress = null,
    // Reschedule-to-future refund choice. When a PAID visit is moved to a future
    // date its bill is voided and any money collected is returned: "WALLET" parks
    // it as a patient credit (carry-forward / refundable), "CASH" books an
    // immediate cash refund. Null defaults to WALLET. Ignored when nothing's paid.
    string? RefundMode = null,
    // INTERNAL — set ONLY by the approvals review flow (ReviewApproval) once an
    // admin has approved removing a service whose referral commission was already
    // PAID. The public PUT endpoint forces this to false, so a client can't use it
    // to bypass the paid-commission gate. When true: skip that gate, and the paid
    // cut is clawed back (a negative adjustment row) instead of blocking.
    bool ApprovedServiceRemoval = false,
    // Review A7: the version of the visit the form was opened on (AppointmentDto.
    // RowVersion). When sent, an edit made on a stale form is refused with 409
    // instead of silently undoing someone else's change (e.g. dropping a scan they added).
    string? RowVersion = null,
    // The partner picked on the form (review #12/#13). When sent, "did the referrer
    // change?" is decided by id, so a display title ("Dr.") can never look like a change.
    Guid? ReferrerId = null
) : IRequest<UpdateAppointmentResult>;

/// <summary>
/// Outcome of an appointment edit. Most edits just apply (Success). Two cases
/// pause the edit so the operator/admin can decide first, mirroring the rest of
/// the post-payment policy:
///   • RequiresApproval — a service being REMOVED still has a referral commission
///     that was already PAID OUT to the referrer. Money has left the building to a
///     third party, so (like ChangeReferrer) this is routed through admin approval
///     instead of silently dropping the payout. Nothing is applied.
///   • RequiresRefundChoice — removing/shrinking a service left the bill overpaid
///     (PaidAmount > TotalAmount). The excess belongs to the patient; the operator
///     picks wallet (carry-forward credit) vs cash refund. Returned WITHOUT applying
///     so the UI can prompt, then re-submits with RefundMode set.
/// </summary>
public class UpdateAppointmentResult
{
    public bool Success { get; set; }
    public bool NotFound { get; set; }
    public bool RequiresApproval { get; set; }
    public bool RequiresRefundChoice { get; set; }
    public decimal OverpayAmount { get; set; }
    public string Message { get; set; } = string.Empty;
}


public class UpdateAppointmentCommandHandler : IRequestHandler<UpdateAppointmentCommand, UpdateAppointmentResult>
{
    private readonly IApplicationDbContext _context;

    public UpdateAppointmentCommandHandler(IApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<UpdateAppointmentResult> Handle(UpdateAppointmentCommand request, CancellationToken cancellationToken)
    {
        // Visit times are stored as India clock time. A client or integration that sends
        // a UTC instant ("…Z", a FHIR occurrence) is converted here; a bare
        // "2026-10-31T10:30" is already India time and is kept as is.
        request = request with { DateTime = IstDateRange.NormalizeToClock(request.DateTime) };

        var appointment = await _context.Appointments
            .Include(a => a.Patient)
            .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId, cancellationToken);

        if (appointment == null) return new UpdateAppointmentResult { NotFound = true };

        if (!string.IsNullOrWhiteSpace(request.RowVersion) && appointment.RowVersion != null)
        {
            byte[]? sent = null;
            try { sent = Convert.FromBase64String(request.RowVersion); } catch (FormatException) { }
            if (sent == null || !sent.AsSpan().SequenceEqual(appointment.RowVersion))
                throw new ConflictException(
                    "Someone else changed this visit after you opened it. Reopen it to see their changes, then make yours again.");
        }

        bool dateChanged = appointment.DateTime.Date != request.DateTime.Date;

        // ── Same test twice in one day (review A14). A fresh booking for a test the patient
        //    already has that day is refused; moving an existing visit onto that day used
        //    to slip through. Compared on the visit's tests as they stand before this edit.
        if (dateChanged)
        {
            var moveDay = request.DateTime.Date;
            var sameDay = await _context.Appointments
                .Where(a => a.HospitalId == appointment.HospitalId
                         && a.AppointmentId != appointment.AppointmentId
                         && a.PatientId == appointment.PatientId
                         && a.DeletedAt == null
                         && a.Status != "CANCELLED"
                         && a.DateTime.Date == moveDay)
                .Select(a => new { a.AppointmentId, a.DisplayId })
                .ToListAsync(cancellationToken);
            if (sameDay.Count > 0)
            {
                var visitIds = sameDay.Select(a => a.AppointmentId).ToList();
                visitIds.Add(appointment.AppointmentId);
                var dayLines = await _context.AppointmentServices
                    .Where(l => visitIds.Contains(l.AppointmentId) && l.DeletedAt == null && l.Status != "CANCELLED")
                    .Select(l => new { l.AppointmentId, l.Modality, l.ServiceName })
                    .ToListAsync(cancellationToken);
                static string TestKey(string? modality, string? name) =>
                    (modality ?? string.Empty).Trim().ToLowerInvariant() + "|" + (name ?? string.Empty).Trim().ToLowerInvariant();
                var mine = dayLines.Where(l => l.AppointmentId == appointment.AppointmentId)
                    .Select(l => TestKey(l.Modality, l.ServiceName)).ToHashSet();
                var clash = dayLines.FirstOrDefault(l => l.AppointmentId != appointment.AppointmentId
                                                      && mine.Contains(TestKey(l.Modality, l.ServiceName)));
                if (clash != null)
                {
                    var other = sameDay.First(a => a.AppointmentId == clash.AppointmentId);
                    throw new ConflictException(
                        $"This patient already has a visit on {moveDay:d MMM yyyy} for the same test ({clash.ServiceName}). Reference: {other.DisplayId}. Please check before moving this visit.");
                }
            }
        }

        // ── Closed visits (review A1, A12, R3) ───────────────────────────────
        // A cancelled visit keeps ArrivedAt, so an ordinary edit used to re-bill it
        // and revive the referrer's commission. A delivered visit is finished. Both
        // are refused here before anything is written.
        var currentStatus = (appointment.Status ?? string.Empty).Trim().ToUpperInvariant();
        if (currentStatus == "CANCELLED")
            throw new BusinessRuleViolationException(
                "This visit is cancelled and can't be edited. Book a new appointment instead.", "APPOINTMENT_CLOSED");

        // Appointment.DateTime holds India clock time, so "future" is judged on the IST calendar day
        // (the UTC day made a same-day edit between 00:00 and 05:30 IST look like a move to tomorrow).
        var istToday = IstDateRange.ToIst(DateTime.UtcNow).Date;
        var movesToFuture = dateChanged && request.DateTime.Date > istToday;
        if (movesToFuture)
        {
            if (currentStatus is not ("" or "BOOKED" or "CONFIRMED" or "ARRIVED" or "SCHEDULED"))
                throw new BusinessRuleViolationException(
                    "This visit has already been scanned or reported, so it can't be moved to a future date. Cancel it and book a new appointment instead.",
                    "RESCHEDULE_NOT_ALLOWED");
            var hasPaidCommission = await _context.ReferralCommissions.AnyAsync(
                c => c.AppointmentId == appointment.AppointmentId && c.DeletedAt == null && c.Status == "PAID", cancellationToken);
            if (hasPaidCommission)
                throw new BusinessRuleViolationException(
                    "The referral commission for this visit has already been paid, so it can't be moved to a future date. Cancel it through Approvals and book again.",
                    "RESCHEDULE_PAID_COMMISSION");
        }
        if (currentStatus == "DELIVERED" && dateChanged)
            throw new BusinessRuleViolationException(
                "This visit has been delivered, so its date can't be changed.", "APPOINTMENT_CLOSED");

        // Re-token on a date change — but ONLY for a visit that already HAS a token,
        // i.e. one that's been marked arrived (CONFIRMED) or beyond. Tokens are
        // minted at arrival and keyed by the day, so:
        //   • Arrived-or-above moved to another day → re-issue the token for the
        //     DESTINATION day so it queues correctly there and can't collide with
        //     that day's existing numbers (the unique index UX_Appointments_Hospital
        //     _Date_Token would otherwise reject the save with a 500).
        //   • Not-yet-arrived booking (no token) → leave it null. It gets its number
        //     when it's marked arrived on its new day; a reschedule must not mint one
        //     early (and a null token never collides on the destination day).
        // The atomic counter is seeded from the current MAX token (not count+1,
        // which can collide when tokens have gaps) so the new number is unique.
        if (dateChanged && appointment.DailyTokenNumber.HasValue)
        {
            var appointmentDate = request.DateTime.Date;
            var maxToken = await _context.Appointments
                .Where(a => a.HospitalId == appointment.HospitalId && a.DateTime.Date == appointmentDate)
                .MaxAsync(a => (int?)a.DailyTokenNumber, cancellationToken) ?? 0;
            appointment.DailyTokenNumber = await _context.NextSequenceValueAsync(
                appointment.HospitalId,
                $"APPOINTMENT_TOKEN_{appointmentDate:yyyy-MM-dd}",
                maxToken + 1,
                cancellationToken);
        }

        // Update Appointment scalar fields. Service/Modality are rewritten
        // below from the resolved "primary" service line so they stay in
        // sync with the child rows.
        // Scenario 05 — the referrer (who the commission credits) may only be
        // changed freely while nothing is paid. Once payment exists, the change
        // must go through admin approval (the dedicated change-referrer flow), so
        // a bulk edit here must NOT silently re-point it. Detect that case and
        // keep the existing referrer for every downstream write.
        var prevReferredBy = appointment.ReferredBy;
        // Review #12: decide "changed" by partner id when the form sent one, otherwise by
        // name ignoring titles and case - "Dr. Rajesh Kumar" is the same as "RAJESH KUMAR".
        static bool NoReferrer(string? n) => string.IsNullOrWhiteSpace(n) || NameNormalizer.SameName(n, "Self");
        bool referrerChanged;
        Referrer? pickedReferrer = null;
        if (request.ReferrerId.HasValue && request.ReferrerId.Value != Guid.Empty)
        {
            pickedReferrer = await ReferrerResolver.ByIdAsync(_context, appointment.HospitalId, request.ReferrerId.Value, cancellationToken);
            var currentRoot = appointment.ReferrerId.HasValue
                ? (await ReferrerResolver.ByIdAsync(_context, appointment.HospitalId, appointment.ReferrerId.Value, cancellationToken))?.ReferrerId
                : null;
            referrerChanged = pickedReferrer != null
                ? pickedReferrer.ReferrerId != currentRoot
                : !(NameNormalizer.SameName(prevReferredBy, request.ReferredBy) || (NoReferrer(prevReferredBy) && NoReferrer(request.ReferredBy)));
        }
        else
        {
            referrerChanged = !(NameNormalizer.SameName(prevReferredBy, request.ReferredBy)
                                || (NoReferrer(prevReferredBy) && NoReferrer(request.ReferredBy)));
        }
        var referrerLocked = false;
        if (referrerChanged)
        {
            referrerLocked = await AppointmentPaymentGuard.HasCollectedPayment(_context, request.AppointmentId, cancellationToken);
        }
        // An unchanged referrer keeps the stored spelling (no "Dr." added by a form);
        // a picked partner is written under its own stored name.
        var effectiveReferredBy = (referrerLocked || !referrerChanged)
            ? (prevReferredBy ?? string.Empty)
            : (pickedReferrer?.Name ?? request.ReferredBy ?? string.Empty);

        appointment.DateTime = request.DateTime;
        appointment.Doctor = request.Doctor;
        appointment.Notes = request.Notes;
        appointment.ReferredBy = NameNormalizer.Upper(effectiveReferredBy);
        // Point the visit at the partner record (Appointment.ReferrerId). A changed referrer is
        // looked up afresh; an unchanged one keeps the id it has (or gets one if it predates
        // the column). Only EXISTING partners are matched here - a brand-new name is created on
        // first use by the commission reconcile below and stamped there. Self / blank -> null.
        if (referrerChanged && !referrerLocked)
            appointment.ReferrerId = pickedReferrer?.ReferrerId
                ?? (await ReferrerResolver.ResolveAsync(_context, appointment.HospitalId, null, effectiveReferredBy, request.ReferredContact, cancellationToken))?.ReferrerId;
        else
            appointment.ReferrerId ??= (await ReferrerResolver.ResolveAsync(_context, appointment.HospitalId, null, effectiveReferredBy, null, cancellationToken))?.ReferrerId;
        if (!referrerLocked && request.ReferredContact != null)
            appointment.ReferredContact = request.ReferredContact;

        // Update priority only if the client explicitly sent one. Null leaves
        // the existing value alone so a partial edit can't accidentally
        // downgrade a STAT case to the default.
        if (!string.IsNullOrWhiteSpace(request.Priority))
        {
            var normalised = (request.Priority ?? string.Empty).Trim().ToUpperInvariant();
            if (normalised is "STAT" or "URGENT" or "ROUTINE")
                appointment.Priority = normalised;
        }

        // Update denormalized patient info if provided
        if (!string.IsNullOrEmpty(request.PatientName)) appointment.PatientName = NameNormalizer.Upper(request.PatientName);
        if (!string.IsNullOrEmpty(request.Mobile)) appointment.Mobile = request.Mobile;

        // Update the underlying Patient entity as well
        if (appointment.Patient != null)
        {
            // Null means the caller did not edit this field; an empty string is
            // still an explicit request to clear it.
            if (request.PatientName is not null) appointment.Patient.FullName = NameNormalizer.Upper(request.PatientName);
            if (request.Mobile is not null) appointment.Patient.Mobile = request.Mobile;
            if (request.PatientAge is not null) appointment.Patient.Age = request.PatientAge;
            if (request.PatientGender is not null) appointment.Patient.Gender = request.PatientGender;
            if (request.Address is not null) appointment.Patient.Address = request.Address;
            if (request.Village is not null) appointment.Patient.Village = NameNormalizer.Upper(request.Village);
            if (request.Block is not null) appointment.Patient.Block = NameNormalizer.Upper(request.Block);
            if (request.District is not null) appointment.Patient.District = NameNormalizer.Upper(request.District);
            if (request.SourceOfInfo is not null) appointment.Patient.SourceOfInfo = PatientSources.Canonicalize(request.SourceOfInfo);
        }

        // Load every live AppointmentService row on this visit. We reconcile
        // against this list whether the client sent v1 scalars or v2 Services.
        var existingServices = await _context.AppointmentServices
            .Where(s => s.AppointmentId == appointment.AppointmentId && s.DeletedAt == null)
            .OrderBy(s => s.UpdatedAt)
            .ToListAsync(cancellationToken);

        // A disbursed commission is settled ledger history. The service can stay
        // on the appointment, but its economic basis and payee cannot be changed
        // through an ordinary edit; doing so would either rewrite money already
        // paid or create a second commission for the same service.
        // A delivered visit may still get a demographic or note fix, but not new
        // services or prices (that would re-bill a finished visit).
        if (currentStatus == "DELIVERED" && !ServicesUnchanged(request, existingServices))
            throw new BusinessRuleViolationException(
                "This visit has been delivered, so its services and prices can't be changed. Book a new appointment for any extra scan.",
                "APPOINTMENT_CLOSED");

        var paidCommissions = await _context.ReferralCommissions
            .Where(c => c.AppointmentId == appointment.AppointmentId
                     && c.DeletedAt == null
                     && c.Status == "PAID")
            .ToListAsync(cancellationToken);

        if (paidCommissions.Count > 0 && referrerChanged)
        {
            throw new BusinessRuleViolationException(
                "The referrer can't be changed here because their commission for this visit has already been paid. Use Change referrer, which goes to an admin for approval.",
                "REFERRER_PAID");
        }

        if (request.Services is { Count: > 0 })
        {
            var paidByServiceId = paidCommissions
                .Where(c => c.AppointmentServiceId.HasValue)
                .GroupBy(c => c.AppointmentServiceId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var line in request.Services.Where(l => l.Id.HasValue))
            {
                if (!paidByServiceId.TryGetValue(line.Id!.Value, out var paid)) continue;

                var original = existingServices.First(s => s.Id == line.Id.Value);
                if (line.ReferralCutValue != original.ReferralCutValue)
                {
                    throw new BusinessRuleViolationException(
                        "This referral cut has already been paid, so it can't be changed here. Ask an admin to approve a commission adjustment.",
                        "CUT_PAID");
                }

                // Keep the paid row associated with the same clinical service.
                // Renaming, repricing, or changing modality remains allowed, but
                // must never create another commission for this service.
                _ = paid;
            }
        }

        // ── Paid-commission gate (decision: route to admin approval) ──────────
        // If this edit REMOVES a service whose referral commission has already been
        // PAID OUT to the referrer, money has left the building to a third party.
        // Dropping that service would silently delete the payout record and leave
        // the referrer overpaid with no deficit. So — like ChangeReferrer once
        // anything is paid — block the edit here and let the UI route it through
        // the Approvals queue. Detected BEFORE any mutation so nothing is touched.
        // Only the multi-service (v2) shape can remove a line; v1 keeps every row.
        // Skipped once an admin has approved the removal (ApprovedServiceRemoval) —
        // the paid cut is then clawed back in ReconcileServicesAsync rather than blocked.
        if (!request.ApprovedServiceRemoval && request.Services is { Count: > 0 })
        {
            var incomingIds = request.Services
                .Where(l => l.Id.HasValue)
                .Select(l => l.Id!.Value)
                .ToHashSet();
            var removedIds = existingServices
                .Where(s => !incomingIds.Contains(s.Id))
                .Select(s => s.Id)
                .ToList();
            if (removedIds.Count > 0)
            {
                var hasPaidCut = await _context.ReferralCommissions.AnyAsync(
                    c => c.AppointmentServiceId != null
                         && removedIds.Contains(c.AppointmentServiceId.Value)
                         && c.Status == "PAID"
                         && c.DeletedAt == null,
                    cancellationToken);
                if (hasPaidCut)
                {
                    return new UpdateAppointmentResult
                    {
                        RequiresApproval = true,
                        Message = "A service you removed already has a referral commission paid out to the referrer. " +
                                  "Removing it needs admin approval."
                    };
                }
            }
        }

        // Each line's cut BEFORE this edit: the commission reconcile only moves a
        // commission when the cut itself changed (review R1).
        var originalCuts = existingServices.ToDictionary(sv => sv.Id, sv => sv.ReferralCutValue);

        var liveServices = await ReconcileServicesAsync(appointment, request, existingServices, cancellationToken);

        // Re-stamp the parent Appointment's denormalised scalars from the
        // first live service so legacy v1 readers (offline PWA) keep
        // working through the rollout.
        var primary = liveServices.FirstOrDefault();
        if (primary != null)
        {
            appointment.Service = primary.ServiceName;
            appointment.Modality = primary.Modality;
        }

        // ── Reschedule to a FUTURE date: the visit "un-happens" ───────────────
        // A future appointment must carry NO bill (it bills fresh on the new
        // arrival). So when the date moves into the future and a live invoice
        // exists, void it + its lines, reverse the referral commissions, reset
        // arrival, and return any money already collected to the patient's credit
        // ledger — as a WALLET credit (carry-forward / refundable) or a CASH
        // refund, per the operator's choice. Done before (and instead of) the
        // normal reconciliation below.
        if (movesToFuture)
        {
            var liveInvoice = await _context.Invoices
                .Include(i => i.Items)
                .FirstOrDefaultAsync(i => i.AppointmentId == request.AppointmentId && i.DeletedAt == null, cancellationToken);

            if (liveInvoice != null)
            {
                var paid = await PaymentLedger.CollectedAsync(_context, liveInvoice, cancellationToken);

                // Void the bill so the future visit is clean (items go with it).
                liveInvoice.Status = "CANCELLED";
                liveInvoice.DeletedAt = DateTime.UtcNow;

                // Reverse the referral commissions — the service hasn't happened.
                // Zero the amount before tombstoning (same convention as every other
                // tombstone site in this file/CollectPaymentCommand) — otherwise a
                // stale nonzero row lingers and gets double-counted into the referral
                // total the next time this appointment re-arrives and re-bills, since
                // reads match by AppointmentId without an amount check.
                var comms = await _context.ReferralCommissions
                    .Where(c => c.AppointmentId == request.AppointmentId && c.DeletedAt == null)
                    .ToListAsync(cancellationToken);
                foreach (var c in comms) { c.CommissionAmount = 0; c.Status = "Cancelled"; c.DeletedAt = DateTime.UtcNow; }

                // Return money already collected (review B5, B6): a refund row on the
                // bill, dated today, in the chosen mode; wallet-funded money and an
                // "ADVANCE" choice go back to the patient's wallet. The old code wrote a
                // lone wallet REFUND with no matching ADVANCE, which the wallet's
                // non-negative trigger rejected and the whole edit failed.
                if (paid > 0.009m)
                {
                    await PaymentLedger.RefundAsync(_context, liveInvoice, paid, request.RefundMode,
                        "Paid visit moved to a future date", cancellationToken);
                }
                liveInvoice.Status = "CANCELLED";
            }

            // No longer served — reset arrival so it bills fresh on the new date.
            appointment.ArrivedAt = null;
            appointment.ScanStartedAt = null;
            appointment.Status = "BOOKED";

            await _context.SaveChangesAsync(cancellationToken);
            return new UpdateAppointmentResult { Success = true };
        }

        // ── Invoice reconciliation ─────────────────────────────────────────
        // One Invoice per visit; one InvoiceItem per live service line.
        //
        // CREATING a bill is arrival-gated (see the `else if (appointment.ArrivedAt
        // != null)` branch below) — a not-yet-arrived edit must not spontaneously
        // bill a potential no-show. But reconciling an invoice that ALREADY EXISTS
        // is NOT gated on arrival: existence of the invoice means billing is
        // already active for this visit (e.g. GenerateInvoiceCommand can create one
        // without the appointment ever passing through the arrival status
        // transition), and GenerateInvoiceCommand's own contract assumes THIS
        // reconciler folds in any service added afterwards "the next time the
        // appointment is edited for any reason" — not conditionally on arrival.
        // Gating this on ArrivedAt left an already-billed visit's invoice frozen
        // at its old total when a service was added post-hoc, so the next payment
        // collected against the (stale, too-low) TotalAmount got misclassified as
        // an overpayment/advance instead of being applied to the real balance.
        //
        // Exception: a CANCELLED invoice (ReviewApprovalCommand.
        // ApplyCancelAppointmentAsync deliberately keeps a refunded invoice VISIBLE
        // at net ₹0 for audit — DeletedAt stays null, only Status flips) is a closed
        // record and must never be reconciled back to a live-looking total by a
        // later edit. See the `invoice.Status != "CANCELLED"` guard below.
        var invoice = await _context.Invoices
            .Include(i => i.Items)
            .FirstOrDefaultAsync(i => i.AppointmentId == request.AppointmentId && i.DeletedAt == null, cancellationToken);

        if (invoice != null && invoice.Status != "CANCELLED")
        {
            if (dateChanged)
            {
                // Review B13: the bill's issue date (CreatedAt) stays as issued; only the
                // service date follows the visit.
                // ServiceDate drives GetFinancialMatrixQuery's date filter (the
                // Service Performance tab and friends) — it used to only be set
                // once at invoice creation and never refreshed on a reschedule,
                // so a moved visit's invoice silently stayed under its OLD date
                // in the matrix while every client-side view (which reads the
                // live appointment date) showed it under the new one.
                invoice.ServiceDate = request.DateTime;

                // ReferralCommission.ServiceDate drives its own date filters
                // (GetFinancialMatrixQuery's commissionQuery, and the Referral
                // Hub's client-side "today/past/custom" bucketing via
                // cut.serviceDate) independently of the invoice above — moving
                // the invoice's date without also moving its commission rows
                // left a rescheduled visit's incentive counted under the NEW
                // date on Revenue (invoice-driven) but still under the OLD date
                // on the Referral Hub (commission-driven), the same visit
                // silently disagreeing with itself across the two tabs.
                var rescheduledCommissions = await _context.ReferralCommissions
                    .Where(c => c.AppointmentId == request.AppointmentId && c.DeletedAt == null)
                    .ToListAsync(cancellationToken);
                foreach (var rc in rescheduledCommissions) rc.ServiceDate = request.DateTime;
            }

            // Reconcile the lines and learn how much "free" concession left with
            // any REMOVED free service — so its discount doesn't linger (Gap 3).
            var removedFreeTotal = await ReconcileInvoiceItemsAsync(invoice, liveServices, request, cancellationToken);

            // A removed free line must stop discounting the bill: peel its value
            // out of the centre concession + the headline discount. Without this
            // the stale discount would understate the total and manufacture a
            // phantom overpayment / under-charge the surviving payable services.
            if (removedFreeTotal > 0.009m)
            {
                invoice.CentreDiscount = Math.Max(0, invoice.CentreDiscount - removedFreeTotal);
                invoice.DiscountAmount = Math.Max(0, invoice.DiscountAmount - removedFreeTotal);
            }

            // Total gets recomputed from the line items so the invoice stays
            // consistent with the per-service amounts. Canonical recompute
            // (Common/InvoiceTotals.cs) — this handler never touches
            // AdditionalCharges itself, so pass it through unchanged; the shared
            // helper still folds it into Gross, closing a gap the old inline
            // version here had: an appointment edit used to silently drop any
            // AdditionalCharges already on the invoice (e.g. a night charge added
            // at collection) out of GrossAmount/TotalAmount until the next
            // payment/discount action re-added them.
            InvoiceTotals.RecomputeGross(invoice, invoice.AdditionalCharges);
            InvoiceTotals.ApplyDiscountAndFinalize(invoice, invoice.DiscountAmount);
            invoice.ReferralCutValue = liveServices.Sum(s => s.ReferralCutValue);
            invoice.PatientName = appointment.PatientName ?? invoice.PatientName;
            // Keep the free rollup honest: only a bill whose every surviving line
            // is free is still a "free test".
            invoice.IsFree = invoice.Items.Count > 0 && invoice.Items.All(i => i.IsFree);

            // Re-derive the payment status from the new total so an edit that
            // adds a service to a settled invoice doesn't keep showing "PAID"
            // with an outstanding balance (and removing a service flips a
            // part-paid bill to PAID when it's now fully covered). Mirrors the
            // canonical rule in CollectPaymentCommand.
            {
                // Gap 1 — removing/shrinking a paid service can leave the bill
                // OVERPAID (PaidAmount > TotalAmount). That excess is the patient's
                // money and must be returned, not silently absorbed. The operator
                // chooses how (wallet credit vs cash refund); if they haven't yet,
                // bail WITHOUT persisting so the UI can prompt and re-submit with
                // RefundMode set. (Reuses the same credit ledger as the
                // overpayment + move-to-future flows.)
                var overpay = invoice.PaidAmount - invoice.TotalAmount;
                if (overpay > 0.01m)
                {
                    if (string.IsNullOrWhiteSpace(request.RefundMode))
                    {
                        return new UpdateAppointmentResult
                        {
                            RequiresRefundChoice = true,
                            OverpayAmount = Math.Round(overpay, 2),
                            Message = "Removing these services leaves the bill overpaid — choose how to return the excess."
                        };
                    }

                    await PaymentLedger.RefundAsync(_context, invoice, overpay, request.RefundMode,
                        "Service removed after payment", cancellationToken);
                }

                PaymentLedger.DeriveStatus(invoice);
            }
        }
        else if (invoice == null && appointment.ArrivedAt != null)
        {
            // No live invoice yet, but the patient has ARRIVED — e.g. auto-billing
            // was off at arrival, or billable services were only added now via this
            // edit. Generate the bill (PENDING) so it can be settled. We gate on
            // arrival so a not-yet-arrived (potential no-show) edit still produces
            // no bill here — that case is billed on arrival as usual. Commissions
            // are handled by the arrival-gated reconciliation below.
            //
            // `invoice == null` here specifically (not just "falls through from
            // above") — a CANCELLED invoice (ReviewApprovalCommand.
            // ApplyCancelAppointmentAsync keeps it VISIBLE at net ₹0, DeletedAt
            // still null) must NOT trigger a second bill for the same visit; it
            // stays a closed, refunded record.
            decimal gross = liveServices.Sum(s => s.Amount);
            if (gross > 0)
            {
                var newInvoiceNumber = await InvoiceNumbering.NextAsync(_context, appointment.HospitalId, DateTime.UtcNow, cancellationToken);
                var newInvoice = new Invoice
                {
                    AppointmentId = appointment.AppointmentId,
                    PatientId = appointment.PatientId,
                    PatientName = appointment.PatientName ?? "Unknown",
                    HospitalId = appointment.HospitalId,
                    InvoiceId = newInvoiceNumber,
                    PaidAmount = 0,
                    Status = "PENDING",
                    ReferralCutValue = liveServices.Sum(s => s.ReferralCutValue),
                    CreatedAt = DateTime.UtcNow,
                    ServiceDate = appointment.DateTime,
                };
                foreach (var s in liveServices)
                {
                    newInvoice.Items.Add(new InvoiceItem
                    {
                        Description = s.ServiceName,
                        Amount = s.Amount,
                        Quantity = 1,
                        AppointmentServiceId = s.Id,
                    });
                }
                // Canonical recompute (Common/InvoiceTotals.cs) — a brand-new
                // invoice has no additional charges/discount yet, so Gross ends up
                // exactly the items sum and Total equals Gross, same as before.
                InvoiceTotals.RecomputeGross(newInvoice, 0);
                InvoiceTotals.ApplyDiscountAndFinalize(newInvoice, 0);
                _context.Invoices.Add(newInvoice);
                invoice = newInvoice; // let the commission reconciliation below reference it
            }
        }

        // ── Referral commission reconciliation ────────────────────────────
        // The legacy path (single commission per appointment) is the v1
        // shape. v2 fans out one commission per service line. We keep both
        // working by reconciling against the live service list.
        //
        // Billing-on-arrival: commissions normally only exist once the patient
        // has arrived (UpdateAppointmentStatus generates them then). Editing a
        // not-yet-arrived, not-yet-invoiced appointment must NOT create
        // commissions — otherwise a no-show that was edited would still
        // produce a referral payout. But `invoice != null` also reconciles:
        // GenerateInvoiceCommand can create a real invoice (and its commission
        // row) without the appointment ever passing through arrival, and once
        // that invoice exists a later service edit must keep its commission in
        // sync too — mirrors the same reasoning as the invoice reconciliation
        // gate above.
        if (appointment.ArrivedAt != null || invoice != null)
        {
            // Auto-billing parity: arrival keeps a ₹0 commission row per service
            // when auto-billing is on. The edit reconcile must mirror that so a
            // service edited/added here behaves identically to one present at
            // arrival (otherwise Revenue gets a line but Referral doesn't).
            var autoBilling = await _context.Hospitals
                .Where(h => h.HospitalId == appointment.HospitalId)
                .Select(h => (bool?)h.IsAutoBillingEnabled)
                .FirstOrDefaultAsync(cancellationToken) ?? false;
            await ReconcileReferralCommissionsAsync(appointment, liveServices, request, effectiveReferredBy, invoice?.InvoiceId, autoBilling, originalCuts, cancellationToken);
        }

        // Persist. Everything above was read fresh in THIS handler, so any
        // concurrency conflict here is spurious rather than a real lost-update:
        // it's a concurrent save of the same visit (a double-submit) or a
        // transient-retry that re-ran SaveChanges after the first attempt had
        // already committed (the RowVersion is then stale). The editing user's
        // change should win — the rest of this handler is already last-writer-wins
        // — so refresh the conflicting rows' concurrency tokens and re-save instead
        // of bubbling a 409 the user can do nothing about. Bounded to avoid a loop.
        {
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Review A7: the visit, its bill or one of its scans changed between our
                // read and our save. Forcing our values through ("the editing user wins")
                // undid the other change — a technician's status tick, a scan someone
                // added — so refuse and let the user reload.
                throw new ConflictException(
                    "Someone else changed this visit a moment ago. Reopen it to see their changes, then make yours again.");
            }
        }
        return new UpdateAppointmentResult { Success = true };
    }

    // ─────────────────────────────────────────────────────────────────────
    // Reconcile the AppointmentServices rows against the incoming command.
    // Returns the list of live (non-soft-deleted) rows in insertion order
    // so the caller can derive the "primary" service from index 0.
    // ─────────────────────────────────────────────────────────────────────
    /// <summary>True when the edit leaves the visit's service lines (and their prices and cuts) as they are.</summary>
    public static bool ServicesUnchanged(UpdateAppointmentCommand request, IReadOnlyList<AppointmentService> existing)
    {
        static bool Same(decimal a, decimal b) => Math.Abs(a - b) < 0.005m;
        static string Key(string? s) => (s ?? string.Empty).Trim().ToUpperInvariant();

        if (request.Services is { Count: > 0 } lines)
        {
            if (lines.Count != existing.Count) return false;
            foreach (var line in lines)
            {
                var match = line.Id != null
                    ? existing.FirstOrDefault(e => e.Id == line.Id.Value)
                    : existing.FirstOrDefault(e => Key(e.ServiceName) == Key(line.ServiceName) && Key(e.Modality) == Key(line.Modality));
                if (match == null) return false;
                if (Key(match.ServiceName) != Key(line.ServiceName) || Key(match.Modality) != Key(line.Modality)) return false;
                if (!Same(match.Amount, line.Amount) || !Same(match.ReferralCutValue, line.ReferralCutValue)) return false;
            }
            return true;
        }

        // v1 scalar edit: only the primary line can change.
        var primary = existing.FirstOrDefault();
        if (primary == null) return string.IsNullOrWhiteSpace(request.Service);
        if (!string.IsNullOrWhiteSpace(request.Service) && Key(primary.ServiceName) != Key(request.Service)) return false;
        if (!string.IsNullOrWhiteSpace(request.Modality) && Key(primary.Modality) != Key(request.Modality)) return false;
        if (request.Amount != null && !Same(primary.Amount, request.Amount.Value)) return false;
        if (request.ReferralCutValue != null && !Same(primary.ReferralCutValue, request.ReferralCutValue.Value)) return false;
        return true;
    }

    private async Task<List<AppointmentService>> ReconcileServicesAsync(
        Appointment appointment,
        UpdateAppointmentCommand request,
        List<AppointmentService> existing,
        CancellationToken cancellationToken)
    {
        // Build the canonical incoming-line list. v2 callers send Services
        // directly. v1 callers send only scalars — we synthesise a single
        // line and pin it to the existing "primary" service row (the
        // earliest-created one) so we update in place instead of creating
        // a fresh row + soft-deleting all the others.
        List<AppointmentServiceLine> incoming;
        if (request.Services is { Count: > 0 })
        {
            incoming = request.Services
                .Where(l => !string.IsNullOrWhiteSpace(l.ServiceName) || !string.IsNullOrWhiteSpace(l.Modality))
                .Select(l => new AppointmentServiceLine(
                    ServiceName:      (l.ServiceName ?? string.Empty).Trim(),
                    Modality:         (l.Modality ?? string.Empty).Trim().ToUpperInvariant(),
                    Amount:           l.Amount,
                    ReferralCutValue: l.ReferralCutValue,
                    Id:               l.Id,
                    ServiceChargeId:  l.ServiceChargeId))
                .ToList();
        }
        else
        {
            // v1 path: keep every existing line, but re-stamp the primary
            // one from the scalar fields the v1 client sent.
            var primaryId = existing.FirstOrDefault()?.Id;
            incoming = existing
                .Select(e => new AppointmentServiceLine(
                    ServiceName:      e.Id == primaryId ? (request.Service ?? e.ServiceName) : e.ServiceName,
                    Modality:         e.Id == primaryId ? (request.Modality ?? e.Modality)  : e.Modality,
                    Amount:           e.Id == primaryId ? (request.Amount ?? e.Amount)      : e.Amount,
                    ReferralCutValue: e.Id == primaryId ? (request.ReferralCutValue ?? e.ReferralCutValue) : e.ReferralCutValue,
                    Id:               e.Id,
                    ServiceChargeId:  e.ServiceChargeId))
                .ToList();

            // Edge case: legacy appointment that pre-dates migration 57 and
            // somehow still has no service row. Synthesise one from scalars
            // so the rest of the system has something to attach to.
            if (incoming.Count == 0)
            {
                incoming.Add(new AppointmentServiceLine(
                    ServiceName:      (request.Service ?? string.Empty).Trim(),
                    Modality:         (request.Modality ?? string.Empty).Trim().ToUpperInvariant(),
                    Amount:           request.Amount ?? 0,
                    ReferralCutValue: request.ReferralCutValue ?? 0));
            }
        }

        var existingById = existing.ToDictionary(e => e.Id);

        // Same guard CreateAppointmentCommand/AddBookingServiceCommand/
        // UpsertServiceChargeCommand already enforce at booking time — an
        // edit was the one path that let a service's referral cut end up
        // negative or bigger than its own price, with nothing downstream
        // (invoice totals, commission reconciliation, Service Performance's
        // net yield) expecting that to be possible. Only checked for a NEW
        // line or one whose price/cut actually changed — an untouched
        // existing line that happened to predate this validation must not
        // turn into a permanently un-editable appointment.
        foreach (var badLine in incoming)
        {
            var existingMatch = badLine.Id is { } existingId ? existingById.GetValueOrDefault(existingId) : null;
            var isUnchanged = existingMatch != null
                && existingMatch.Amount == badLine.Amount
                && existingMatch.ReferralCutValue == badLine.ReferralCutValue;
            if (isUnchanged) continue;

            if (badLine.ReferralCutValue < 0 || badLine.ReferralCutValue > badLine.Amount)
            {
                throw new ValidationException(
                    $"The referral cut for '{badLine.ServiceName}' (₹{badLine.ReferralCutValue:0.##}) cannot be negative or exceed its price (₹{badLine.Amount:0.##}).");
            }
        }

        var kept = new HashSet<Guid>();
        var live = new List<AppointmentService>(incoming.Count);

        foreach (var line in incoming)
        {
            if (line.Id is { } id && existingById.TryGetValue(id, out var match))
            {
                // Update existing row in place — preserves its Status, TAT
                // timestamps, and the FK pointers reports / studies /
                // commissions already hold against this Id.
                match.ServiceName      = line.ServiceName;
                match.Modality         = line.Modality;
                match.Amount           = line.Amount;
                match.ReferralCutValue = line.ReferralCutValue;
                match.ServiceChargeId  = line.ServiceChargeId ?? match.ServiceChargeId;
                kept.Add(id);
                live.Add(match);
            }
            else
            {
                var svc = new AppointmentService
                {
                    AppointmentId    = appointment.AppointmentId,
                    ServiceChargeId  = line.ServiceChargeId,
                    ServiceName      = line.ServiceName,
                    Modality         = line.Modality,
                    Amount           = line.Amount,
                    ReferralCutValue = line.ReferralCutValue,
                    Status           = "NOT_STARTED",
                    HospitalId       = appointment.HospitalId
                };
                _context.AppointmentServices.Add(svc);
                live.Add(svc);
            }
        }

        // HARD-DELETE the rows the client dropped (the removed services).
        //
        // The four FKs that point at AppointmentService (InvoiceItem,
        // ReferralCommission, DiagnosticReport, StudyAsset) are all NoAction, so
        // the database REJECTS the delete while any dependent row still exists —
        // we must clear them first. Billing artifacts are safe to remove with the
        // service; clinical artifacts are NOT — a removed service that already has
        // a report or DICOM study would lose that history, so we BLOCK the edit
        // and make the caller deal with the report/scan explicitly.
        var staleServices = existing.Where(s => !kept.Contains(s.Id)).ToList();
        if (staleServices.Count > 0)
        {
            var staleIds = staleServices.Select(s => s.Id).ToList();

            // Guard: refuse to remove a service that has clinical work attached.
            var hasClinicalWork =
                await _context.DiagnosticReports.AnyAsync(
                    r => r.AppointmentServiceId != null && staleIds.Contains(r.AppointmentServiceId.Value), cancellationToken)
                || await _context.StudyAssets.AnyAsync(
                    a => a.AppointmentServiceId != null && staleIds.Contains(a.AppointmentServiceId.Value), cancellationToken);
            if (hasClinicalWork)
                throw new BusinessRuleViolationException(
                    "Cannot remove a service that already has a report or scan attached. " +
                    "Cancel or reassign its report/scan first, then remove the service.");

            // Settle the referral commissions for the removed services (NoAction FK
            // would otherwise block the delete):
            //   • UNPAID → delete with the service (nothing was disbursed).
            //   • PAID   → the referrer already received this cut for a service we're
            //     now removing. Preserve that PAID row for audit (detach it from the
            //     service so the delete can proceed) and book a CLAWBACK — a negative
            //     UNPAID adjustment — so the referrer's ledger nets the cut back out,
            //     recovered from future referrals. The PAID branch is only reachable
            //     once an admin has approved the removal (the inline gate blocks it).
            var staleCommissions = await _context.ReferralCommissions
                .Where(c => c.AppointmentServiceId != null && staleIds.Contains(c.AppointmentServiceId.Value))
                .ToListAsync(cancellationToken);
            var clawbackNow = DateTime.UtcNow;
            foreach (var c in staleCommissions)
            {
                if (string.Equals(c.Status, "PAID", StringComparison.OrdinalIgnoreCase) && c.CommissionAmount != 0)
                {
                    _context.ReferralCommissions.Add(new ReferralCommission
                    {
                        ReferrerId           = c.ReferrerId,
                        ReferrerName         = c.ReferrerName,
                        Modality             = c.Modality,
                        CommissionAmount     = -c.CommissionAmount, // clawback (deficit)
                        Status               = "UNPAID",
                        TransactionDate      = clawbackNow,
                        HospitalId           = appointment.HospitalId,
                        AppointmentId        = appointment.AppointmentId,
                        AppointmentServiceId = null,
                        Remarks              = "Clawback — service removed after commission was paid (admin-approved)",
                        ServiceDate          = c.ServiceDate, // the visit's day, not today (#15)
                        PatientName          = c.PatientName,
                    });
                    c.AppointmentServiceId = null; // detach so the service row can delete; keep the PAID row for audit
                    c.Remarks = (c.Remarks ?? string.Empty) + " [service removed after payment — clawback booked]";
                    c.UpdatedAt = clawbackNow;
                }
                else
                {
                    _context.ReferralCommissions.Remove(c);
                }
            }

            _context.AppointmentServices.RemoveRange(staleServices);
        }

        return live;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Reconcile InvoiceItems against the live service list. We keep
    // existing items where possible (matching by AppointmentServiceId)
    // and add/remove the rest. The Invoice headline totals are recomputed
    // by the caller from the resulting Items collection.
    // ─────────────────────────────────────────────────────────────────────
    // Returns the gross value of any REMOVED line items that were marked FREE,
    // so the caller can peel that concession back out of the invoice discount.
    private async Task<decimal> ReconcileInvoiceItemsAsync(
        Invoice invoice,
        List<AppointmentService> liveServices,
        UpdateAppointmentCommand request,
        CancellationToken cancellationToken)
    {
        var itemsByServiceId = invoice.Items
            .Where(i => i.AppointmentServiceId.HasValue)
            .ToDictionary(i => i.AppointmentServiceId!.Value);

        // Only treat an item as a genuine legacy/freeform orphan if it was ALREADY
        // unlinked before this request touched anything. By this point
        // ReconcileServicesAsync (called first) may already have marked a removed
        // service's AppointmentService row Deleted — EF's own client-side fixup
        // then silently nulls AppointmentServiceId on any tracked InvoiceItem that
        // pointed at it, in memory, well before SaveChanges runs. Reading
        // invoice.Items directly here can't tell "always had no service link"
        // apart from "just lost its link because its service is being removed in
        // THIS SAME edit" — an AsNoTracking query is untouched by that in-memory
        // fixup and reflects only what's actually persisted, so it's unaffected by
        // ReconcileServicesAsync's not-yet-saved change.
        var trueOrphanId = liveServices.Count == 1
            ? await _context.Invoices.AsNoTracking()
                .Where(i => i.Id == invoice.Id)
                .SelectMany(i => i.Items)
                .Where(i => i.AppointmentServiceId == null)
                .Select(i => (Guid?)i.Id)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        var orphanLegacyItem = trueOrphanId.HasValue
            ? invoice.Items.FirstOrDefault(i => i.Id == trueOrphanId.Value)
            : null;

        var keep = new HashSet<Guid>();
        foreach (var svc in liveServices)
        {
            if (itemsByServiceId.TryGetValue(svc.Id, out var existingItem))
            {
                existingItem.Description = svc.ServiceName;
                existingItem.Amount      = svc.Amount;
                existingItem.Quantity    = 1;
                keep.Add(existingItem.Id);
                continue;
            }

            // Pre-migration invoice that still has its unattached "single
            // service" item — adopt it for the primary service so we don't
            // accidentally double-bill.
            if (orphanLegacyItem != null)
            {
                orphanLegacyItem.Description           = svc.ServiceName;
                orphanLegacyItem.Amount                = svc.Amount;
                orphanLegacyItem.Quantity              = 1;
                orphanLegacyItem.AppointmentServiceId  = svc.Id;
                keep.Add(orphanLegacyItem.Id);
                orphanLegacyItem = null;
                continue;
            }

            var newItem = new InvoiceItem
            {
                InvoiceId             = invoice.Id,
                Description           = svc.ServiceName,
                Amount                = svc.Amount,
                Quantity              = 1,
                AppointmentServiceId  = svc.Id
            };
            invoice.Items.Add(newItem);
            // invoice.Items.Add() alone doesn't reliably register a brand-new
            // InvoiceItem as Added — its Id is already a non-default Guid
            // (set at construction, not by EF), so relationship fixup can track
            // it as Modified instead of Added. SaveChanges then issues an UPDATE
            // against a row that was never inserted, matching zero rows — which
            // throws a concurrency exception that this handler's own retry loop
            // (below, in Handle()) treats as "someone else deleted this row" and
            // silently DETACHES, dropping the new line item with no error at
            // all. Explicit state avoids relying on fixup guessing right.
            _context.Entry(newItem).State = Microsoft.EntityFrameworkCore.EntityState.Added;
            keep.Add(newItem.Id);
        }

        // Drop anything we didn't keep. These are items for services the
        // client removed from the visit during this edit. Tally the FREE ones so
        // the caller can remove their concession from the discount (Gap 3).
        var stale = invoice.Items.Where(i => !keep.Contains(i.Id)).ToList();
        decimal removedFreeTotal = 0;
        foreach (var s in stale)
        {
            if (s.IsFree) removedFreeTotal += s.Amount * s.Quantity;
            invoice.Items.Remove(s);
            // Explicitly mark for deletion to avoid orphans or EF tracking bugs
            // since InvoiceItem is a standard HasOne/WithMany entity.
            _context.Entry(s).State = Microsoft.EntityFrameworkCore.EntityState.Deleted;
        }
        return removedFreeTotal;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Reconcile ReferralCommission rows against the live service list. One
    // commission per service line with a positive cut. v1-only payloads
    // (no Services list) still take the legacy single-commission path so
    // we don't accidentally fan out a single-service edit.
    // ─────────────────────────────────────────────────────────────────────
    private async Task ReconcileReferralCommissionsAsync(
        Appointment appointment,
        List<AppointmentService> liveServices,
        UpdateAppointmentCommand request,
        string effectiveReferredBy,
        string? invoiceDisplayId,
        bool isAutoBillingEnabled,
        IReadOnlyDictionary<Guid, decimal> originalCuts,
        CancellationToken cancellationToken)
    {
        // Review R1: an edit used to reset every unpaid commission to the catalogue
        // cut, undoing referrer-discount deductions, deficits and free-test forfeits
        // (and reviving cancelled rows at full value). Now an existing commission
        // only moves by the CHANGE in the line's cut, and a cancelled one is revived
        // only when the operator actually set a new cut in this edit.

        // Load EVERY commission for this visit, INCLUDING tombstones — so a row
        // that was soft-deleted by an earlier edit can be revived (DeletedAt
        // cleared) when its service is live again, instead of staying invisible
        // in the Referral Hub (which filters DeletedAt == null).
        var allCommissions = await _context.ReferralCommissions
            .Where(c => c.AppointmentId == request.AppointmentId)
            .ToListAsync(cancellationToken);

        // SETTLED HISTORY the reconciler must never touch: a PAID payout (real
        // money disbursed) and the clawback/detached rows booked when a paid
        // service was removed under admin approval (see ReconcileServicesAsync).
        // Leaving them in the reconcile set would let the orphan-adoption + the
        // end-of-method tombstone loop zero or re-point them, erasing the deficit.
        bool IsSettledHistory(ReferralCommission c) =>
            string.Equals(c.Status, "PAID", StringComparison.OrdinalIgnoreCase)
            || (c.Remarks != null && c.Remarks.Contains("Clawback", StringComparison.OrdinalIgnoreCase))
            || (c.Remarks != null && c.Remarks.Contains("service removed after payment", StringComparison.OrdinalIgnoreCase));
        var commissions = allCommissions.Where(c => !IsSettledHistory(c)).ToList();
        var paidServiceIds = allCommissions
            .Where(c => string.Equals(c.Status, "PAID", StringComparison.OrdinalIgnoreCase)
                     && c.AppointmentServiceId.HasValue
                     && c.DeletedAt == null)
            .Select(c => c.AppointmentServiceId!.Value)
            .ToHashSet();

        // No referrer (or a "Self" / walk-in referral) ⇒ wipe any existing
        // commissions to zero (preserves audit trail) and we're done — Self pays
        // no commission, the centre keeps the whole fee.
        // effectiveReferredBy is the referrer we're allowed to apply — it equals
        // the edit's value normally, but stays the ORIGINAL when a paid
        // appointment's referrer change was locked (approval-gated, Scenario 05).
        if (string.IsNullOrEmpty(effectiveReferredBy) ||
            string.Equals(effectiveReferredBy.Trim(), "Self", StringComparison.OrdinalIgnoreCase))
        {
            // Self / walk-in pays no commission — drop the rows from the ledger
            // (tombstone), don't leave visible ₹0 entries.
            var nowSelf = DateTime.UtcNow;
            appointment.ReferrerId = null;
            foreach (var c in commissions)
            {
                c.CommissionAmount = 0;
                c.Status = "Cancelled";
                if (c.DeletedAt == null) { c.DeletedAt = nowSelf; c.UpdatedAt = nowSelf; }
            }
            return;
        }

        // Resolve referrer (create on first use).
        var searchName = effectiveReferredBy.Trim();
        // Same resolver as booking (#13/#25): the visit's partner id first, then the name.
        // A visit already pointing at a live partner keeps that exact record (a merged
        // duplicate is not churned onto its primary by an unrelated edit).
        var referrer = appointment.ReferrerId.HasValue
            ? await _context.Referrers.FirstOrDefaultAsync(r => r.ReferrerId == appointment.ReferrerId.Value
                                                                && r.HospitalId == appointment.HospitalId && r.DeletedAt == null, cancellationToken)
            : null;
        referrer ??= await ReferrerResolver.ResolveAsync(_context, appointment.HospitalId, null, searchName, null, cancellationToken);
        if (referrer == null)
        {
            referrer = new Referrer
            {
                Name = NameNormalizer.Upper(searchName),
                Contact = string.Empty,
                Address = string.Empty,
                HospitalId = appointment.HospitalId
            };
            _context.Referrers.Add(referrer);
        }

        // Stamp the visit with the partner's id (first-use creation lands here).
        appointment.ReferrerId = referrer.ReferrerId;

        // Keep the referral source profile in sync with what the edit sent
        // (payee-first model — same behaviour as booking). The type is only
        // updated when the edit explicitly specified it; profile fields are
        // only overwritten when a non-blank value arrived, so an empty edit
        // field never wipes a saved profile.
        string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (request.ReferrerIsDoctor.HasValue)
        {
            referrer.IsDoctor = request.ReferrerIsDoctor.Value;
            referrer.SupportedByDoctor = request.ReferrerIsDoctor.Value
                ? null
                : (Clean(request.ReferrerSupportedByDoctor) ?? referrer.SupportedByDoctor);

            // Per-appointment supporting doctor: a doctor referral clears it; an
            // agent referral stamps THIS visit's chosen doctor (so the same agent
            // can refer for different doctors on different appointments).
            appointment.SupportedByDoctor = request.ReferrerIsDoctor.Value
                ? null
                : (Clean(request.ReferrerSupportedByDoctor) ?? appointment.SupportedByDoctor);
        }
        referrer.Email     = Clean(request.ReferrerEmail)     ?? referrer.Email;
        referrer.Specialty = Clean(request.ReferrerSpecialty) ?? referrer.Specialty;
        referrer.Degree    = Clean(request.ReferrerDegree)    ?? referrer.Degree;
        referrer.Address   = Clean(request.ReferrerAddress)   ?? referrer.Address;

        // Keep the payee's contact fresh too (doctor or agent). Normalise to a
        // 10-digit local number the same way booking does; only overwrite when
        // a non-blank value arrived so an empty edit never wipes a saved number.
        var contactDigits = Clean(request.ReferredContact);
        if (contactDigits != null)
        {
            contactDigits = new string(contactDigits.Where(char.IsDigit).ToArray());
            if (contactDigits.StartsWith("91") && contactDigits.Length == 12) contactDigits = contactDigits.Substring(2);
            else if (contactDigits.StartsWith("0") && contactDigits.Length == 11) contactDigits = contactDigits.Substring(1);
            if (contactDigits.Length > 0) referrer.Contact = contactDigits;
        }

        // Agent payee → ensure the supporting doctor is also a partner doctor,
        // so the profile is stored once and the name is auto-selectable later.
        var isAgentEdit = request.ReferrerIsDoctor.HasValue && !request.ReferrerIsDoctor.Value;
        var supportName = Clean(request.ReferrerSupportedByDoctor);
        if (isAgentEdit && supportName != null)
        {
            var supportDoc = await _context.Referrers
                .FirstOrDefaultAsync(r => r.Name.ToLower() == supportName.ToLower() && r.HospitalId == appointment.HospitalId, cancellationToken);
            if (supportDoc == null)
            {
                supportDoc = new Referrer
                {
                    Name = supportName,
                    Contact = string.Empty,
                    Address = string.Empty,
                    HospitalId = appointment.HospitalId,
                    IsDoctor = true,
                };
                _context.Referrers.Add(supportDoc);
            }
            supportDoc.IsDoctor  = true;
            supportDoc.Specialty = Clean(request.ReferrerSupportedSpecialty) ?? supportDoc.Specialty;
            supportDoc.Degree    = Clean(request.ReferrerSupportedDegree)    ?? supportDoc.Degree;
        }

        bool isMultiServiceEdit = request.Services is { Count: > 0 };

        if (!isMultiServiceEdit)
        {
            // v1 path: one commission per appointment. Preserve the legacy
            // single-row shape so existing UI/reports don't see a sudden
            // explosion of commission rows for what's still semantically
            // a single-service edit.
            var primaryLine = liveServices.FirstOrDefault();
            decimal finalCut = request.ReferralCutValue ?? primaryLine?.ReferralCutValue ?? 0;
            var existing = commissions.FirstOrDefault();
            if (existing != null)
            {
                var hadCut = primaryLine != null && originalCuts.TryGetValue(primaryLine.Id, out var oldCut1) ? oldCut1 : (decimal?)null;
                var cutDelta = hadCut.HasValue ? finalCut - hadCut.Value : (decimal?)null;
                if (cutDelta is null)
                    existing.CommissionAmount = finalCut;                 // no history to keep
                else if (Math.Abs(cutDelta.Value) >= 0.005m)
                {
                    if (existing.DeletedAt != null || string.Equals(existing.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        existing.CommissionAmount = finalCut;             // operator set a new cut: start again
                        existing.DeletedAt = null;
                        existing.Status = "UNPAID";
                    }
                    else existing.CommissionAmount += cutDelta.Value;     // keep earlier adjustments
                }
                // else: cut unchanged — amount, status and tombstone stay as they are.
                existing.Modality         = request.Modality;
                existing.ReferrerId       = referrer.ReferrerId;
                existing.ReferrerName     = referrer.Name ?? effectiveReferredBy;
                if (appointment.DateTime != existing.TransactionDate)
                {
                    existing.TransactionDate = request.DateTime;
                }
                // Pin to the primary service so the dashboard breaks down
                // legacy edits by modality correctly.
                existing.AppointmentServiceId = liveServices.FirstOrDefault()?.Id;
            }
            else if (finalCut > 0)
            {
                _context.ReferralCommissions.Add(new ReferralCommission
                {
                    ReferrerId           = referrer.ReferrerId,
                    ReferrerName         = referrer.Name ?? effectiveReferredBy,
                    Modality             = request.Modality,
                    CommissionAmount     = finalCut,
                    Status               = "UNPAID",
                    TransactionDate      = DateTime.UtcNow,
                    HospitalId           = appointment.HospitalId,
                    AppointmentId        = appointment.AppointmentId,
                    AppointmentServiceId = liveServices.FirstOrDefault()?.Id,
                    ServiceDate          = appointment.DateTime, // #15
                });
            }
            return;
        }

        // v2 path: reconcile one commission per service. Match by
        // AppointmentServiceId (preferring a LIVE row over a tombstone), then
        // fall back to adopting an existing orphan commission row.
        var commissionsByServiceId = commissions
            .Where(c => c.AppointmentServiceId.HasValue)
            .GroupBy(c => c.AppointmentServiceId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.DeletedAt.HasValue).First());

        // An "orphan" (no AppointmentServiceId) is typically the single aggregate
        // commission GenerateInvoiceCommand books for a manually-invoiced visit
        // (auto-billing off) — there's no per-service split to begin with. Only
        // auto-adopt it into a service below when there's exactly ONE live
        // service, i.e. the target is unambiguous. With two or more live
        // services there's no principled way to know which one (or what split)
        // the aggregate amount actually belongs to — whichever line happened to
        // be first in the request's Services array would silently claim the
        // whole thing, and every sibling service on the same visit would show
        // no commission at all. Leaving the orphan untouched here is honest
        // about the ambiguity instead of guessing.
        var orphan = liveServices.Count == 1
            ? commissions.FirstOrDefault(c => c.AppointmentServiceId == null && c.DeletedAt == null)
            : null;
        var keep   = new HashSet<Guid>();
        var touchedReferrers = new HashSet<Guid> { referrer.ReferrerId };
        var now = DateTime.UtcNow;

        foreach (var svc in liveServices)
        {
            // Paid commissions are immutable settlement history. They must not
            // be reconsidered as "missing" rows or an edit would append a second
            // unpaid commission for the same service.
            if (paidServiceIds.Contains(svc.Id)) continue;

            // A row should exist when the line earns a cut, OR auto-billing keeps
            // a ₹0 row (mirrors arrival in UpdateAppointmentStatus so an edited /
            // added service behaves identically to one present at arrival).
            var shouldHaveRow = svc.ReferralCutValue > 0 || isAutoBillingEnabled;

            ReferralCommission? existing = null;
            if (commissionsByServiceId.TryGetValue(svc.Id, out var byId)) existing = byId;
            else if (orphan != null) { existing = orphan; orphan = null; }

            if (existing != null)
            {
                existing.ReferrerId           = referrer.ReferrerId;
                existing.ReferrerName         = referrer.Name ?? effectiveReferredBy;
                existing.Modality             = svc.Modality;
                existing.AppointmentServiceId = svc.Id;
                if (!string.IsNullOrEmpty(invoiceDisplayId)) existing.ReferenceNumber = invoiceDisplayId;
                existing.UpdatedAt = now;
                touchedReferrers.Add(existing.ReferrerId);

                var wasCancelled = existing.DeletedAt != null
                                   || string.Equals(existing.Status, "Cancelled", StringComparison.OrdinalIgnoreCase);
                decimal? cutDelta = originalCuts.TryGetValue(svc.Id, out var oldCut)
                    ? svc.ReferralCutValue - oldCut
                    : null; // a line new in this edit adopting an orphan row
                var cutChanged = cutDelta is null || Math.Abs(cutDelta.Value) >= 0.005m;

                if (!cutChanged)
                {
                    // Same cut as before: leave amount, status and tombstone alone, so
                    // discount deductions, deficits and forfeited cuts survive the edit.
                }
                else if (svc.ReferralCutValue <= 0 && !isAutoBillingEnabled)
                {
                    // The cut was taken off this line → drop it from the ledger,
                    // but never erase a deficit (negative) still to be recovered.
                    if (existing.CommissionAmount >= 0)
                    {
                        existing.CommissionAmount = 0;
                        existing.Status = "Cancelled";
                        existing.DeletedAt ??= now;
                    }
                }
                else if (wasCancelled || cutDelta is null)
                {
                    // A new cut was set: the row starts again at that cut.
                    existing.CommissionAmount = svc.ReferralCutValue;
                    existing.DeletedAt = null;
                    existing.Status = "UNPAID";
                }
                else
                {
                    // Live row: move it by the change in the cut, keeping earlier adjustments.
                    existing.CommissionAmount += cutDelta!.Value;
                }
                keep.Add(existing.Id);
                continue;
            }

            if (!shouldHaveRow) continue; // nothing to track for this line

            var newCommission = new ReferralCommission
            {
                ReferrerId           = referrer.ReferrerId,
                ReferrerName         = referrer.Name ?? effectiveReferredBy,
                Modality             = svc.Modality,
                CommissionAmount     = svc.ReferralCutValue,
                Status               = "UNPAID",
                TransactionDate      = now,
                HospitalId           = appointment.HospitalId,
                AppointmentId        = appointment.AppointmentId,
                AppointmentServiceId = svc.Id,
                ReferenceNumber      = invoiceDisplayId,
                ServiceDate          = appointment.DateTime, // #15: a scan added later still belongs to the visit's day
            };
            _context.ReferralCommissions.Add(newCommission);
            keep.Add(newCommission.Id);
        }

        // Tombstone every commission that no longer maps to a live service
        // (removed services AND any leftover orphan), so the referrer is credited
        // ONLY for the services CURRENTLY on the visit. Soft-delete (not hard) for
        // audit + so the offline sync applies the tombstone to the local cache.
        foreach (var c in commissions)
        {
            if (keep.Contains(c.Id)) continue;
            c.CommissionAmount = 0;
            c.Status = "Cancelled";
            if (c.DeletedAt == null)
            {
                c.DeletedAt = now;
                c.UpdatedAt = now;
            }
        }

        // NOTE: the per-row AccumulatedTotal running column isn't recomputed here
        // (it never was on edit). The Referral Hub aggregates from CommissionAmount
        // — the source of truth this method now keeps correct. AccumulatedTotal is
        // re-derived when commissions are next recorded/paid.
    }
}
