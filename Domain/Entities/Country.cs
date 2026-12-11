
using Domain.Errors;
using Domain.Shared;

namespace Domain.Entities
{
    public sealed class Country
    {
        public Guid Id { get; private set; }
        public string Name { get; private set; } = default!;

        private Country() { }

        Country (Guid id, string name)
        {
            Id = id;
            Name = name;
        }

        public static Result<Country> Create(string? name)
        {
            var errors = ValidateName(name);
            if (errors.Length > 0)
            {
                return ValidationResult<Country>.WithErrors(errors);
            }

            return Result.Success(new Country(Guid.NewGuid(), name!.Trim()));
        }

        public Result Update(string? name)
        {
            var errors = ValidateName(name);
            if (errors.Length > 0)
            {
                return ValidationResult.WithErrors(errors);
            }

            Name = name!.Trim();
            return Result.Success();
        }

        private static Error[] ValidateName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new[] { CountryErrors.NameRequired };
            }

            var normalizedName = name.Trim();

            if (normalizedName.Length > 100)
            {
                return new[] { CountryErrors.NameTooLong };
            }

            return Array.Empty<Error>();
        }
    }
}
