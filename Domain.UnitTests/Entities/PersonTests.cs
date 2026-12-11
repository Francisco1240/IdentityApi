using Domain.Entities;
using Domain.Errors;
using Domain.Shared;

namespace Domain.UnitTests.Entities;

public class PersonTests
{
    // Intent: change editable fields and country while preserving identity and creation date.
    [Fact]
    public void Update_WithValidData_NormalizesFieldsAndPreservesIdentityAndDate()
    {
        // Arrange
        var originalCountry = Country.Create("Chile").Value;
        var newCountry = Country.Create("Argentina").Value;
        var person = Person.Create("Francisco", "Bustos", originalCountry).Value;
        var id = person.Id;
        var recordDate = person.RecordDate;

        // Act
        var result = person.Update("  Francisco Javier  ", "  Perez  ", newCountry);

        // Assert: the navigation property and foreign key must refer to the same country.
        Assert.True(result.IsSuccess);
        Assert.Equal("Francisco Javier", person.Name);
        Assert.Equal("Perez", person.LastName);
        Assert.Equal(newCountry.Id, person.CountryId);
        Assert.Same(newCountry, person.Country);
        Assert.Equal(id, person.Id);
        Assert.Equal(recordDate, person.RecordDate);
        Assert.Equal(DateTimeKind.Utc, person.RecordDate.Kind);
    }

    // Intent: accept the length limit for both fields after trimming surrounding spaces.
    [Fact]
    public void Update_With100CharacterNamesAndOuterSpaces_ReturnsSuccess()
    {
        var country = Country.Create("Chile").Value;
        var person = Person.Create("Francisco", "Bustos", country).Value;
        var name = new string('a', 100);
        var lastName = new string('b', 100);

        var result = person.Update(" " + name + " ", " " + lastName + " ", country);

        Assert.True(result.IsSuccess);
        Assert.Equal(name, person.Name);
        Assert.Equal(lastName, person.LastName);
    }

    public static IEnumerable<object?[]> InvalidUpdates()
    {
        yield return new object?[] { null, "Perez", false, new[] { PersonErrors.NameRequired.Code } };
        yield return new object?[] { "", "Perez", false, new[] { PersonErrors.NameRequired.Code } };
        yield return new object?[] { "   ", "Perez", false, new[] { PersonErrors.NameRequired.Code } };
        yield return new object?[] { new string('a', 101), "Perez", false, new[] { PersonErrors.NameTooLong.Code } };
        yield return new object?[] { "Francisco Javier", null, false, new[] { PersonErrors.LastNameRequired.Code } };
        yield return new object?[] { "Francisco Javier", "", false, new[] { PersonErrors.LastNameRequired.Code } };
        yield return new object?[] { "Francisco Javier", "   ", false, new[] { PersonErrors.LastNameRequired.Code } };
        yield return new object?[] { "Francisco Javier", new string('a', 101), false, new[] { PersonErrors.LastNameTooLong.Code } };
        yield return new object?[] { "Francisco Javier", "Perez", true, new[] { PersonErrors.CountryRequired.Code } };
        yield return new object?[] { "", new string('a', 101), true,
            new[] { PersonErrors.NameRequired.Code, PersonErrors.LastNameTooLong.Code, PersonErrors.CountryRequired.Code } };
    }

