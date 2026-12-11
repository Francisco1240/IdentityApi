using Application.Abstractions.Messaging;

namespace Application.Persons.Commands.DeletePerson
{
    public sealed record DeletePersonCommand(Guid Id) : ICommand;
}
