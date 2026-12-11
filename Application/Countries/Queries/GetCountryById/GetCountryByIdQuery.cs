using Application.Abstractions.Messaging;

namespace Application.Countries.Queries.GetCountryById;

public sealed record GetCountryByIdQuery(Guid Id) : IQuery<CountryResponse>;
