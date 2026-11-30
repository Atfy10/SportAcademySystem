using FluentAssertions;
using MediatR;
using Moq;
using SportAcademy.Application.Commands.AttendanceCommands.BulkCreateAttendance;
using SportAcademy.Application.Common.Localization;
using SportAcademy.Application.Events;
using SportAcademy.Application.Interfaces;
using SportAcademy.Domain.Contract;
using SportAcademy.Domain.Entities;
using SportAcademy.Domain.Enums;

namespace SportAcademy.Tests.Application.Handlers;

public class BulkCreateAttendanceCommandHandlerTests
{
    // Renders "key|arg0|arg1..." so tests assert which rule fired and which trainee it names,
    // not the wording (that lives in the en/ar catalogs).
    private sealed class KeyLocalizer : ILocalizationService
    {
        public string this[string key, params object[] args] =>
            args.Length == 0 ? key : $"{key}|{string.Join("|", args)}";
        public string GetIn(string language, string key, params object[] args) => this[key, args];
        public bool Exists(string key) => true;
    }

    private readonly Mock<IAttendanceRepository> _attendanceRepoMock = new();
    private readonly Mock<IExcuseRequestRepository> _excuseRepoMock = new();
    private readonly Mock<ISessionOccurrenceRepository> _sessionRepoMock = new();
    private readonly Mock<IEnrollmentRepository> _enrollmentRepoMock = new();
    private readonly Mock<ITraineeRepository> _traineeRepoMock = new();
    private readonly Mock<IUserContextService> _userContextMock = new();
    private readonly Mock<IUnitOfWork> _unitOfWorkMock = new();
    private readonly Mock<IPublisher> _publisherMock = new();
    private readonly Mock<ITenantClock> _tenantClockMock = new();
    private readonly BulkCreateAttendanceCommandHandler _handler;

    public BulkCreateAttendanceCommandHandlerTests()
    {
        // Lazy (call-time, not setup-time) "now" - the handler resolves it once per Handle()
        // call, which happens after this constructor and each test's own DateTime.UtcNow-based
        // GetTimingAsync setups have already run, so it always lands a few ms after their
        // StartDateTime values rather than (fixed at setup time) potentially before them.
        _tenantClockMock
            .Setup(c => c.GetLocalNowAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => DateTime.UtcNow);

        _unitOfWorkMock.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        // Trainee N is called "Trainee N" in every message.
        _traineeRepoMock
            .Setup(r => r.GetDisplayNamesAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) =>
                ids.Distinct().ToDictionary(id => id, id => $"Trainee {id}"));

