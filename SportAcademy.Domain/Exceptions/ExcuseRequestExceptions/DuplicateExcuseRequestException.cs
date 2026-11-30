using SportAcademy.Domain.Exceptions.BaseExceptions;

namespace SportAcademy.Domain.Exceptions.ExcuseRequestExceptions
{
    public class DuplicateExcuseRequestException : LocalizableException
    {
        public DuplicateExcuseRequestException(int sessionOccurrenceId, int traineeId)
            : base(
                "errors.excuseRequest.duplicatePending",
                $"Trainee {traineeId} already has a pending excuse request for session {sessionOccurrenceId}.")
        {
        }
    }
}
