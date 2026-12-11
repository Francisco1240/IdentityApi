using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Countries.Commands.CreateCountry
{
    internal sealed class CreateCountryCommandHandler : ICommandHandler<CreateCountryCommand, CountryResponse>
    {
        private readonly IRepository<Country> _repository;
        private readonly IUnitOfWork _unitOfWork;

        public CreateCountryCommandHandler(
            IUnitOfWork unitOfWork,
            IRepository<Country> respository
        )
        {
            _unitOfWork = unitOfWork;
            _repository = respository;
        }

        public async ValueTask<Result<CountryResponse>> Handle(CreateCountryCommand request, CancellationToken cancellationToken)
        {
            var countryResult = Country.Create(request.Name);

            if (countryResult.IsFailure)
            {
                return countryResult is IValidationResult validationResult
                    ? ValidationResult<CountryResponse>.WithErrors(validationResult.Errors)
                    : Result.Failure<CountryResponse>(countryResult.Error);
            }

            var country = countryResult.Value;

            _repository.Add(country);

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success(new CountryResponse(country.Id, country.Name));
        }
    }
}
