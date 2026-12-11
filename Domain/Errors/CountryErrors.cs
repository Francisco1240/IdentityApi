using Domain.Shared;

namespace Domain.Errors
{
    public static class CountryErrors
    {
        public static readonly Error HasPersons = new(
            "Country.HasPersons",
            "Country cannot be deleted because it has associated persons.",
            ErrorType.Conflict);

        public static readonly Error NameRequired = new(
            "Country.NameRequired", "Country name is required.", ErrorType.Validation);

        public static readonly Error NameTooLong = new(
            "Country.NameTooLong", "Country name must not exceed 100 characters.", ErrorType.Validation);
    }
}
