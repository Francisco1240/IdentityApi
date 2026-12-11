using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Countries.Queries.GetCountryById;

internal sealed class GetCountryByIdQueryHandler : IQueryHandler<GetCountryByIdQuery, CountryResponse>
{
    private readonly IRepository<Country> _repository;

    public GetCountryByIdQueryHandler(IRepository<Country> repository) =>
        _repository = repository;

    public async ValueTask<Result<CountryResponse>> Handle(GetCountryByIdQuery request, CancellationToken cancellationToken)
    {
        Country? country = await _repository.GetByIdAsync(request.Id, cancellationToken);

        return country is null
            ? Result.Failure<CountryResponse>(Error.NotFoundEntity(nameof(Country), request.Id))
            : Result.Success(new CountryResponse(country.Id, country.Name));
    }
}