        _handler = new BulkCreateAttendanceCommandHandler(
            _attendanceRepoMock.Object,
            _excuseRepoMock.Object,
            _sessionRepoMock.Object,
            _enrollmentRepoMock.Object,
            _traineeRepoMock.Object,
            _userContextMock.Object,
            new KeyLocalizer(),
            _unitOfWorkMock.Object,
            _publisherMock.Object,
            _tenantClockMock.Object);
    }

    private static BulkCreateAttendanceCommand CreateValidCommand(List<AttendanceItem> items) =>
        new(Items: items);

    private static AttendanceItem CreateAttendanceItem(
        int sessionId = 1,
        int traineeId = 1,
        AttendanceStatus status = AttendanceStatus.Present,
        string? checkInTime = null,
        string? excuseReason = null) => new(
            SessionOccurrenceId: sessionId,
            TraineeId: traineeId,
            Status: status,
            CheckInTime: checkInTime,
            ExcuseReason: excuseReason);

    private static Attendance CreateAttendance(int id = 1, int enrollmentId = 1) => new()
    {
        Id = id,
        EnrollmentId = enrollmentId,
        SessionOccurrenceId = 1,
        AttendanceStatus = AttendanceStatus.Present,
        AttendanceDate = DateTime.UtcNow,
        CheckInTime = TimeOnly.FromDateTime(DateTime.UtcNow),
        CoachNote = ""
    };

    // A session that's open for marking right now, with the trainee enrolled and not yet marked.
    private void SetupMarkable(int sessionId, int traineeId, int enrollmentId)
    {
        _sessionRepoMock.Setup(r => r.GetTimingAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((sessionId, DateTime.UtcNow, 60, SessionStatus.Scheduled));
        _enrollmentRepoMock.Setup(r => r.GetEnrollmentIdAsync(traineeId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollmentId);
        _attendanceRepoMock.Setup(r => r.GetBySessionAndTraineeAsync(sessionId, traineeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Attendance?)null);
    }

    private void VerifyNothingWritten()
    {
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _attendanceRepoMock.Verify(r => r.UpdateAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _attendanceRepoMock.Verify(r => r.AddAsync(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _attendanceRepoMock.Verify(r => r.UpdateAsync(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _excuseRepoMock.Verify(r => r.AddAsyncWithoutSave(It.IsAny<ExcuseRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _excuseRepoMock.Verify(r => r.AddAsync(It.IsAny<ExcuseRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _unitOfWorkMock.Verify(u => u.BeginTransactionAsync(It.IsAny<CancellationToken>()), Times.Never);
        _unitOfWorkMock.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        _publisherMock.VerifyNoOtherCalls();
    }

    private void VerifySavedOnceInTransaction()
    {
        _unitOfWorkMock.Verify(u => u.BeginTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWorkMock.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWorkMock.Verify(u => u.CommitTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWorkMock.Verify(u => u.RollbackTransactionAsync(It.IsAny<CancellationToken>()), Times.Never);
        // Writes must go through the deferred-save methods, never the self-saving ones.
        _attendanceRepoMock.Verify(r => r.AddAsync(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _attendanceRepoMock.Verify(r => r.UpdateAsync(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Never);
        _excuseRepoMock.Verify(r => r.AddAsync(It.IsAny<ExcuseRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string[] ItemErrors(SportAcademy.Application.Common.Result.Result<bool> result) =>
        result.Errors!["items"];

    [Fact]
    public async Task Handle_EmptyList_ReturnsSuccess()
    {
        // Arrange
        var command = CreateValidCommand(new List<AttendanceItem>());

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().BeTrue();
        result.Message.Should().Be("Add operation done successfully");
    }

    [Fact]
    public async Task Handle_SingleNewAttendance_CreatesSuccessfully()
    {
        // Arrange
        SetupMarkable(1, 1, 5);
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 1, AttendanceStatus.Present, "10:30") });

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(
            It.Is<Attendance>(a => a.EnrollmentId == 5 && a.CheckInTime == new TimeOnly(10, 30)),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifySavedOnceInTransaction();
        _publisherMock.Verify(p => p.Publish(
            It.Is<BulkAttendanceCreatedEvent>(e => e.SessionOccurrenceIds.SetEquals(new[] { 1 })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_SessionNotYetStarted_ReportsFailureAndDoesNotSave()
    {
        // Arrange - a coach trying to mark attendance before a session starts (the exact scenario
        // this test guards: it must be rejected, not silently accepted as a false "success").
        var item = CreateAttendanceItem(1, 1, AttendanceStatus.Present);
        var command = CreateValidCommand(new List<AttendanceItem> { item });

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, DateTime.UtcNow.AddHours(1), 60, SessionStatus.Scheduled));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.notStarted");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_HoursAfterTheSessionEndedButBeforeMidnight_StillRecords()
    {
        // The window runs from the session's start until midnight the same day: a 17:30 session
        // (60 minutes) is still markable at 22:15, which the old "90 minutes after it ends" rule
        // would have refused. Fixed dates so this never depends on when the suite runs.
        _tenantClockMock
            .Setup(c => c.GetLocalNowAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTime(2026, 9, 21, 22, 15, 0));
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 1, AttendanceStatus.Present, "22:15") });

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, new DateTime(2026, 9, 21, 17, 30, 0), 60, SessionStatus.Scheduled));
        _enrollmentRepoMock.Setup(r => r.GetEnrollmentIdAsync(1, 1, It.IsAny<CancellationToken>())).ReturnsAsync(5);
        _attendanceRepoMock.Setup(r => r.GetBySessionAndTraineeAsync(1, 1, It.IsAny<CancellationToken>())).ReturnsAsync((Attendance?)null);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifySavedOnceInTransaction();
    }

    [Fact]
    public async Task Handle_AtOrAfterMidnightOfTheSessionsDay_ReportsFailureAndDoesNotSave()
    {
        _tenantClockMock
            .Setup(c => c.GetLocalNowAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTime(2026, 9, 22, 0, 0, 0));
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 1, AttendanceStatus.Present) });

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, new DateTime(2026, 9, 21, 17, 30, 0), 60, SessionStatus.Scheduled));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.windowClosed");
        VerifyNothingWritten();
    }

    [Theory]
    [InlineData(SessionStatus.Completed, "errors.attendance.sessionCompleted")]
    [InlineData(SessionStatus.Canceled, "errors.attendance.sessionCancelled")]
    [InlineData(SessionStatus.CancelledTemporary, "errors.attendance.sessionCancelled")]
    public async Task Handle_SessionNotScheduled_ReportsStatusSpecificMessage(SessionStatus status, string expectedKey)
    {
        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, DateTime.UtcNow, 60, status));
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 1) });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal(expectedKey);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_SessionWideProblem_IsReportedOnce_NotPerTrainee()
    {
        // Every trainee fails for the same reason (cancelled session) - one message, not three.
        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, DateTime.UtcNow, 60, SessionStatus.Canceled));
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1), CreateAttendanceItem(1, 2), CreateAttendanceItem(1, 3)
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Message.Should().Be("errors.attendance.bulkInvalid|3|3");
        ItemErrors(result).Should().Equal("errors.attendance.sessionCancelled");
    }

    [Fact]
    public async Task Handle_SessionNotFound_FailsWholeBatchAndSavesNothing()
    {
        // Arrange - item 2 is perfectly valid, but item 1's session doesn't exist.
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(2, 2, AttendanceStatus.Present)
        });

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(((int TraineeGroupId, DateTime StartDateTime, int DurationInMinutes, SessionStatus Status)?)null);
        SetupMarkable(2, 2, 6);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert - all-or-nothing: the good row must not be saved either.
        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.Message.Should().Be("errors.attendance.bulkInvalid|1|2");
        ItemErrors(result).Should().Equal("errors.attendance.sessionNotFound");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_NotEnrolled_FailsWholeBatchAndNamesTheTrainee()
    {
        // Arrange - item 2 is perfectly valid, but item 1's trainee isn't enrolled in the group.
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(2, 2, AttendanceStatus.Present)
        });

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync((1, DateTime.UtcNow, 60, SessionStatus.Scheduled));
        _enrollmentRepoMock.Setup(r => r.GetEnrollmentIdAsync(1, 1, It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);
        SetupMarkable(2, 2, 6);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.notEnrolled|Trainee 1");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_InvalidCheckInTime_FailsWholeBatchAndSavesNothing()
    {
        // Used to throw a FormatException mid-loop, after earlier rows had already been saved.
        SetupMarkable(1, 1, 5);
        SetupMarkable(2, 2, 6);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present, "10:30"),
            CreateAttendanceItem(2, 2, AttendanceStatus.Present, "not-a-time")
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.invalidCheckInTime|Trainee 2");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_DuplicateTraineeForSameSession_FailsWholeBatchAndSavesNothing()
    {
        SetupMarkable(1, 1, 5);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(1, 1, AttendanceStatus.Late)
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.duplicateTrainee|Trainee 1");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_ReportsEveryInvalidItem_NotJustTheFirst()
    {
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Excused),
            CreateAttendanceItem(2, 2, AttendanceStatus.Present, "bad"),
            CreateAttendanceItem(3, 3, AttendanceStatus.Present)
        });
        _sessionRepoMock.Setup(r => r.GetTimingAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(((int TraineeGroupId, DateTime StartDateTime, int DurationInMinutes, SessionStatus Status)?)null);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Message.Should().Be("errors.attendance.bulkInvalid|3|3");
        ItemErrors(result).Should().Equal(
            "errors.attendance.excuseReasonRequired|Trainee 1",
            "errors.attendance.invalidCheckInTime|Trainee 2",
            "errors.attendance.sessionNotFound");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_UnknownTraineeName_FallsBackToId()
    {
        _traineeRepoMock
            .Setup(r => r.GetDisplayNamesAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, string>());
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 42, AttendanceStatus.Present, "bad") });

        var result = await _handler.Handle(command, CancellationToken.None);

        ItemErrors(result).Should().Equal("errors.attendance.invalidCheckInTime|42");
    }

    // ---- Excuse requests are part of the same transaction ----

    [Fact]
    public async Task Handle_ExcusedWithReason_FilesExcuseRequestInSameTransaction_WithoutAttendanceRow()
    {
        SetupMarkable(1, 1, 5);
        SetupMarkable(1, 2, 6);
        _userContextMock.Setup(u => u.UserId).Returns(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(1, 2, AttendanceStatus.Excused, excuseReason: "  Medical appointment  ")
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _excuseRepoMock.Verify(r => r.AddAsyncWithoutSave(
            It.Is<ExcuseRequest>(e =>
                e.SessionOccurrenceId == 1 && e.TraineeId == 2 && e.EnrollmentId == 6 &&
                e.Reason == "Medical appointment" && e.Status == ExcuseRequestStatus.Pending &&
                e.RequestedByUserId == "11111111-1111-1111-1111-111111111111"),
            It.IsAny<CancellationToken>()), Times.Once);
        // Only the Present trainee gets an attendance row; Excused waits for approval.
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.Is<Attendance>(a => a.EnrollmentId == 5), It.IsAny<CancellationToken>()), Times.Once);
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.Is<Attendance>(a => a.EnrollmentId == 6), It.IsAny<CancellationToken>()), Times.Never);
        VerifySavedOnceInTransaction();
        _publisherMock.Verify(p => p.Publish(It.IsAny<ExcuseRequestCreatedEvent>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisherMock.Verify(p => p.Publish(It.IsAny<BulkAttendanceCreatedEvent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_OnlyExcusedItems_DoesNotPublishAttendanceEvent()
    {
        SetupMarkable(1, 1, 5);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Excused, excuseReason: "Sick")
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        VerifySavedOnceInTransaction();
        _publisherMock.Verify(p => p.Publish(It.IsAny<ExcuseRequestCreatedEvent>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisherMock.Verify(p => p.Publish(It.IsAny<BulkAttendanceCreatedEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Handle_ExcusedWithoutReason_FailsWholeBatchAndSavesNothing(string? reason)
    {
        SetupMarkable(1, 1, 5);
        SetupMarkable(1, 2, 6);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(1, 2, AttendanceStatus.Excused, excuseReason: reason)
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.excuseReasonRequired|Trainee 2");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_ExcuseReasonTooLong_FailsWholeBatchAndSavesNothing()
    {
        SetupMarkable(1, 1, 5);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Excused,
                excuseReason: new string('x', BulkCreateAttendanceCommandHandler.MaxExcuseReasonLength + 1))
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal($"errors.attendance.excuseReasonTooLong|Trainee 1|{BulkCreateAttendanceCommandHandler.MaxExcuseReasonLength}");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_ExcuseAlreadyPending_FailsWholeBatchAndSavesNothing()
    {
        SetupMarkable(1, 1, 5);
        SetupMarkable(1, 2, 6);
        _excuseRepoMock.Setup(r => r.ExistsPendingAsync(1, 2, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(1, 2, AttendanceStatus.Excused, excuseReason: "Sick")
        });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        ItemErrors(result).Should().Equal("errors.attendance.excusePending|Trainee 2");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task Handle_SaveFails_RollsBackAttendanceAndExcuses_AndPublishesNothing()
    {
        SetupMarkable(1, 1, 5);
        SetupMarkable(1, 2, 6);
        _unitOfWorkMock.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db failure"));
        var command = CreateValidCommand(new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(1, 2, AttendanceStatus.Excused, excuseReason: "Sick")
        });

        var act = () => _handler.Handle(command, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("db failure");
        _unitOfWorkMock.Verify(u => u.RollbackTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWorkMock.Verify(u => u.CommitTransactionAsync(It.IsAny<CancellationToken>()), Times.Never);
        _publisherMock.VerifyNoOtherCalls();
    }

    // ---- Existing upsert behaviour ----

    [Fact]
    public async Task Handle_UpdateExistingAttendance_CallsUpdate()
    {
        // Arrange
        var item = CreateAttendanceItem(1, 1, AttendanceStatus.Late, "10:45");
        var command = CreateValidCommand(new List<AttendanceItem> { item });
        var existingAttendance = CreateAttendance(1, 5);

        _sessionRepoMock.Setup(r => r.GetTimingAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync((1, DateTime.UtcNow, 60, SessionStatus.Scheduled));
        _enrollmentRepoMock.Setup(r => r.GetEnrollmentIdAsync(1, 1, It.IsAny<CancellationToken>())).ReturnsAsync(5);
        _attendanceRepoMock.Setup(r => r.GetBySessionAndTraineeAsync(1, 1, It.IsAny<CancellationToken>())).ReturnsAsync(existingAttendance);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        existingAttendance.AttendanceStatus.Should().Be(AttendanceStatus.Late);
        existingAttendance.CheckInTime.Should().Be(TimeOnly.Parse("10:45"));
        _attendanceRepoMock.Verify(r => r.UpdateAsyncWithoutSave(existingAttendance, It.IsAny<CancellationToken>()), Times.Once);
        VerifySavedOnceInTransaction();
    }

    [Fact]
    public async Task Handle_NullCheckInTime_DefaultsToNow()
    {
        // Arrange
        SetupMarkable(1, 1, 5);
        var command = CreateValidCommand(new List<AttendanceItem> { CreateAttendanceItem(1, 1, AttendanceStatus.Present, null) });

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _attendanceRepoMock.Verify(
            r => r.AddAsyncWithoutSave(It.Is<Attendance>(a => a.CheckInTime.Hour >= 0 && a.CheckInTime.Hour <= 23), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Handle_MixedCreateAndUpdate_HandlesCorrectly()
    {
        // Arrange
        var newItem = CreateAttendanceItem(1, 1, AttendanceStatus.Present);
        var updateItem = CreateAttendanceItem(2, 2, AttendanceStatus.Late, "11:00");
        var command = CreateValidCommand(new List<AttendanceItem> { newItem, updateItem });
        var existingAttendance = CreateAttendance(2, 6);

        SetupMarkable(1, 1, 5);
        SetupMarkable(2, 2, 6);
        _attendanceRepoMock.Setup(r => r.GetBySessionAndTraineeAsync(2, 2, It.IsAny<CancellationToken>())).ReturnsAsync(existingAttendance);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Once);
        _attendanceRepoMock.Verify(r => r.UpdateAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifySavedOnceInTransaction();
    }

    [Fact]
    public async Task Handle_VariousStatuses_ProcessesCorrectly()
    {
        // Arrange
        var items = new List<AttendanceItem>
        {
            CreateAttendanceItem(1, 1, AttendanceStatus.Present),
            CreateAttendanceItem(2, 2, AttendanceStatus.Late),
            CreateAttendanceItem(3, 3, AttendanceStatus.Absent)
        };
        var command = CreateValidCommand(items);

        foreach (var item in items)
            SetupMarkable(item.SessionOccurrenceId, item.TraineeId, item.TraineeId + 10);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _attendanceRepoMock.Verify(r => r.AddAsyncWithoutSave(It.IsAny<Attendance>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        VerifySavedOnceInTransaction();
    }
}
