using System.Net;
using System.Net.Http.Json;
using Application.Countries;
using Application.Persons;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class CrudTests(PostgreSqlFixture fixture) : IAsyncLifetime
{
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;
    public ValueTask InitializeAsync() => new(fixture.ResetAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<CountryResponse> CreateCountry(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync("/api/countries", new { name }, _token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var country = (await response.Content.ReadFromJsonAsync<CountryResponse>(_token))!;
        Assert.Equal($"/api/countries/{country.Id}", response.Headers.Location?.AbsolutePath);
        return country;
    }

    private async Task<PersonResponse> CreatePerson(HttpClient client, Guid countryId)
    {
        using var response = await client.PostAsJsonAsync("/api/persons",
            new { name = "Francisco", lastName = "Bustos", countryId }, _token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("Z\"", await response.Content.ReadAsStringAsync(_token));
        var person = (await response.Content.ReadFromJsonAsync<PersonResponse>(_token))!;
        Assert.Equal($"/api/persons/{person.Id}", response.Headers.Location?.AbsolutePath);
        return person;
    }

    [Fact]
    public async Task CountryCrud_PersistsAcrossRequests()
    {
        using var client = fixture.CreateClient();
        var created = await CreateCountry(client, "  Chile  ");
        var loaded = await client.GetFromJsonAsync<CountryResponse>($"/api/countries/{created.Id}", _token);
        Assert.Equal("Chile", loaded!.Name);
        using var updated = await client.PutAsJsonAsync($"/api/countries/{created.Id}", new { name = "Argentina" }, _token);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        loaded = await client.GetFromJsonAsync<CountryResponse>($"/api/countries/{created.Id}", _token);
        Assert.Equal("Argentina", loaded!.Name);
        Assert.Equal(created.Id, loaded.Id);
        using var deleted = await client.DeleteAsync($"/api/countries/{created.Id}", _token);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await client.GetAsync($"/api/countries/{created.Id}", _token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task PersonCrud_PreservesUtcTimestampAndChangesCountry()
    {
        using var client = fixture.CreateClient();
        var first = await CreateCountry(client, "Chile");
        var second = await CreateCountry(client, "Argentina");
        var created = await CreatePerson(client, first.Id);
        using var get = await client.GetAsync($"/api/persons/{created.Id}", _token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Contains("Z\"", await get.Content.ReadAsStringAsync(_token));
        var loaded = (await get.Content.ReadFromJsonAsync<PersonResponse>(_token))!;
        Assert.Equal("Chile", loaded.CountryName);
        Assert.Equal(DateTimeKind.Utc, loaded.RecordDate.Kind);
        Assert.InRange(Math.Abs(loaded.RecordDate.Ticks - created.RecordDate.Ticks), 0L, 9L);
        using var put = await client.PutAsJsonAsync($"/api/persons/{created.Id}",
            new { name = "Francisco updated", lastName = "Bustos", countryId = second.Id }, _token);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Contains("Z\"", await put.Content.ReadAsStringAsync(_token));
        var updated = (await put.Content.ReadFromJsonAsync<PersonResponse>(_token))!;
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal(loaded.RecordDate, updated.RecordDate);
        var persisted = await client.GetFromJsonAsync<PersonResponse>($"/api/persons/{created.Id}", _token);
        Assert.Equal(updated, persisted);
        Assert.Equal(second.Id, persisted!.CountryId);
        Assert.Equal("Argentina", persisted.CountryName);
        using var deleted = await client.DeleteAsync($"/api/persons/{created.Id}", _token);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await client.GetAsync($"/api/persons/{created.Id}", _token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task InvalidUpdates_DoNotChangePersistedEntities()
    {
        using var client = fixture.CreateClient();
        var country = await CreateCountry(client, "Chile");
        var other = await CreateCountry(client, "Argentina");
        var person = await CreatePerson(client, country.Id);
        var before = await client.GetFromJsonAsync<PersonResponse>($"/api/persons/{person.Id}", _token);
        using var invalidCountry = await client.PutAsJsonAsync($"/api/countries/{country.Id}", new { name = " " }, _token);
        using var invalidPerson = await client.PutAsJsonAsync($"/api/persons/{person.Id}",
            new { name = " ", lastName = " ", countryId = other.Id }, _token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCountry.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPerson.StatusCode);
        Assert.Equal(country, await client.GetFromJsonAsync<CountryResponse>($"/api/countries/{country.Id}", _token));
        Assert.Equal(before, await client.GetFromJsonAsync<PersonResponse>($"/api/persons/{person.Id}", _token));
    }

    [Fact]
    public async Task ReferencedCountry_Returns409UntilPersonIsDeleted()
    {
        using var client = fixture.CreateClient();
        var country = await CreateCountry(client, "Chile");
        var person = await CreatePerson(client, country.Id);
        using var conflict = await client.DeleteAsync($"/api/countries/{country.Id}", _token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("Country.HasPersons", await conflict.Content.ReadAsStringAsync(_token));
        using var deletePerson = await client.DeleteAsync($"/api/persons/{person.Id}", _token);
        Assert.Equal(HttpStatusCode.NoContent, deletePerson.StatusCode);
        using var deleteCountry = await client.DeleteAsync($"/api/countries/{country.Id}", _token);
        Assert.Equal(HttpStatusCode.NoContent, deleteCountry.StatusCode);
    }
}
