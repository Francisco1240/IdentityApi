using Domain.Entities;
using Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Persistence;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class PersistenceTests(PostgreSqlFixture fixture) : IAsyncLifetime
{
    public ValueTask InitializeAsync() => new(fixture.ResetAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Migrations_CreateExpectedTablesAndHistory()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var applied = await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
        Assert.Contains("20261127051136_InitialCreate", applied);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await db.Set<Country>().CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await db.Set<Person>().CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PersonQuery_LoadsCountryWithoutTrackingAndMaterializesUtc()
    {
        var country = Country.Create("Chile").Value;
        var person = Person.Create("Francisco", "Bustos", country).Value;
        using (var write = fixture.Services.CreateScope())
        {
            write.ServiceProvider.GetRequiredService<IRepository<Country>>().Add(country);
            write.ServiceProvider.GetRequiredService<IRepository<Person>>().Add(person);
            await write.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        // A new scope ensures that neither tracking nor navigation fixup can satisfy this test.
        using var read = fixture.Services.CreateScope();
        var loaded = await read.ServiceProvider.GetRequiredService<IPersonRepository>()
            .GetByIdWithCountryAsync(person.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal(country.Id, loaded.Country.Id);
        Assert.Equal("Chile", loaded.Country.Name);
        Assert.Equal(DateTimeKind.Utc, loaded.RecordDate.Kind);
        Assert.InRange(Math.Abs(loaded.RecordDate.Ticks - person.RecordDate.Ticks), 0L, 9L);
        Assert.Empty(read.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
    }

    [Fact]
    public async Task ForeignKey_RejectsCountryDeletionOutsideApplicationGuard()
    {
        var country = Country.Create("Chile").Value;
        using (var seed = fixture.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(Person.Create("Francisco", "Bustos", country).Value);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var scope = fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // Do not load Person: the database, not EF relationship fixup, must reject the delete.
        context.Remove(await context.Set<Country>().SingleAsync(TestContext.Current.CancellationToken));
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() =>
            context.SaveChangesAsync(TestContext.Current.CancellationToken));
        var postgresException = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.RestrictViolation, postgresException.SqlState);
        Assert.Equal("FK_Person_Country_CountryId", postgresException.ConstraintName);
    }
}
