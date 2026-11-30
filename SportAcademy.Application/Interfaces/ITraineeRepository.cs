using SportAcademy.Application.Common.Pagination;
using SportAcademy.Application.DTOs.TraineeDtos;
using SportAcademy.Domain.Entities;

namespace SportAcademy.Application.Interfaces
{
    public interface ITraineeRepository : IBaseRepository<Trainee, int>, IPersonRepository
    {
        /// <returns>The sport IDs that were newly added (not ones removed or already present) -
        /// callers use this to publish a SportTraineeSkillLevelChangedEvent per new pairing, so
        /// it gets a career-history row from the moment it's created.</returns>
        Task<List<int>> UpdateSports(Trainee trainee, IEnumerable<int> sportIds);
        Task<List<int>> GetSportIdsByTraineeId(int id, CancellationToken cancellationToken = default);
        Task<bool> IsLinkedToSport(int sportId, CancellationToken cancellationToken = default);
        Task<TraineeDetailsDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);
        Task<Trainee?> GetFullTrainee(int id, CancellationToken cancellationToken = default);
        Task<PagedData<TraineeOfSpecificDayDto>> GetAllTraineesOfSpecificDayAsync(DateTime date, PageRequest page, CancellationToken cancellationToken = default);
        Task<int> GetTraineesCountOfSpecificDayAsync(DateTime date, CancellationToken cancellationToken = default);
        Task<int> CountAsync(CancellationToken cancellationToken = default);
        Task<List<int>> GetIdsAsync(CancellationToken ct = default);
        /// <summary>"First Last" per trainee id, for user-facing messages. Unknown ids are absent.</summary>
        Task<Dictionary<int, string>> GetDisplayNamesAsync(IReadOnlyCollection<int> ids, CancellationToken ct = default);
        Task<int> GetActiveTraineesCount(CancellationToken cancellationToken = default);
        Task<PagedData<TraineeCardDto>> SearchAsync(string term, PageRequest page, int? sportId = null, string? status = null, string? sortBy = null, string? sortDir = null, CancellationToken ct = default);
        Task<PagedData<TraineeCardDto>> SearchByIdAsync(int id, PageRequest page, CancellationToken ct = default);
        Task<List<TraineeDropdownDto>> GetAllForDropdownAsync(CancellationToken cancellationToken = default);
        Task<List<TraineeExportDto>> GetExportDataByIdsAsync(List<int> ids, CancellationToken ct = default);
        Task<List<EligibleTraineeForGroupDto>> GetEligibleForGroupAsync(int traineeGroupId, CancellationToken ct = default);
    }
}
