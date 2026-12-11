using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Persons.Queries.GetPersonById;

internal sealed class GetPersonByIdQueryHandler : IQueryHandler<GetPersonByIdQuery, PersonResponse>
{
    private readonly IPersonRepository _repository;

    public GetPersonByIdQueryHandler(IPersonRepository repository) =>
        _repository = repository;

    public async ValueTask<Result<PersonResponse>> Handle(GetPersonByIdQuery request, CancellationToken cancellationToken)
    {
        Person? person = await _repository.GetByIdWithCountryAsync(request.Id, cancellationToken);

        return person is null
            ? Result.Failure<PersonResponse>(Error.NotFoundEntity(nameof(Person), request.Id))
            : Result.Success(new PersonResponse(
                person.Id,
                person.Name,
                person.LastName,
                person.CountryId,
                person.RecordDate,
                person.Country.Name));
    }
}
