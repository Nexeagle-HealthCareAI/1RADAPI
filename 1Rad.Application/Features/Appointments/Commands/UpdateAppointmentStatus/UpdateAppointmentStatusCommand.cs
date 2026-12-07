using _1Rad.Application.Common;
using _1Rad.Application.Interfaces;
using _1Rad.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace _1Rad.Application.Features.Appointments.Commands.UpdateAppointmentStatus;

public class UpdateAppointmentStatusResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool NotAllowed { get; set; }
    // True when the action is blocked only because admin sign-off is required
    // (a PAID appointment cancellation) — the UI offers to submit an approval
    // request rather than showing a dead-end lock.
    public bool RequiresApproval { get; set; }
    // The appointment's daily token (assigned on arrival). Returned so the board
    // can show the number the instant the patient is marked arrived, without
    // waiting for the next delta sync to land. Null until the patient arrives.
    public int? DailyTokenNumber { get; set; }
}

public record UpdateAppointmentStatusCommand(Guid AppointmentId, string Status) : IRequest<UpdateAppointmentStatusResult>;

public class UpdateAppointmentStatusCommandHandler : IRequestHandler<UpdateAppointmentStatusCommand, UpdateAppointmentStatusResult>
{
    private readonly IApplicationDbContext _context;

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOOKED", "CONFIRMED", "IN_PROGRESS", "SCANNED", "COMPLETED",
        "REPORTING", "REPORTED", "DELIVERED", "CANCELLED"
    };

    private static readonly Dictionary<string, HashSet<string>> AllowedTransitions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BOOKED"] = new(StringComparer.OrdinalIgnoreCase) { "CONFIRMED", "CANCELLED" },
        ["CONFIRMED"] = new(StringComparer.OrdinalIgnoreCase) { "IN_PROGRESS", "SCANNED", "COMPLETED", "REPORTING", "REPORTED", "DELIVERED", "CANCELLED" },
        ["IN_PROGRESS"] = new(StringComparer.OrdinalIgnoreCase) { "SCANNED", "COMPLETED", "REPORTING", "REPORTED", "DELIVERED", "CANCELLED" },
        ["SCANNED"] = new(StringComparer.OrdinalIgnoreCase) { "COMPLETED", "REPORTING", "REPORTED", "DELIVERED", "CANCELLED" },
        ["COMPLETED"] = new(StringComparer.OrdinalIgnoreCase) { "REPORTING", "REPORTED", "DELIVERED", "CANCELLED" },
        ["REPORTING"] = new(StringComparer.OrdinalIgnoreCase) { "REPORTED", "DELIVERED" },
        ["REPORTED"] = new(StringComparer.OrdinalIgnoreCase) { "DELIVERED" },
        ["DELIVERED"] = new(StringComparer.OrdinalIgnoreCase),
        ["CANCELLED"] = new(StringComparer.OrdinalIgnoreCase),
    };

    public UpdateAppointmentStatusCommandHandler(IApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<UpdateAppointmentStatusResult> Handle(UpdateAppointmentStatusCommand request, CancellationToken cancellationToken)
    {
        var appointment = await _context.Appointments
            .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId, cancellationToken);

        if (appointment == null)
        {
            return new UpdateAppointmentStatusResult { Success = false, Message = "Appointment not found." };
        }

        var newStatus = CanonicalStatus(request.Status);
        if (!ValidStatuses.Contains(newStatus))
        {
            return new UpdateAppointmentStatusResult
            {
                Success = false,
                NotAllowed = true,
                Message = $"Unknown appointment status '{request.Status}'."
            };
        }

        var currentStatus = CanonicalStatus(appointment.Status);
        if (!string.Equals(currentStatus, newStatus, StringComparison.OrdinalIgnoreCase)
            && (!AllowedTransitions.TryGetValue(currentStatus, out var allowed) || !allowed.Contains(newStatus)))
        {
            return new UpdateAppointmentStatusResult
            {
                Success = true,
                NotAllowed = true,
                Message = $"Cannot change an appointment from {currentStatus} to {newStatus}."
            };
        }

        // Arrival gate: a study can't be advanced (scanning, reporting, etc.)
        // until the patient has actually arrived. Only marking the patient
        // arrived (CONFIRMED) and cancelling are allowed before that — so the
        // technician/doctor boards can't move a no-show through the workflow.
        var ADVANCE_STATUSES = new[] { "IN_PROGRESS", "SCANNED", "REPORTING", "REPORTED", "DELIVERED", "COMPLETED" };
        if (ADVANCE_STATUSES.Contains(newStatus))
        {
            var curStatus = (appointment.Status ?? string.Empty).ToLowerInvariant();
            var notArrivedYet = appointment.ArrivedAt == null &&
                (curStatus == string.Empty || curStatus == "scheduled" || curStatus == "booked" || curStatus == "future");
            if (notArrivedYet)
            {
                return new UpdateAppointmentStatusResult
                {
                    Success = true,
                    NotAllowed = true,
                    Message = "The patient has not arrived yet. Mark the patient as arrived before updating the study status."
                };
            }
        }

        if (newStatus == "CANCELLED")
        {
            // Enforce validation: Check if study is currently being reported or already finalized
            var isReportingOrFinalized = appointment.Status == "REPORTING" || appointment.Status == "REPORTED" || appointment.Status == "DELIVERED";
            if (isReportingOrFinalized)
            {
                return new UpdateAppointmentStatusResult
                {
                    Success = true,
                    NotAllowed = true,
                    Message = "The study is currently in reporting or has already been reported. You cannot cancel this appointment."
                };
            }

            // Enforce validation: Enforce that an appointment can ONLY be cancelled if no payments have been collected
            var hasPayments = await AppointmentPaymentGuard.HasCollectedPayment(_context, request.AppointmentId, cancellationToken);

            // A referral commission can be marked PAID independently of (even
            // before) the patient's invoice being settled — UpdateReferralCommissionStatusCommand
            // has no invoice-payment cross-check — so hasPayments alone isn't a
            // reliable signal that nothing has actually been disbursed. Below,
            // the direct-cancel path zeroes and soft-deletes every commission
            // for this appointment with no clawback; doing that to an already-PAID
            // row would silently erase the record that real money left the
            // building. Route through approval instead, which already books a
            // proper clawback (ReviewApprovalCommand.ApplyCancelAppointmentAsync).
            var hasPaidCommission = await _context.ReferralCommissions
                .AnyAsync(c => c.AppointmentId == request.AppointmentId && c.DeletedAt == null
                             && c.Status == "PAID" && c.CommissionAmount > 0, cancellationToken);

            if (hasPayments || hasPaidCommission)
            {
                return new UpdateAppointmentStatusResult
                {
                    Success = true,
                    NotAllowed = true,
                    RequiresApproval = true,
                    Message = hasPaidCommission && !hasPayments
                        ? "A referral commission for this appointment has already been paid out. Cancelling it needs admin approval."
                        : "Payment has already been collected for this appointment. Cancelling it needs admin approval."
                };
            }

            var hospitalId = appointment.HospitalId;
            var cancelNow = DateTime.UtcNow;

            // 1. Mark the related bills CANCELLED and keep them on record (Dec 2026).
            //    They used to be soft-deleted, which took the bill out of every list and
            //    left a gap in the bill numbers with nothing to explain it. No money has
            //    been taken on them (checked above), so they are simply voided to ₹0 —
            //    the same shape the approval path leaves a cancelled paid bill in
            //    (ReviewApprovalCommand.ApplyCancelAppointmentAsync).
            var invoices = await _context.Invoices
                .Where(i => i.AppointmentId == request.AppointmentId && i.HospitalId == hospitalId && i.DeletedAt == null)
                .ToListAsync(cancellationToken);

            var invoiceDisplayIds = invoices.Select(i => i.InvoiceId).ToList();
            foreach (var invoice in invoices)
            {
                invoice.Status = "CANCELLED";
                invoice.PaidAmount = 0;
                invoice.PaidAt = null;
                invoice.DiscountAmount = invoice.GrossAmount; // fully voided → net 0
                invoice.TotalAmount = 0;
                invoice.UpdatedAt = cancelNow;
            }

            // 2. SOFT-delete the associated referral commissions (same tombstone
            //    reasoning — otherwise the Referral Hub keeps showing them) and
            //    zero the amount so any aggregate that ignores the tombstone
            //    still nets to nothing.
            var commissions = await _context.ReferralCommissions
                .Where(c => (c.AppointmentId == request.AppointmentId ||
                             (c.ReferenceNumber != null && invoiceDisplayIds.Contains(c.ReferenceNumber))) &&
                            c.HospitalId == hospitalId && c.DeletedAt == null)
                .ToListAsync(cancellationToken);

            var referrersToRecalculate = commissions.Select(c => c.ReferrerId).Distinct().ToList();
            foreach (var c in commissions)
            {
                c.DeletedAt = cancelNow;
                c.UpdatedAt = cancelNow;
                c.CommissionAmount = 0;
            }

            // The status goes in the SAME save as the bill and commission removal
            // (review A15): a failed save used to leave a live visit with no bill,
            // which the next arrival then re-billed. The later save only refreshes
            // derived running totals.
            appointment.Status = newStatus;
            appointment.UpdatedAt = cancelNow;
            await _context.SaveChangesAsync(cancellationToken);

            // 3. Recompute accumulated totals for affected referrers over their
            //    LIVE (non-deleted) commissions so the ledger doesn't drift.
            foreach (var referrerId in referrersToRecalculate)
            {
                await ReferralLedger.RecomputeAccumulatedTotal(_context, referrerId, hospitalId, cancellationToken);
            }

            if (referrersToRecalculate.Any())
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        // Turnaround-time milestones — set only on the FIRST transition into
        // each status. The null-guard means a status correction (e.g. tech
        // bumps back to CONFIRMED) doesn't reset the arrival clock, and a
        // double-click of "Mark Arrived" doesn't move the timestamp forward.
        // UtcNow keeps the DB timezone-clean; the frontend renders in
        // Asia/Kolkata like the rest of the app.
        var nowUtc = DateTime.UtcNow;
        if (newStatus == "CONFIRMED"   && appointment.ArrivedAt     == null) appointment.ArrivedAt     = nowUtc;
        if (newStatus == "IN_PROGRESS" && appointment.ScanStartedAt == null) appointment.ScanStartedAt = nowUtc;

        // Visit-level SCANNED / REPORTED / DELIVERED (review A5): stamp the visit's
        // milestones and bring its live service lines along, so the overdue bell and
        // the Operations board see the same state as the Appointment board.
        if (newStatus is "SCANNED" or "COMPLETED" or "REPORTING" or "REPORTED" or "DELIVERED")
        {
            appointment.ScanStartedAt ??= nowUtc;
            appointment.ScannedAt ??= nowUtc;
            if (newStatus == "DELIVERED") appointment.DeliveredAt ??= nowUtc;

            var lines = await _context.AppointmentServices
                .Where(s => s.AppointmentId == appointment.AppointmentId && s.DeletedAt == null)
                .ToListAsync(cancellationToken);
            var target = newStatus is "DELIVERED" ? "DELIVERED" : newStatus is "REPORTED" ? "REPORTED" : "SCANNED";
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["NOT_STARTED"] = 0, ["IN_PROGRESS"] = 1, ["IN_MID"] = 2, ["SCANNED"] = 3, ["REPORTED"] = 4, ["DELIVERED"] = 5,
            };
            foreach (var line in lines)
            {
                if (string.Equals(line.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
                line.ScanStartedAt ??= nowUtc;
                line.ScanCompletedAt ??= nowUtc;
                if (target is "REPORTED" or "DELIVERED") line.ReportedAt ??= nowUtc;
                if (target == "DELIVERED") line.DeliveredAt ??= nowUtc;
                var current = rank.TryGetValue(line.Status ?? "NOT_STARTED", out var r) ? r : 0;
                if (current < rank[target]) line.Status = target;
                line.UpdatedAt = nowUtc;
            }
        }

        // Generate the daily token on ARRIVAL (first time the patient is marked
        // CONFIRMED / arrived), not at booking — so the number reflects who
        // actually showed up first, in order. Only assign once; a re-confirm or
        // a status correction never re-issues or changes an existing token.
        // The atomic counter (seeded from the current max) guarantees the number
        // is unique for the hospital + day, even with several front desks
        // marking arrivals at the same moment.
        if (newStatus == "CONFIRMED" && !appointment.DailyTokenNumber.HasValue)
        {
            var tokenDate = appointment.DateTime.Date;
            var maxToken = await _context.Appointments
                .Where(a => a.HospitalId == appointment.HospitalId && a.DateTime.Date == tokenDate)
                .MaxAsync(a => (int?)a.DailyTokenNumber, cancellationToken) ?? 0;
            appointment.DailyTokenNumber = await _context.NextSequenceValueAsync(
                appointment.HospitalId,
                $"APPOINTMENT_TOKEN_{tokenDate:yyyy-MM-dd}",
                maxToken + 1,
                cancellationToken);
        }

        // Billing + referral commissions are generated on ARRIVAL — the first
        // time the patient is marked CONFIRMED — not at booking. A no-show is
        // therefore never billed and never pays a referral cut.
        if (newStatus == "CONFIRMED")
        {
            await GenerateBillingOnArrivalAsync(appointment, cancellationToken);
        }

        // Normalize to uppercase to match backend-set statuses (REPORTED, SCANNED, IN_PROGRESS, etc.)
        appointment.Status = newStatus;
        await _context.SaveChangesAsync(cancellationToken);

        return new UpdateAppointmentStatusResult { Success = true, DailyTokenNumber = appointment.DailyTokenNumber };
    }

    private static string CanonicalStatus(string? status)
    {
        var normalized = (status ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "" or "SCHEDULED" or "FUTURE" or "NOT_STARTED" => "BOOKED",
            _ => normalized,
        };
    }

    // Generate the visit's Invoice (when auto-billing is on) and the per-service
    // referral commissions, from the appointment's current service lines. Mirrors
    // the logic that used to run at booking. Idempotent: a re-confirm or status
    // correction never double-bills, because we bail if a live invoice or any
    // live commission already exists for this appointment.
    private async Task GenerateBillingOnArrivalAsync(Appointment appointment, CancellationToken ct)
    {
        // The bill and the commissions are generated independently (review B22):
        // a commission recorded early used to stop the bill from ever being made.
        var alreadyBilled = await _context.Invoices
            .AnyAsync(i => i.AppointmentId == appointment.AppointmentId && i.DeletedAt == null, ct);
        var alreadyCommissioned = await _context.ReferralCommissions
            .AnyAsync(c => c.AppointmentId == appointment.AppointmentId && c.DeletedAt == null, ct);
        if (alreadyBilled && alreadyCommissioned) return;

        // A line cancelled before arrival is neither billed nor commissioned (review A6).
        var services = await _context.AppointmentServices
            .Where(s => s.AppointmentId == appointment.AppointmentId && s.DeletedAt == null && s.Status != "CANCELLED")
            .OrderBy(s => s.UpdatedAt)
            .ToListAsync(ct);
        if (services.Count == 0) return;

        var hospital = await _context.Hospitals.FindAsync(new object[] { appointment.HospitalId }, ct);
        bool isAutoBillingEnabled = hospital?.IsAutoBillingEnabled ?? false;

        decimal totalAmount      = services.Sum(s => s.Amount);
        decimal totalReferralCut = services.Sum(s => s.ReferralCutValue);

        // Anchor financial records to the SERVICE date (the scheduled visit),
        // not the arrival timestamp, so dashboards group by when care happened.
        var serviceDate = appointment.DateTime;
        string? invoiceDisplayId = null;

        if (!alreadyBilled && totalAmount > 0 && isAutoBillingEnabled)
        {
            invoiceDisplayId = await InvoiceNumbering.NextAsync(_context, appointment.HospitalId, DateTime.UtcNow, ct);
            var invoice = new Invoice
            {
                AppointmentId = appointment.AppointmentId,
                PatientId = appointment.PatientId,
                PatientName = appointment.PatientName ?? "Unknown",
                HospitalId = appointment.HospitalId,
                InvoiceId = invoiceDisplayId,
                GrossAmount = totalAmount,
                DiscountAmount = 0,
                TotalAmount = totalAmount,
                PaidAmount = 0,
                Status = "PENDING",
                ReferralCutValue = totalReferralCut,
                CreatedAt = DateTime.UtcNow,
                ServiceDate = serviceDate,
            };
            foreach (var s in services)
            {
                invoice.Items.Add(new InvoiceItem
                {
                    Description = s.ServiceName,
                    Amount = s.Amount,
                    Quantity = 1,
                    AppointmentServiceId = s.Id
                });
            }
            _context.Invoices.Add(invoice);
        }

        // Resolve the referrer: the visit's own ReferrerId first, then the partner its
        // ReferredBy name points at, and only then the patient's link. The commission must be
        // credited to the same partner Source Analytics reports the visit under (same order as
        // ReferralAttribution). It used to read only the patient's link, so a visit whose
        // referrer was edited after booking paid the partner the PATIENT was first linked to.
        var patient = await _context.Patients
            .FirstOrDefaultAsync(p => p.PatientId == appointment.PatientId, ct);
        var visitReferrerId = appointment.ReferrerId
            ?? await ReferrerLookup.FindIdByNameAsync(_context, appointment.HospitalId, appointment.ReferredBy, ct);
        // Heal a visit that predates the id column so later reports/renames key on it.
        if (appointment.ReferrerId == null && visitReferrerId != null) appointment.ReferrerId = visitReferrerId;
        Guid? referrerId = visitReferrerId ?? patient?.ReferrerId;
        string? referrerName = appointment.ReferredBy;
        if (referrerId != null)
        {
            var refRec = await _context.Referrers
                .FirstOrDefaultAsync(r => r.ReferrerId == referrerId, ct);
            if (refRec?.Name != null) referrerName = refRec.Name;
        }

        // A "Self" / walk-in referral pays NO commission — the centre keeps the
        // whole fee. Skip commission generation entirely in that case.
        var isSelfReferral = string.Equals((appointment.ReferredBy ?? string.Empty).Trim(), "Self", StringComparison.OrdinalIgnoreCase);

        if (!alreadyCommissioned && referrerId != null && !isSelfReferral && (isAutoBillingEnabled || totalReferralCut > 0))
        {
            var anyAdded = false;
            foreach (var s in services)
            {
                if (s.ReferralCutValue <= 0 && !isAutoBillingEnabled) continue;
                if (s.IsFree) continue; // a free test earns no referral cut
                _context.ReferralCommissions.Add(new ReferralCommission
                {
                    ReferrerId = referrerId.Value,
                    ReferrerName = referrerName ?? "Self-Referral",
                    Modality = s.Modality,
                    CommissionAmount = s.ReferralCutValue,
                    // AccumulatedTotal is filled in below via ReferralLedger, which
                    // needs these rows persisted first (its own query hits the DB,
                    // so it can't see an Added-but-unsaved entity).
                    AccumulatedTotal = 0,
                    Status = "UNPAID",
                    TransactionDate = DateTime.UtcNow,
                    ServiceDate = serviceDate,
                    HospitalId = appointment.HospitalId,
                    AppointmentId = appointment.AppointmentId,
                    AppointmentServiceId = s.Id,
                    ReferenceNumber = invoiceDisplayId
                });
                anyAdded = true;
            }

            // The old inline running-sum here summed EVERY commission ever
            // recorded for this referrer, including soft-deleted ones (a
            // removed service, a cancelled visit) — inflating AccumulatedTotal
            // on every arrival for any referrer with deleted history.
            // ReferralLedger is the canonical, DeletedAt-aware recompute.
            if (anyAdded)
            {
                await _context.SaveChangesAsync(ct);
                await ReferralLedger.RecomputeAccumulatedTotal(_context, referrerId.Value, appointment.HospitalId, ct);
            }
        }
    }
}
