using MediatR;
using SportAcademy.Application.Common.Result;
using SportAcademy.Application.Interfaces;
using SportAcademy.Domain.Enums;
using System.Collections.Generic;

namespace SportAcademy.Application.Commands.AttendanceCommands.BulkCreateAttendance;

public record BulkCreateAttendanceCommand(List<AttendanceItem> Items) : IRequest<Result<bool>>, IRequiresFeature
{
    public string FeatureKey => "attendance-tracking";
}

// Status = Excused never writes an attendance row: it files a pending ExcuseRequest with
// ExcuseReason (required then) in the same transaction as the rest of the batch, and the
// attendance row is only written once an Owner/Admin approves it.
public record AttendanceItem(
    int SessionOccurrenceId,
    int TraineeId,
    AttendanceStatus Status,
    string? CheckInTime,
    string? ExcuseReason = null
);
