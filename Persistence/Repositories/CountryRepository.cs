using Domain.Entities;
using Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Repositories
{
    internal sealed class CountryRepository : IRepository<Country>
    {
        private readonly ApplicationDbContext _dbContext;

        public CountryRepository(ApplicationDbContext dbContext) =>
            _dbContext = dbContext;

        public async Task<Country?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return await _dbContext
                 .Set<Country>()
                 .FirstOrDefaultAsync(country => country.Id == id, cancellationToken);
        }

        public void Add(Country country)
        {
            _dbContext.Set<Country>().Add(country);
        }

        public void Remove(Country country)
        {
            _dbContext.Set<Country>().Remove(country);
        }
    }
}
