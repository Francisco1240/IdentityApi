using Application.Countries.Commands.CreateCountry;
using Application.Countries.Commands.DeleteCountry;
using Application.Countries.Commands.UpdateCountry;
using Application.Countries.Queries.GetCountryById;
using Application.Persons.Commands.CreatePerson;
using Application.Persons.Commands.DeletePerson;
using Application.Persons.Commands.UpdatePerson;
using Application.Persons.Queries.GetPersonById;
using Domain.Entities;
using Domain.Errors;
using Domain.Repositories;
using Domain.Shared;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Application.UnitTests;

public class MediatorCompositionTests
{
    // Each dispatch test seeds its own scope directly so failures identify one handler.
    [Fact]
    public async Task Send_CreateCountry_NormalizesAndSaves()
    {
        using var context = new TestScope();
        var result = await context.Sender.Send(new CreateCountryCommand(" Chile "), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal("Chile", result.Value.Name);
        Assert.Equal(result.Value.Id, Assert.Single(context.Store.Countries.Values).Id);
        context.AssertPersistence(1);
    }

    [Fact]
    public async Task Send_GetCountryById_ReturnsStoredCountry()
    {
        using var context = new TestScope();
        var country = context.SeedCountry("Chile");
        var result = await context.Sender.Send(new GetCountryByIdQuery(country.Id), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(new Application.Countries.CountryResponse(country.Id, country.Name), result.Value);
        context.AssertPersistence(0);
    }

    [Fact]
    public async Task Send_UpdateCountry_PreservesIdAndSavesName()
    {
        using var context = new TestScope();
        var country = context.SeedCountry("Chile");
        var result = await context.Sender.Send(new UpdateCountryCommand(country.Id, "Argentina"), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(country.Id, result.Value.Id);
        Assert.Equal("Argentina", result.Value.Name);
        Assert.Equal("Argentina", country.Name);
        context.AssertPersistence(1);
    }

    [Fact]
    public async Task Send_DeleteCountry_RejectsReferencesThenDeletesUnreferencedCountry()
    {
        using var context = new TestScope();
        var country = context.SeedCountry("Chile");
        var person = context.SeedPerson(country);
        var conflict = await context.Sender.Send(new DeleteCountryCommand(country.Id), context.Token);

        Assert.Equal(CountryErrors.HasPersons, conflict.Error);
        Assert.True(context.Store.Countries.ContainsKey(country.Id));
        Assert.Equal(0, context.Store.SaveCount);
        context.Store.Persons.Remove(person.Id);
        var result = await context.Sender.Send(new DeleteCountryCommand(country.Id), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Empty(context.Store.Countries);
        context.AssertPersistence(1);
    }

    [Fact]
    public async Task Send_CreatePerson_NormalizesAndReturnsCountryAndUtcDate()
    {
        using var context = new TestScope();
        var country = context.SeedCountry("Argentina");
        var result = await context.Sender.Send(new CreatePersonCommand(" Francisco ", " Bustos ", country.Id), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal("Francisco", result.Value.Name);
        Assert.Equal("Bustos", result.Value.LastName);
        Assert.Equal("Argentina", result.Value.CountryName);
        Assert.Equal(country.Id, result.Value.CountryId);
        Assert.Equal(DateTimeKind.Utc, result.Value.RecordDate.Kind);
        Assert.Equal(result.Value.Id, Assert.Single(context.Store.Persons.Values).Id);
        context.AssertPersistence(1);
    }

    [Fact]
    public async Task Send_GetPersonById_ReturnsStoredPersonOrSpecificNotFound()
    {
        using var context = new TestScope();
        var person = context.SeedPerson(context.SeedCountry("Chile"));
        var result = await context.Sender.Send(new GetPersonByIdQuery(person.Id), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(ToResponse(person), result.Value);
        context.Store.Persons.Remove(person.Id);
        var missing = await context.Sender.Send(new GetPersonByIdQuery(person.Id), context.Token);
        Assert.Equal(Error.NotFoundEntity(nameof(Person), person.Id), missing.Error);
        context.AssertPersistence(0);
    }

    [Fact]
    public async Task Send_UpdatePerson_ChangesCountryAndPreservesStateOnValidationFailure()
    {
        using var context = new TestScope();
        var person = context.SeedPerson(context.SeedCountry("Argentina"));
        var original = ToResponse(person);
        var secondCountry = context.SeedCountry("Chile");
        var updated = await context.Sender.Send(new UpdatePersonCommand(person.Id, "Francisco", "Perez", secondCountry.Id), context.Token);

        Assert.True(updated.IsSuccess);
        Assert.Equal(original.Id, updated.Value.Id);
        Assert.Equal(original.RecordDate, updated.Value.RecordDate);
        Assert.Equal(secondCountry.Id, updated.Value.CountryId);
        Assert.Equal("Chile", updated.Value.CountryName);
        var savesBeforeValidation = context.Store.SaveCount;
        var invalid = await context.Sender.Send(new UpdatePersonCommand(person.Id, " ", " ", secondCountry.Id), context.Token);

        Assert.True(invalid.IsFailure);
        var validation = Assert.IsAssignableFrom<IValidationResult>(invalid);
        Assert.Equal(new[] { PersonErrors.NameRequired, PersonErrors.LastNameRequired }, validation.Errors);
        Assert.Equal(savesBeforeValidation, context.Store.SaveCount);
        Assert.Equal(updated.Value, ToResponse(context.Store.Persons[person.Id]));
        context.AssertPersistence(1);
    }

    [Fact]
    public async Task Send_DeletePerson_RemovesOnlyPersonAndSaves()
    {
        using var context = new TestScope();
        var country = context.SeedCountry("Chile");
        var person = context.SeedPerson(country);
        var result = await context.Sender.Send(new DeletePersonCommand(person.Id), context.Token);

        Assert.True(result.IsSuccess);
        Assert.Empty(context.Store.Persons);
        Assert.Same(country, Assert.Single(context.Store.Countries.Values));
        context.AssertPersistence(1);
    }

    // Intent: prevent singleton capture and prove generated handlers share only their request scope.
    [Fact]
    public void Registration_ResolvesEveryApplicationHandlerWithScopedLifetime()
    {
        var services = CreateServices();
        var handlers = services.Where(descriptor => descriptor.ServiceType.IsGenericType
            && descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)).ToArray();
        var expectedHandlers = typeof(AssemblyReference).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters)
            .SelectMany(type => type.GetInterfaces()
                .Where(contract => contract.IsGenericType
                    && contract.GetGenericTypeDefinition() == typeof(IRequestHandler<,>))
                .Select(contract => (Implementation: type, Contract: contract)))
            .ToArray();
        Assert.NotEmpty(expectedHandlers);
        Assert.Equal(expectedHandlers.Length, handlers.Length);
        foreach (var expected in expectedHandlers)
        {
            Assert.Single(handlers, descriptor => descriptor.ServiceType == expected.Contract);
        }
        Assert.All(handlers, descriptor => Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime));
        using var provider = services.BuildServiceProvider(ValidationOptions());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISender>());
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        Assert.Same(first.ServiceProvider.GetRequiredService<ISender>(), first.ServiceProvider.GetRequiredService<ISender>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<ISender>(), second.ServiceProvider.GetRequiredService<ISender>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<TestStore>(), second.ServiceProvider.GetRequiredService<TestStore>());
        foreach (var descriptor in handlers)
        {
            var handler = first.ServiceProvider.GetRequiredService(descriptor.ServiceType);
            var expected = Assert.Single(expectedHandlers, item => item.Contract == descriptor.ServiceType);
            Assert.Equal(expected.Implementation, handler.GetType());
            Assert.True(handler.GetType().IsNotPublic);
            Assert.True(handler.GetType().IsSealed);
            Assert.Same(handler, first.ServiceProvider.GetRequiredService(descriptor.ServiceType));
            Assert.NotSame(handler, second.ServiceProvider.GetRequiredService(descriptor.ServiceType));
        }
    }

    // Intent: generated dispatch must preserve unexpected infrastructure exceptions.
    [Fact]
    public async Task Send_WhenSaveFails_PropagatesOriginalException()
    {
        using var provider = CreateServices().BuildServiceProvider(ValidationOptions());
        using var scope = provider.CreateScope();
        var expected = new InvalidOperationException("Simulated persistence failure.");
        scope.ServiceProvider.GetRequiredService<TestStore>().Failure = expected;
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.Send(new CreateCountryCommand("Chile"), CancellationToken.None).AsTask());

        Assert.Same(expected, actual);
    }

    // Intent: cancel a pending save through ISender without sleeps or timing assumptions.
    [Fact]
    public async Task Send_WhenCancelledDuringSave_PropagatesCancellation()
    {
        using var context = new TestScope();
        var saveStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Store.SaveOperation = token =>
        {
            saveStarted.SetResult(token);
            return releaseSave.Task.WaitAsync(token);
        };
        var pending = context.Sender.Send(new CreateCountryCommand("Chile"), context.Token).AsTask();

        try
        {
            // The double signals entry synchronously, before returning its pending task.
            Assert.True(saveStarted.Task.IsCompletedSuccessfully);
            Assert.Equal(context.Token, await saveStarted.Task);
            Assert.False(pending.IsCompleted);
            context.Cancellation.Cancel();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(context.Token, exception.CancellationToken);
            Assert.True(pending.IsCanceled);
            Assert.Equal(0, context.Store.SaveCount);
            Assert.NotEmpty(context.Store.Tokens);
            Assert.All(context.Store.Tokens, token => Assert.Equal(context.Token, token));
        }
        finally
        {
            // Release the double even when an assertion fails, so no save remains blocked.
            releaseSave.TrySetResult();
            try { await pending; }
            catch (OperationCanceledException) { }
        }
    }

    private static Application.Persons.PersonResponse ToResponse(Person person) => new(
        person.Id, person.Name, person.LastName, person.CountryId, person.RecordDate, person.Country.Name);

    private sealed class TestScope : IDisposable
    {
        private readonly ServiceProvider _provider = CreateServices().BuildServiceProvider(ValidationOptions());
        private readonly IServiceScope _scope;
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token => Cancellation.Token;
        public ISender Sender => _scope.ServiceProvider.GetRequiredService<ISender>();
        public TestStore Store => _scope.ServiceProvider.GetRequiredService<TestStore>();

        public TestScope() => _scope = _provider.CreateScope();

        public Country SeedCountry(string name)
        {
            var country = Country.Create(name).Value;
            Store.Countries.Add(country.Id, country);
            return country;
        }

        public Person SeedPerson(Country country)
        {
            var person = Person.Create("Francisco", "Bustos", country).Value;
            Store.Persons.Add(person.Id, person);
            return person;
        }

        public void AssertPersistence(int saves)
        {
            Assert.Equal(saves, Store.SaveCount);
            Assert.NotEmpty(Store.Tokens);
            Assert.All(Store.Tokens, actual => Assert.Equal(Token, actual));
        }

        public void Dispose()
        {
            _scope.Dispose();
            _provider.Dispose();
            Cancellation.Dispose();
        }
    }

    private static ServiceProviderOptions ValidationOptions() => new()
    {
        ValidateScopes = true,
        ValidateOnBuild = true
    };

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddScoped(_ => new TestStore());
        services.AddScoped<IRepository<Country>>(provider => new CountryRepository(provider.GetRequiredService<TestStore>()));
        services.AddScoped<IPersonRepository>(provider => new PersonRepository(provider.GetRequiredService<TestStore>()));
        services.AddScoped<IRepository<Person>>(provider => provider.GetRequiredService<IPersonRepository>());
        services.AddScoped<IUnitOfWork>(provider => provider.GetRequiredService<TestStore>());
        return services;
    }

