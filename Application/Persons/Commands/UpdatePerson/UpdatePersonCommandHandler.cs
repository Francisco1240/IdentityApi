using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Persons.Commands.UpdatePerson
{
    internal sealed class UpdatePersonCommandHandler : ICommandHandler<UpdatePersonCommand, PersonResponse>
    {
        private readonly IRepository<Person> _personRepository;
        private readonly IRepository<Country> _countryRepository;
        private readonly IUnitOfWork _unitOfWork;

        public UpdatePersonCommandHandler(
            IRepository<Person> personRepository,
            IRepository<Country> countryRepository,
            IUnitOfWork unitOfWork)
        {
            _personRepository = personRepository;
            _countryRepository = countryRepository;
            _unitOfWork = unitOfWork;
        }

        public async ValueTask<Result<PersonResponse>> Handle(UpdatePersonCommand request, CancellationToken cancellationToken)
        {
            var person = await _personRepository.GetByIdAsync(request.Id, cancellationToken);
            if (person is null)
            {
                return Result.Failure<PersonResponse>(Error.NotFoundEntity(nameof(Person), request.Id));
            }

            var country = await _countryRepository.GetByIdAsync(request.CountryId, cancellationToken);
            if (country is null)
            {
                return Result.Failure<PersonResponse>(Error.NotFoundEntity(nameof(Country), request.CountryId));
            }

            var result = person.Update(request.Name, request.LastName, country);
            if (result.IsFailure)
            {
                return result is IValidationResult validationResult
                    ? ValidationResult<PersonResponse>.WithErrors(validationResult.Errors)
                    : Result.Failure<PersonResponse>(result.Error);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success(new PersonResponse(
                person.Id, person.Name, person.LastName, person.CountryId, person.RecordDate, country.Name));
        }
    }
}
