using Application.Abstractions.Messaging;
using Domain.Entities;
using Domain.Repositories;
using Domain.Shared;

namespace Application.Persons.Commands.DeletePerson
{
    internal sealed class DeletePersonCommandHandler : ICommandHandler<DeletePersonCommand>
    {
        private readonly IRepository<Person> _repository;
        private readonly IUnitOfWork _unitOfWork;

        public DeletePersonCommandHandler(
            IRepository<Person> repository,
            IUnitOfWork unitOfWork)
        {
            _repository = repository;
            _unitOfWork = unitOfWork;
        }

        public async ValueTask<Result> Handle(DeletePersonCommand request, CancellationToken cancellationToken)
        {
            var entity = await _repository.GetByIdAsync(request.Id, cancellationToken);
            if (entity is null)
            {
                return Result.Failure(Error.NotFoundEntity(nameof(Person), request.Id));
            }

            _repository.Remove(entity);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result.Success();
        }
    }
}
