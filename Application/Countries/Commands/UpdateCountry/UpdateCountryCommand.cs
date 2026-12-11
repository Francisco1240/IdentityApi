using Application.Abstractions.Messaging;

namespace Application.Countries.Commands.UpdateCountry
{
    public sealed record UpdateCountryCommand(Guid Id, string? Name) : ICommand<CountryResponse>;
}
