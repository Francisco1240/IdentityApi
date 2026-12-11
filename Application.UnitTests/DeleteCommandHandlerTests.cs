using Application.Countries.Commands.DeleteCountry;
using Application.Persons.Commands.DeletePerson;
using Domain.Entities;
using Domain.Errors;
using Domain.Repositories;
using Domain.Shared;

namespace Application.UnitTests;

public class DeleteCommandHandlerTests
{
    // Intent: missing entities must return NotFound without scheduling or saving a deletion.
    [Fact]
    public async Task DeletePerson_WhenMissing_ReturnsNotFoundWithoutSaving()
    {
        var repository = new TestRepository<Person>();
        var unitOfWork = new TestUnitOfWork();
        var id = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();

        var result = await new DeletePersonCommandHandler(repository, unitOfWork)
            .Handle(new DeletePersonCommand(id), cancellation.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(Error.NotFoundEntity(nameof(Person), id), result.Error);
        Assert.Null(repository.Removed);
        Assert.Equal(0, unitOfWork.SaveCount);
        Assert.Equal(id, repository.RequestedId);
        Assert.Equal(cancellation.Token, repository.ReadToken);
    }

    // Intent: delete only the requested person and pass cancellation through to persistence.
    [Fact]
    public async Task DeletePerson_WhenFound_RemovesAndSaves()
    {
        var country = Country.Create("Chile").Value;
        var person = Person.Create("Francisco", "Bustos", country).Value;
        var repository = new TestRepository<Person> { Entity = person };
        var unitOfWork = new TestUnitOfWork();
        unitOfWork.BeforeSave = () => Assert.Same(person, repository.Removed);
        using var cancellation = new CancellationTokenSource();

        var result = await new DeletePersonCommandHandler(repository, unitOfWork)
            .Handle(new DeletePersonCommand(person.Id), cancellation.Token);

        Assert.True(result.IsSuccess);
        Assert.Same(person, repository.Removed);
        Assert.Equal(1, repository.RemoveCount);
        Assert.Equal(person.Id, repository.RequestedId);
        Assert.Equal(1, unitOfWork.SaveCount);
        Assert.Equal(cancellation.Token, repository.ReadToken);
        Assert.Equal(cancellation.Token, unitOfWork.SaveToken);
        Assert.Same(country, person.Country);
    }

    // Intent: do not check relationships when the country itself does not exist.
    [Fact]
    public async Task DeleteCountry_WhenMissing_ReturnsNotFoundWithoutCheckingPersons()
    {
        var repository = new TestRepository<Country>();
        var persons = new TestPersonRepository();
        var unitOfWork = new TestUnitOfWork();
        var id = Guid.NewGuid();

        var result = await new DeleteCountryCommandHandler(repository, unitOfWork, persons)
            .Handle(new DeleteCountryCommand(id), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(Error.NotFoundEntity(nameof(Country), id), result.Error);
        Assert.Equal(0, persons.ExistsCount);
        Assert.Null(repository.Removed);
        Assert.Equal(0, unitOfWork.SaveCount);
    }

    // Intent: preserve a country with related people and report the specific conflict.
    [Fact]
    public async Task DeleteCountry_WithPersons_ReturnsConflictWithoutSaving()
    {
        var country = Country.Create("Chile").Value;
        var repository = new TestRepository<Country> { Entity = country };
        var persons = new TestPersonRepository { HasPersons = true };
        var unitOfWork = new TestUnitOfWork();
        using var cancellation = new CancellationTokenSource();

        var result = await new DeleteCountryCommandHandler(repository, unitOfWork, persons)
            .Handle(new DeleteCountryCommand(country.Id), cancellation.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(CountryErrors.HasPersons, result.Error);
        Assert.Equal(ErrorType.Conflict, result.Error.Type);
        Assert.Equal(country.Id, persons.CountryId);
        Assert.Equal(1, persons.ExistsCount);
        Assert.Equal(cancellation.Token, persons.ExistsToken);
        Assert.Null(repository.Removed);
        Assert.Equal(0, unitOfWork.SaveCount);
    }

    // Intent: an unreferenced country can be deleted and committed exactly once.
    [Fact]
    public async Task DeleteCountry_WithoutPersons_RemovesAndSaves()
    {
        var country = Country.Create("Chile").Value;
        var repository = new TestRepository<Country> { Entity = country };
        var persons = new TestPersonRepository();
        var unitOfWork = new TestUnitOfWork();
        unitOfWork.BeforeSave = () => Assert.Same(country, repository.Removed);
        using var cancellation = new CancellationTokenSource();

        var result = await new DeleteCountryCommandHandler(repository, unitOfWork, persons)
            .Handle(new DeleteCountryCommand(country.Id), cancellation.Token);

        Assert.True(result.IsSuccess);
        Assert.Same(country, repository.Removed);
        Assert.Equal(1, repository.RemoveCount);
        Assert.Equal(country.Id, repository.RequestedId);
        Assert.Equal(country.Id, persons.CountryId);
        Assert.Equal(1, persons.ExistsCount);
        Assert.Equal(1, unitOfWork.SaveCount);
        Assert.Equal(cancellation.Token, repository.ReadToken);
        Assert.Equal(cancellation.Token, persons.ExistsToken);
        Assert.Equal(cancellation.Token, unitOfWork.SaveToken);
    }

    // Intent: infrastructure exceptions must propagate rather than become expected failures.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_WhenSaveFails_PropagatesException(bool deleteCountry)
    {
        var country = Country.Create("Chile").Value;
        var expected = new InvalidOperationException("Simulated persistence failure.");
        var unitOfWork = new TestUnitOfWork { Failure = expected };
        var person = Person.Create("Francisco", "Bustos", country).Value;

        Task<Result> Execute() => deleteCountry
            ? new DeleteCountryCommandHandler(
                new TestRepository<Country> { Entity = country }, unitOfWork, new TestPersonRepository())
                .Handle(new DeleteCountryCommand(country.Id), CancellationToken.None).AsTask()
            : new DeletePersonCommandHandler(
                new TestRepository<Person> { Entity = person },
                unitOfWork)
                .Handle(new DeletePersonCommand(person.Id), CancellationToken.None).AsTask();

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(Execute);

        Assert.Same(expected, actual);
        Assert.Equal(1, unitOfWork.SaveCount);
    }

    private class TestRepository<T> : IRepository<T> where T : class
    {
        public T? Entity { get; init; }
        public T? Removed { get; private set; }
        public int RemoveCount { get; private set; }
        public Guid RequestedId { get; private set; }
        public CancellationToken ReadToken { get; private set; }

        public Task<T?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            RequestedId = id;
            ReadToken = cancellationToken;
            return Task.FromResult(Entity);
        }

        public void Add(T entity) => throw new NotSupportedException();

        public void Remove(T entity)
        {
            Removed = entity;
            RemoveCount++;
        }
    }

    private sealed class TestPersonRepository : TestRepository<Person>, IPersonRepository
    {
        public bool HasPersons { get; init; }
        public int ExistsCount { get; private set; }
        public Guid CountryId { get; private set; }
        public CancellationToken ExistsToken { get; private set; }

        public Task<bool> ExistsByCountryIdAsync(Guid countryId, CancellationToken cancellationToken)
        {
            CountryId = countryId;
            ExistsToken = cancellationToken;
            ExistsCount++;
            return Task.FromResult(HasPersons);
        }

        public Task<Person?> GetByIdWithCountryAsync(Guid id, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class TestUnitOfWork : IUnitOfWork
    {
        public int SaveCount { get; private set; }
        public CancellationToken SaveToken { get; private set; }
        public Action? BeforeSave { get; set; }
        public Exception? Failure { get; init; }

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            SaveCount++;
            SaveToken = cancellationToken;
            BeforeSave?.Invoke();
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }
}
