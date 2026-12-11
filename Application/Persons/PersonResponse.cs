namespace Application.Persons;

public sealed record PersonResponse(
    Guid Id,
    string Name,
    string LastName,
    Guid CountryId,
    DateTime RecordDate,
    string CountryName);
