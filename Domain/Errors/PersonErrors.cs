using Domain.Shared;

namespace Domain.Errors
{
    public static class PersonErrors
    {
        public static readonly Error NameRequired = new(
            "Person.NameRequired", "Person name is required.", ErrorType.Validation);

        public static readonly Error NameTooLong = new(
            "Person.NameTooLong", "Person name must not exceed 100 characters.", ErrorType.Validation);

        public static readonly Error LastNameRequired = new(
            "Person.LastNameRequired", "Person last name is required.", ErrorType.Validation);

        public static readonly Error LastNameTooLong = new(
            "Person.LastNameTooLong", "Person last name must not exceed 100 characters.", ErrorType.Validation);

        public static readonly Error CountryRequired = new(
            "Person.CountryRequired", "Person country is required.", ErrorType.Validation);
    }
}
