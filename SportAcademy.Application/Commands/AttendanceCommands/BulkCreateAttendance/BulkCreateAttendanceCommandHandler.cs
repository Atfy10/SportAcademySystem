using MediatR;
using SportAcademy.Application.Common;
using SportAcademy.Application.Common.Localization;
using SportAcademy.Application.Common.Result;
using SportAcademy.Application.Events;
using SportAcademy.Application.Interfaces;
using SportAcademy.Domain.Contract;
using SportAcademy.Domain.Entities;
using SportAcademy.Domain.Enums;
using SportAcademy.Domain.Services;

namespace SportAcademy.Application.Commands.AttendanceCommands.BulkCreateAttendance;

// One bulk mark is all-or-nothing: every item is validated first, and if any of them has a
// reason to fail the whole batch is rejected with every reason listed (in the request's
// language, naming the trainee) and nothing is written. Only a fully valid batch is saved - its
// attendance rows and its excuse requests (Excused items) together, in one transaction with a
// single SaveChanges. This used to save row by row, with excuse requests sent as separate calls
// alongside it, so one bad row - or an exception halfway through - left the session half-marked.
public class BulkCreateAttendanceCommandHandler(
    IAttendanceRepository attendanceRepository,
    IExcuseRequestRepository excuseRequestRepository,
    ISessionOccurrenceRepository sessionOccurrenceRepository,
    IEnrollmentRepository enrollmentRepository,
    ITraineeRepository traineeRepository,
    IUserContextService userContext,
    ILocalizationService localizer,
    IUnitOfWork unitOfWork,
    IPublisher publisher,
    ITenantClock tenantClock)
    : IRequestHandler<BulkCreateAttendanceCommand, Result<bool>>
{
    // Same limit as CreateExcuseRequestValidator.
    public const int MaxExcuseReasonLength = 500;

    private readonly record struct ValidItem(
        AttendanceItem Item, int EnrollmentId, TimeOnly? CheckInTime);

    // A rejection is resolved to text only once all of them are known, so the trainee names
    // they mention are fetched in one query. A null TraineeId marks a session-wide problem.
    private readonly record struct Problem(string Key, int? TraineeId, object[] Args);

    private static Problem P(string key, int? traineeId, params object[] args) => new(key, traineeId, args);

    public async Task<Result<bool>> Handle(
        BulkCreateAttendanceCommand request,
        CancellationToken cancellationToken)
    {
        var problems = new List<Problem>();
        var invalidItemCount = 0;
        var validItems = new List<ValidItem>();
        var seen = new HashSet<(int SessionOccurrenceId, int TraineeId)>();

        // timing.StartDateTime is a tenant wall-clock value (see CreateAttendanceCommandHandler's
        // identical concern) - resolved once per batch, not per item, since every item in one
        // bulk-mark call belongs to the same tenant/request.
        var tenantNow = await tenantClock.GetLocalNowAsync(cancellationToken);

        // Phase 1 - validate every item, write nothing.
        foreach (var item in request.Items)
        {
            var problem = await ValidateAsync(item, seen, tenantNow, validItems, cancellationToken);
            if (problem is not null)
            {
                problems.Add(problem.Value);
                invalidItemCount++;
            }
        }

        if (problems.Count > 0)
            return await FailureAsync(problems, invalidItemCount, request.Items.Count, cancellationToken);

        if (validItems.Count == 0)
            return Result<bool>.Success(true, OperationType.Add.ToString());

        // Phase 2 - write the whole batch atomically. Any exception (including a DB error such
        // as a concurrent mark hitting the unique index) rolls everything back and propagates.
        var excuseRequests = new List<ExcuseRequest>();
        var requestedBy = userContext.UserId?.ToString();

        await unitOfWork.InTransactionAsync(async () =>
        {
            foreach (var (item, enrollmentId, checkInTime) in validItems)
            {
                // Excused never writes attendance directly - it files a request for Owner/Admin
                // approval, which writes the Excused row itself (ApproveExcuseRequestCommandHandler).
                if (item.Status == AttendanceStatus.Excused)
                {
                    var excuseRequest = new ExcuseRequest
                    {
                        SessionOccurrenceId = item.SessionOccurrenceId,
                        TraineeId = item.TraineeId,
                        EnrollmentId = enrollmentId,
                        Reason = item.ExcuseReason!.Trim(),
                        Status = ExcuseRequestStatus.Pending,
                        RequestedByUserId = requestedBy
                    };
                    await excuseRequestRepository.AddAsyncWithoutSave(excuseRequest, cancellationToken);
                    excuseRequests.Add(excuseRequest);
                    continue;
                }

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

        // Only after the commit - never announce rows that were rolled back. Excuse request ids
        // only exist once SaveChanges has run.
        var markedSessionIds = validItems
            .Where(v => v.Item.Status != AttendanceStatus.Excused)
            .Select(v => v.Item.SessionOccurrenceId)
            .ToHashSet();
        if (markedSessionIds.Count > 0)
            await publisher.Publish(new BulkAttendanceCreatedEvent(markedSessionIds), cancellationToken);

        foreach (var excuseRequest in excuseRequests)
            await publisher.Publish(new ExcuseRequestCreatedEvent(excuseRequest.Id), cancellationToken);

        return Result<bool>.Success(true, OperationType.Add.ToString());
    }

    // Returns the item's problem, or null (and adds it to validItems) when it can be saved.
    private async Task<Problem?> ValidateAsync(
        AttendanceItem item,
        HashSet<(int, int)> seen,
        DateTime tenantNow,
        List<ValidItem> validItems,
        CancellationToken cancellationToken)
    {
        var traineeId = item.TraineeId;

        // Deferred saves mean a second item for the same trainee+session wouldn't see the first
        // one's still-unsaved row and would insert a duplicate.
        if (!seen.Add((item.SessionOccurrenceId, traineeId)))
            return P("errors.attendance.duplicateTrainee", traineeId);

        if (item.Status == AttendanceStatus.Excused)
        {
            if (string.IsNullOrWhiteSpace(item.ExcuseReason))
                return P("errors.attendance.excuseReasonRequired", traineeId);
            if (item.ExcuseReason.Trim().Length > MaxExcuseReasonLength)
                return P("errors.attendance.excuseReasonTooLong", traineeId, MaxExcuseReasonLength);
        }

        TimeOnly? checkInTime = null;
        if (item.CheckInTime != null)
        {
            if (!TimeOnly.TryParse(item.CheckInTime, out var parsed))
                return P("errors.attendance.invalidCheckInTime", traineeId);
            checkInTime = parsed;
        }

        var timing = await sessionOccurrenceRepository.GetTimingAsync(
            item.SessionOccurrenceId, cancellationToken);
        if (timing == null)
            return P("errors.attendance.sessionNotFound", null);

        // Checked before the time window, not instead of it: a session can be
        // Completed/Canceled/CancelledTemporary either by SessionOccurrenceCompletionService
        // (once its window closes) or by staff marking it by hand early.
        if (timing.Value.Status != SessionStatus.Scheduled)
            return P(
                timing.Value.Status == SessionStatus.Completed
                    ? "errors.attendance.sessionCompleted"
                    : "errors.attendance.sessionCancelled",
                null);

        // Attendance can only be recorded from when the session starts until midnight at the
        // end of that same day - not before it starts either, since there's nothing to attend
        // yet. See AttendanceWindow.
        if (!AttendanceWindow.IsOpen(tenantNow, timing.Value.StartDateTime))
            return P(
                tenantNow < timing.Value.StartDateTime
                    ? "errors.attendance.notStarted"
                    : "errors.attendance.windowClosed",
                null);

        var enrollmentId = await enrollmentRepository.GetEnrollmentIdAsync(
            traineeId, timing.Value.TraineeGroupId, cancellationToken);
        if (enrollmentId == null)
            return P("errors.attendance.notEnrolled", traineeId);

        if (item.Status == AttendanceStatus.Excused &&
            await excuseRequestRepository.ExistsPendingAsync(item.SessionOccurrenceId, traineeId, cancellationToken))
            return P("errors.attendance.excusePending", traineeId);

        validItems.Add(new ValidItem(item, enrollmentId.Value, checkInTime));
        return null;
    }

    private async Task<Result<bool>> FailureAsync(
        List<Problem> problems, int invalidItemCount, int totalCount, CancellationToken cancellationToken)
    {
        var traineeIds = problems
            .Where(p => p.TraineeId.HasValue)
            .Select(p => p.TraineeId!.Value)
            .ToList();
        var names = await traineeRepository.GetDisplayNamesAsync(traineeIds, cancellationToken);

        // Trainee-specific messages lead with the trainee's name; session-wide ones (cancelled,
        // window closed...) would otherwise repeat once per trainee, so they're de-duplicated.
        var messages = problems
            .Select(p =>
            {
                if (p.TraineeId is not int id)
                    return localizer[p.Key, p.Args];
                var name = names.TryGetValue(id, out var n) ? n : id.ToString();
                return localizer[p.Key, [name, .. p.Args]];
            })
            .Distinct()
            .ToArray();

        return Result<bool>.Failure(
            OperationType.Add.ToString(),
            localizer["errors.attendance.bulkInvalid", invalidItemCount, totalCount],
            400,
            new Dictionary<string, string[]> { ["items"] = messages });
    }
}