    private sealed class TestStore : IUnitOfWork
    {
        public Dictionary<Guid, Country> Countries { get; } = new();
        public Dictionary<Guid, Person> Persons { get; } = new();
        public List<CancellationToken> Tokens { get; } = new();
        public int SaveCount { get; private set; }
        public Exception? Failure { get; set; }
        public Func<CancellationToken, Task>? SaveOperation { get; set; }

        public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            if (SaveOperation is not null)
                await SaveOperation(cancellationToken);
            if (Failure is not null)
                throw Failure;
            SaveCount++;
        }
    }

    private sealed class CountryRepository(TestStore store) : IRepository<Country>
    {
        public Task<Country?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            store.Tokens.Add(cancellationToken);
            return Task.FromResult(store.Countries.GetValueOrDefault(id));
        }

        public void Add(Country entity) => store.Countries.Add(entity.Id, entity);
        public void Remove(Country entity) => store.Countries.Remove(entity.Id);
    }

    private sealed class PersonRepository(TestStore store) : IPersonRepository
    {
        public Task<Person?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            store.Tokens.Add(cancellationToken);
            return Task.FromResult(store.Persons.GetValueOrDefault(id));
        }

        public Task<Person?> GetByIdWithCountryAsync(Guid id, CancellationToken cancellationToken)
            => GetByIdAsync(id, cancellationToken);

        public Task<bool> ExistsByCountryIdAsync(Guid countryId, CancellationToken cancellationToken)
        {
            store.Tokens.Add(cancellationToken);
            return Task.FromResult(store.Persons.Values.Any(person => person.CountryId == countryId));
        }

        public void Add(Person entity) => store.Persons.Add(entity.Id, entity);
        public void Remove(Person entity) => store.Persons.Remove(entity.Id);
    }
}
