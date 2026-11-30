using MediatR;
using SportAcademy.Application.Common;
using SportAcademy.Application.Common.Result;
using SportAcademy.Application.Events;
using SportAcademy.Application.Interfaces;
using SportAcademy.Domain.Contract;
using SportAcademy.Domain.Entities;
using SportAcademy.Domain.Enums;
using SportAcademy.Domain.Services;

namespace SportAcademy.Application.Commands.AttendanceCommands.BulkCreateAttendance;

// One bulk mark is all-or-nothing: every item is validated first, and if any of them has a
// reason to fail the whole batch is rejected with every reason listed and nothing is written.
// Only a fully valid batch is saved, in one transaction with a single SaveChanges. This used to
// save row by row (AddAsync/UpdateAsync each save on their own), so one bad row - or an
// exception halfway through - left the session half-marked.
public class BulkCreateAttendanceCommandHandler(
    IAttendanceRepository attendanceRepository,
    ISessionOccurrenceRepository sessionOccurrenceRepository,
    IEnrollmentRepository enrollmentRepository,
    IUnitOfWork unitOfWork,
    IPublisher publisher,
    ITenantClock tenantClock)
    : IRequestHandler<BulkCreateAttendanceCommand, Result<bool>>
{
    private readonly record struct ValidItem(
        AttendanceItem Item, int EnrollmentId, TimeOnly? CheckInTime);

    public async Task<Result<bool>> Handle(
        BulkCreateAttendanceCommand request,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var validItems = new List<ValidItem>();
        var seen = new HashSet<(int SessionOccurrenceId, int TraineeId)>();

        // timing.StartDateTime is a tenant wall-clock value (see CreateAttendanceCommandHandler's
        // identical concern) - resolved once per batch, not per item, since every item in one
        // bulk-mark call belongs to the same tenant/request.
        var tenantNow = await tenantClock.GetLocalNowAsync(cancellationToken);

        // Phase 1 - validate every item, write nothing.
        foreach (var item in request.Items)
        {
            // Deferred saves mean a second item for the same trainee+session wouldn't see the
            // first one's still-unsaved row and would insert a duplicate.
            if (!seen.Add((item.SessionOccurrenceId, item.TraineeId)))
            {
                errors.Add($"Trainee {item.TraineeId}: appears more than once for the same session.");
                continue;
            }

            // Excused must go through an ExcuseRequest for Owner/Admin approval, never written
            // directly - same rule CreateAttendanceCommandHandler enforces for the single-mark
            // endpoint.
            if (item.Status == AttendanceStatus.Excused)
            {
                errors.Add($"Trainee {item.TraineeId}: Excused must be submitted as an excuse request.");
                continue;
            }

            TimeOnly? checkInTime = null;
            if (item.CheckInTime != null)
            {
                if (!TimeOnly.TryParse(item.CheckInTime, out var parsed))
                {
                    errors.Add($"Trainee {item.TraineeId}: invalid check-in time '{item.CheckInTime}'.");
                    continue;
                }
                checkInTime = parsed;
            }

            var timing = await sessionOccurrenceRepository.GetTimingAsync(
                item.SessionOccurrenceId, cancellationToken);
            if (timing == null)
            {
                errors.Add($"Trainee {item.TraineeId}: session not found.");
                continue;
            }

            // Checked before the time window, not instead of it: a session can be
            // Completed/Canceled/CancelledTemporary either by SessionOccurrenceCompletionService
            // (once its window closes) or by staff marking it by hand early.
            if (timing.Value.Status != SessionStatus.Scheduled)
            {
                errors.Add($"Trainee {item.TraineeId}: session is {timing.Value.Status}, not Scheduled.");
                continue;
            }

            // Attendance can only be recorded from when the session starts until midnight at the
            // end of that same day - not before it starts either, since there's nothing to attend
            // yet. See AttendanceWindow.
            if (!AttendanceWindow.IsOpen(tenantNow, timing.Value.StartDateTime))
            {
                errors.Add($"Trainee {item.TraineeId}: outside the attendance window (from the session's start until midnight the same day).");
                continue;
            }

            var enrollmentId = await enrollmentRepository.GetEnrollmentIdAsync(
                item.TraineeId, timing.Value.TraineeGroupId, cancellationToken);
            if (enrollmentId == null)
            {
                errors.Add($"Trainee {item.TraineeId}: not enrolled in this group.");
                continue;
            }

            validItems.Add(new ValidItem(item, enrollmentId.Value, checkInTime));
        }

        if (errors.Count > 0)
        {
            return Result<bool>.Failure(
                OperationType.Add.ToString(),
                $"{errors.Count} of {request.Items.Count} attendance record(s) are invalid; nothing was saved.",
                400,
                new Dictionary<string, string[]> { ["items"] = [.. errors] });
        }

        if (validItems.Count == 0)
            return Result<bool>.Success(true, OperationType.Add.ToString());

        // Phase 2 - write the whole batch atomically. Any exception (including a DB error such
        // as a concurrent mark hitting the unique index) rolls everything back and propagates.
        await unitOfWork.InTransactionAsync(async () =>
        {
            foreach (var (item, enrollmentId, checkInTime) in validItems)
            {
                var attendance = await attendanceRepository.GetBySessionAndTraineeAsync(
                    item.SessionOccurrenceId, item.TraineeId, cancellationToken);

                if (attendance == null)
                {
                    await attendanceRepository.AddAsyncWithoutSave(new Attendance
                    {
                        EnrollmentId = enrollmentId,
                        SessionOccurrenceId = item.SessionOccurrenceId,
                        AttendanceStatus = item.Status,
                        AttendanceDate = tenantNow,
                        CheckInTime = checkInTime ?? TimeOnly.FromDateTime(tenantNow),
                        CoachNote = string.Empty
                    }, cancellationToken);
                }
                else
                {
                    if (checkInTime != null)
                        attendance.CheckInTime = checkInTime.Value;
                    attendance.AttendanceStatus = item.Status;
                    attendance.UpdatedAt = DateTime.UtcNow;
                    await attendanceRepository.UpdateAsyncWithoutSave(attendance, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            return await unitOfWork.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        // Only after the commit - never announce rows that were rolled back.
        await publisher.Publish(
            new BulkAttendanceCreatedEvent(
                validItems.Select(v => v.Item.SessionOccurrenceId).ToHashSet()),
            cancellationToken);

        return Result<bool>.Success(true, OperationType.Add.ToString());
    }
}
