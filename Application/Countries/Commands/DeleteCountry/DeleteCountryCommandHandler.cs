using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Errors;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Countries.Commands.DeleteCountry
{
    internal sealed class DeleteCountryCommandHandler : ICommandHandler<DeleteCountryCommand>
    {
        private readonly IRepository<Country> _repository;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IPersonRepository _personRepository;

        public DeleteCountryCommandHandler(
            IRepository<Country> repository,
            IUnitOfWork unitOfWork,
            IPersonRepository personRepository)
        {
            _repository = repository;
            _unitOfWork = unitOfWork;
            _personRepository = personRepository;
        }

        public async ValueTask<Result> Handle(DeleteCountryCommand request, CancellationToken cancellationToken)
        {
            var entity = await _repository.GetByIdAsync(request.Id, cancellationToken);
            if (entity is null)
            {
                return Result.Failure(Error.NotFoundEntity(nameof(Country), request.Id));
            }

            if (await _personRepository.ExistsByCountryIdAsync(request.Id, cancellationToken))
            {
                return Result.Failure(CountryErrors.HasPersons);
            }

            _repository.Remove(entity);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success();
        }
    }
}
