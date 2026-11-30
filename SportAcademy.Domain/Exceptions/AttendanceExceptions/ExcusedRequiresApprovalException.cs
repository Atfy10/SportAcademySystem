using SportAcademy.Domain.Exceptions.BaseExceptions;

namespace SportAcademy.Domain.Exceptions.AttendanceExceptions
{
    public class ExcusedRequiresApprovalException : LocalizableException
    {
        public ExcusedRequiresApprovalException()
            : base(
                "errors.attendance.excusedRequiresApproval",
                "Excused can't be marked directly - file an excuse request for Owner/Admin approval instead.")
        {
        }
    }
}
