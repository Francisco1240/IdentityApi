using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Persons.Commands.CreatePerson
{
    internal sealed class CreatePersonCommandHandler : ICommandHandler<CreatePersonCommand, PersonResponse>
    {
        private readonly IRepository<Country> _countryRepository;
        private readonly IRepository<Person> _personRepository;
        private readonly IUnitOfWork _unitOfWork;

        public CreatePersonCommandHandler(
            IRepository<Country> countryRepository,
            IRepository<Person> personRepository,
            IUnitOfWork unitOfWork)
        {
            _countryRepository = countryRepository;
            _personRepository = personRepository;
            _unitOfWork = unitOfWork;
        }

        public async ValueTask<Result<PersonResponse>> Handle(CreatePersonCommand request, CancellationToken cancellationToken)
        {
            var country = await _countryRepository.GetByIdAsync(request.CountryId, cancellationToken);

            if (country is null)
            {
                return Result.Failure<PersonResponse>(Error.NotFoundEntity(nameof(Country), request.CountryId));
            }

            var personResult = Person.Create(request.Name, request.LastName, country);

            if (personResult.IsFailure)
            {
                return personResult is IValidationResult validationResult
                    ? ValidationResult<PersonResponse>.WithErrors(validationResult.Errors)
                    : Result.Failure<PersonResponse>(personResult.Error);
            }

            var person = personResult.Value;

            _personRepository.Add(person);

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success(new PersonResponse(
                person.Id,
                person.Name,
                person.LastName,
                person.CountryId,
                person.RecordDate,
                country.Name));
        }
    }
}
