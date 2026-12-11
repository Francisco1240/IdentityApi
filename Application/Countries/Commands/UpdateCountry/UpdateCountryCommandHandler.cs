using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Countries.Commands.UpdateCountry
{
    internal sealed class UpdateCountryCommandHandler : ICommandHandler<UpdateCountryCommand, CountryResponse>
    {
        private readonly IRepository<Country> _repository;
        private readonly IUnitOfWork _unitOfWork;

        public UpdateCountryCommandHandler(IRepository<Country> repository, IUnitOfWork unitOfWork)
        {
            _repository = repository;
            _unitOfWork = unitOfWork;
        }

        public async ValueTask<Result<CountryResponse>> Handle(UpdateCountryCommand request, CancellationToken cancellationToken)
        {
            var country = await _repository.GetByIdAsync(request.Id, cancellationToken);
            if (country is null)
            {
                return Result.Failure<CountryResponse>(Error.NotFoundEntity(nameof(Country), request.Id));
            }

            var result = country.Update(request.Name);
            if (result.IsFailure)
            {
                return result is IValidationResult validationResult
                    ? ValidationResult<CountryResponse>.WithErrors(validationResult.Errors)
                    : Result.Failure<CountryResponse>(result.Error);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success(new CountryResponse(country.Id, country.Name));
        }
    }
}
