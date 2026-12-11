using Domain.Entities;
using Domain.Errors;
using Domain.Shared;

namespace Domain.UnitTests.Entities;

public class CountryTests
{
    // Intent: update and normalize the name without replacing the identity.
    [Theory]
    [InlineData("  Argentina  ", "Argentina")]
    [InlineData("Chile", "Chile")]
    public void Update_WithValidName_UpdatesNameAndPreservesId(string name, string expected)
    {
        // Arrange
        var country = Country.Create("Chile").Value;
        var id = country.Id;

        // Act
        var result = country.Update(name);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(expected, country.Name);
        Assert.Equal(id, country.Id);
    }

    // Intent: apply the limit after Trim, accepting exactly 100 characters.
    [Fact]
    public void Update_With100CharactersAndOuterSpaces_ReturnsSuccess()
    {
        var country = Country.Create("Chile").Value;
        var name = new string('a', 100);

        var result = country.Update("  " + name + "  ");

        Assert.True(result.IsSuccess);
        Assert.Equal(name, country.Name);
    }

    // Intent: preserve the previous state and return the specific error for any invalid name.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too-long")]
    public void Update_WithInvalidName_ReturnsValidationAndPreservesState(string? input)
    {
        // Arrange: the marker also covers the first length beyond the allowed limit.
        var country = Country.Create("Chile").Value;
        var id = country.Id;
        var name = input == "too-long" ? new string('a', 101) : input;
        var expected = input == "too-long" ? CountryErrors.NameTooLong : CountryErrors.NameRequired;

        // Act
        var result = country.Update(name);

        // Assert: even the identifier must remain unchanged on failure.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        Assert.Equal(expected.Code, Assert.Single(validation.Errors).Code);
        Assert.Equal("Chile", country.Name);
        Assert.Equal(id, country.Id);
    }

    // Intent: a valid name should create a country with its own identity.
    [Fact]
    public void Create_WithValidName_ReturnsSuccess()
    {
        // Arrange: provide a nonempty name within the 100-character limit.
        const string name = "Chile";

        // Act: call the factory that validates and constructs the entity.
        var result = Country.Create(name);

        // Assert: verify success before accessing Value.
        Assert.True(result.IsSuccess);
        // Preserve the valid name and generate an identifier other than Guid.Empty.
        Assert.Equal(name, result.Value.Name);
        Assert.NotEqual(Guid.Empty, result.Value.Id);
    }

    // Intent: prevent countries without names and report the violated rule.
    [Fact]
    public void Create_WithEmptyName_ReturnsNameRequiredValidationError()
    {
        // Arrange: an empty string violates the required-name rule.
        var name = string.Empty;

        // Act: the factory should return a validation failure without throwing an exception.
        var result = Country.Create(name);

        // Assert: the overall result must indicate a validation failure.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        // The general error is not enough: verify that the specific errors are preserved.
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        // Expect exactly one error: the name is missing, and no other rule is violated.
        var error = Assert.Single(validation.Errors);
        // Compare the stable error code without coupling the test to the message wording.
        Assert.Equal(CountryErrors.NameRequired.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: reject names exceeding the maximum length before attempting persistence.
    [Fact]
    public void Create_WithNameLongerThan100Characters_ReturnsNameTooLongValidationError()
    {
        // Arrange: 101 characters is the first length beyond the maximum of 100.
        var name = new string('a', 101);

        // Act: request creation with a name that is too long.
        var result = Country.Create(name);

        // Assert: expect a validation failure that preserves the length-rule details.
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error.Type);
        var validation = Assert.IsAssignableFrom<IValidationResult>(result);
        // The name is nonempty: the only expected error is NameTooLong, not NameRequired.
        var error = Assert.Single(validation.Errors);
        Assert.Equal(CountryErrors.NameTooLong.Code, error.Code);
        Assert.Equal(ErrorType.Validation, error.Type);
    }

    // Intent: accept a valid name with surrounding spaces and normalize it during creation.
    [Fact]
    public void Create_WithLeadingAndTrailingSpaces_TrimsName()
    {
        // Arrange: add spaces at both ends to verify Trim behavior.
        const string name = "  Chile  ";

        // Act: the factory validates and normalizes the supplied name.
        var result = Country.Create(name);

        // Assert: expect success and the name "Chile", without surrounding spaces.
        Assert.True(result.IsSuccess);
        Assert.Equal("Chile", result.Value.Name);
    }
}
