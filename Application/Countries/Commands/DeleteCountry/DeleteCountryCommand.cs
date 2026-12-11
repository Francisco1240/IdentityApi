using Application.Abstractions.Messaging;

namespace Application.Countries.Commands.DeleteCountry
{
    public sealed record DeleteCountryCommand(Guid Id) : ICommand;
}
