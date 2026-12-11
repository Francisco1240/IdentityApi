using Domain.Entities;

namespace Domain.Repositories
{
    public interface IPersonRepository : IRepository<Person>
    {
        Task<Person?> GetByIdWithCountryAsync(Guid id, CancellationToken cancellationToken);
        Task<bool> ExistsByCountryIdAsync(Guid countryId, CancellationToken cancellationToken);
    }
}
