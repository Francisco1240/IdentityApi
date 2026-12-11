
using Domain.Errors;
using Domain.Shared;

namespace Domain.Entities
{
    public sealed class Person
    {
        public Guid Id { get; private set; }
        public string Name { get; private set; } = default!;
        public string LastName { get; private set; } = default!;
        public Guid CountryId { get; private set; }
        public Country Country { get; private set; } = default!;
        public DateTime RecordDate { get; private set; }

        // EF needs a parameterless constructor, which can be private.
        private Person() { }

        private Person(Guid id, string name,string lastName, Guid countryId, DateTime recordDate)
        {
            Id = id;
            Name = name;
            LastName = lastName;
            CountryId = countryId;
            RecordDate = recordDate;
        }

        public static Result<Person> Create(string? name, string? lastName, Country? pais)
        {
            var errors = Validate(name, lastName, pais);
            if (errors.Length > 0)
            {
                return ValidationResult<Person>.WithErrors(errors);
            }

            var person = new Person(Guid.NewGuid(), name!.Trim(), lastName!.Trim(), pais!.Id, DateTime.UtcNow)
            {
                Country = pais
            };

            return Result.Success(person);
        }

        public Result Update(string? name, string? lastName, Country? country)
        {
            var errors = Validate(name, lastName, country);
            if (errors.Length > 0)
            {
                return ValidationResult.WithErrors(errors);
            }

            Name = name!.Trim();
            LastName = lastName!.Trim();
            CountryId = country!.Id;
            Country = country;
            return Result.Success();
        }

        private static Error[] Validate(string? name, string? lastName, Country? pais)
        {
            var errors = new List<Error>();
            var normalizedName = name?.Trim();
            var normalizedLastName = lastName?.Trim();

            if (string.IsNullOrWhiteSpace(normalizedName))
            {
                errors.Add(PersonErrors.NameRequired);
            }
            else if (normalizedName.Length > 100)
            {
                errors.Add(PersonErrors.NameTooLong);
            }

            if (string.IsNullOrWhiteSpace(normalizedLastName))
            {
                errors.Add(PersonErrors.LastNameRequired);
            }
            else if (normalizedLastName.Length > 100)
            {
                errors.Add(PersonErrors.LastNameTooLong);
            }

            if (pais is null)
            {
                errors.Add(PersonErrors.CountryRequired);
            }

            return errors.ToArray();
        }
    }
}
