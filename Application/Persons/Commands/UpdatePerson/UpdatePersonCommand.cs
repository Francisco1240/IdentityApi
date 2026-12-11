using Application.Abstractions.Messaging;

namespace Application.Persons.Commands.UpdatePerson
{
    public sealed record UpdatePersonCommand(Guid Id, string? Name, string? LastName, Guid CountryId)
        : ICommand<PersonResponse>;
}
