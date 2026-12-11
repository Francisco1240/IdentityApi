using Application.Abstractions.Messaging;

namespace Application.Persons.Queries.GetPersonById;

public sealed record GetPersonByIdQuery(Guid Id) : IQuery<PersonResponse>;
