using Application.Abstractions.Messaging;

namespace Application.Countries.Commands.CreateCountry
{
    public sealed record CreateCountryCommand(string Name) : ICommand<CountryResponse>;
}
