using SportAcademy.Domain.Exceptions.BaseExceptions;

namespace SportAcademy.Domain.Exceptions.AttendanceExceptions
{
    public class AttendanceWindowClosedException : LocalizableException
    {
        // The rule itself lives in AttendanceWindow (Domain/Services) - this is only its message,
        // split by which side of the window "now" fell on, since the fix differs (wait vs. too late).
        public AttendanceWindowClosedException(int sessionOccurrenceId, bool notStartedYet = false)
            : base(
                notStartedYet ? "errors.attendance.notStarted" : "errors.attendance.windowClosed",
                notStartedYet
                    ? $"Session {sessionOccurrenceId} hasn't started yet - attendance can be recorded once it starts."
                    : $"Session {sessionOccurrenceId}'s attendance can only be recorded from when the session starts until midnight (12:00 AM) at the end of the same day.")
        {
        }
    }
}