    // Intent: detect each rule and collect errors without applying partial changes.
    [Theory]
    [MemberData(nameof(InvalidUpdates))]
    public void Update_WithInvalidData_ReturnsSpecificErrorsAndPreservesEntireState(
        string? name, string? lastName, bool missingCountry, string[] expectedCodes)
    {
        // Arrange: propose actual changes to detect mutations before validation.
        var originalCountry = Country.Create("Chile").Value;
        var newCountry = Country.Create("Argentina").Value;
        var person = Person.Create("Francisco", "Bustos", originalCountry).Value;
        var id = person.Id;
        var recordDate = person.RecordDate;

        // Act
        var result = person.Update(name, lastName, missingCountry ? null : newCountry);

        // Assert: preserve the exact set of errors and leave every field unchanged.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        Assert.Equal(expectedCodes.OrderBy(code => code),
            validation.Errors.Select(error => error.Code).OrderBy(code => code));
        Assert.All(validation.Errors, error => Assert.Equal(ErrorType.Validation, error.Type));
        Assert.Equal("Francisco", person.Name);
        Assert.Equal("Bustos", person.LastName);
        Assert.Equal(originalCountry.Id, person.CountryId);
        Assert.Same(originalCountry, person.Country);
        Assert.Equal(id, person.Id);
        Assert.Equal(recordDate, person.RecordDate);
        Assert.Equal(DateTimeKind.Utc, person.RecordDate.Kind);
    }

    // Intent: create a valid person with an identity, country, and UTC date without a database.
    [Fact]
    public void Create_WithValidData_ReturnsSuccess()
    {
        // Arrange: create the country through its public factory.
        var country = Country.Create("Chile").Value;

        // Act
        var result = Person.Create("Francisco", "Bustos", country);

        // Assert: access Value only after checking success.
        Assert.True(result.IsSuccess);
        Assert.NotEqual(Guid.Empty, result.Value.Id);
        Assert.Equal("Francisco", result.Value.Name);
        Assert.Equal("Bustos", result.Value.LastName);
        Assert.Equal(country.Id, result.Value.CountryId);
        Assert.Same(country, result.Value.Country);
        Assert.NotEqual(default(DateTime), result.Value.RecordDate);
        Assert.Equal(DateTimeKind.Utc, result.Value.RecordDate.Kind);
    }

    // Intent: reject an empty name and preserve the specific required-field error code.
    [Fact]
    public void Create_WithEmptyName_ReturnsNameRequiredValidationError()
    {
        // Arrange: keep the other fields valid to isolate this rule.
        var country = Country.Create("Chile").Value;
        var name = string.Empty;

        // Act
        var result = Person.Create(name, "Bustos", country);

        // Assert: expect exactly one validation error, not just a generic failure.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var error = Assert.Single(validation.Errors);
        Assert.Equal(PersonErrors.NameRequired.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: prevent a 101-character name from exceeding the persistence limit.
    [Fact]
    public void Create_WithNameLongerThan100Characters_ReturnsNameTooLongValidationError()
    {
        // Arrange: use the first length beyond the allowed maximum.
        var country = Country.Create("Chile").Value;
        var name = new string('a', 101);

        // Act
        var result = Person.Create(name, "Bustos", country);

        // Assert: report excessive length, not a missing name.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var error = Assert.Single(validation.Errors);
        Assert.Equal(PersonErrors.NameTooLong.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: require a last name independently of whether the first name is valid.
    [Fact]
    public void Create_WithEmptyLastName_ReturnsLastNameRequiredValidationError()
    {
        // Arrange
        var country = Country.Create("Chile").Value;
        var lastName = string.Empty;

        // Act
        var result = Person.Create("Francisco", lastName, country);

        // Assert: the code identifies the last name as the invalid field.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var error = Assert.Single(validation.Errors);
        Assert.Equal(PersonErrors.LastNameRequired.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: apply the 100-character maximum to the last name as well.
    [Fact]
    public void Create_WithLastNameLongerThan100Characters_ReturnsLastNameTooLongValidationError()
    {
        // Arrange
        var country = Country.Create("Chile").Value;
        var lastName = new string('a', 101);

        // Act
        var result = Person.Create("Francisco", lastName, country);

        // Assert: the last-name length rule must retain its own error code.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var error = Assert.Single(validation.Errors);
        Assert.Equal(PersonErrors.LastNameTooLong.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: a null country must produce a failed Result, not an exception.
    [Fact]
    public void Create_WithNullCountry_ReturnsCountryRequiredValidationError()
    {
        // Arrange: both names are valid; only the country is missing.
        Country? country = null;

        // Act: if the factory throws an exception, xUnit fails this test.
        var result = Person.Create("Francisco", "Bustos", country);

        // Assert
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var error = Assert.Single(validation.Errors);
        Assert.Equal(PersonErrors.CountryRequired.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: store normalized first and last names without surrounding spaces.
    [Fact]
    public void Create_WithLeadingAndTrailingSpaces_TrimsNameAndLastName()
    {
        // Arrange
        var country = Country.Create("Chile").Value;
        const string name = "  Francisco  ";
        const string lastName = "  Bustos  ";

        // Act
        var result = Person.Create(name, lastName, country);

        // Assert: both fields must be normalized, not just the first name.
        Assert.True(result.IsSuccess);
        Assert.Equal("Francisco", result.Value.Name);
        Assert.Equal("Bustos", result.Value.LastName);
    }

    // Intent: report all invalid fields in a single response.
    [Fact]
    public void Create_WithMultipleInvalidFields_ReturnsAllValidationErrors()
    {
        // Arrange: the name and country are missing, and the last name exceeds the maximum.
        var name = string.Empty;
        var lastName = new string('a', 101);
        Country? country = null;

        // Act
        var result = Person.Create(name, lastName, country);

        // Assert: verify the exact set without requiring a particular presentation order.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        var errors = validation.Errors;
        Assert.Equal(3, errors.Length);
        Assert.Contains(errors, error => error.Code == PersonErrors.NameRequired.Code);
        Assert.Contains(errors, error => error.Code == PersonErrors.LastNameTooLong.Code);
        Assert.Contains(errors, error => error.Code == PersonErrors.CountryRequired.Code);
        Assert.All(errors, error => Assert.Equal(ErrorType.Validation, error.Type));
    }
}
