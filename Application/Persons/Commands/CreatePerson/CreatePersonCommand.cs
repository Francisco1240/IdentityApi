using Application.Abstractions.Messaging;

namespace Application.Persons.Commands.CreatePerson
{
    public sealed record CreatePersonCommand(
        string? Name,
        string? LastName,
        Guid CountryId) : ICommand<PersonResponse>;
}
