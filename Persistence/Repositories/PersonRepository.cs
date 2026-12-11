
using Domain.Entities;
using Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Repositories
{
    internal sealed class PersonRepository : IPersonRepository
    {
        private readonly ApplicationDbContext _dbContext;
        public PersonRepository(ApplicationDbContext dbContext) =>
            _dbContext = dbContext;

        public async Task<Person?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
           return await _dbContext
                .Set<Person>()
                .FirstOrDefaultAsync(person => person.Id == id, cancellationToken);
        }

        public async Task<Person?> GetByIdWithCountryAsync(Guid id, CancellationToken cancellationToken)
        {
            return await _dbContext
                .Set<Person>()
                .AsNoTracking()
                .Include(p => p.Country)
                .FirstOrDefaultAsync(person => person.Id == id, cancellationToken);
        }

        public void Add(Person person)
        {
            _dbContext.Set<Person>().Add(person);
        }

        public void Remove(Person person)
        {
            _dbContext.Set<Person>().Remove(person);
        }

        public Task<bool> ExistsByCountryIdAsync(Guid countryId, CancellationToken cancellationToken)
        {
            return _dbContext.Set<Person>()
                .AnyAsync(person => person.CountryId == countryId, cancellationToken);
        }
    }
}
