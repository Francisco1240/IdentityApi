namespace WebApi.Contracts.Persons
{
    public sealed record UpdatePersonRequest(string? Name, string? LastName, Guid CountryId);
}
