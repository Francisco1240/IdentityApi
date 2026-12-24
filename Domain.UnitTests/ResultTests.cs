using Domain.Shared;

namespace Domain.UnitTests;

public sealed class ResultTests
{
    [Fact]
    public void SuccessAndFailure_PreserveTheirContracts()
    {
        Assert.True(Result.Success().IsSuccess);
        Assert.Equal(Error.None, Result.Success().Error);
        var failure = Result.Failure<string>(Error.NotFound);
        Assert.True(failure.IsFailure);
        Assert.Same(Error.NotFound, failure.Error);
        Assert.Throws<InvalidOperationException>(() => failure.Value);
        Assert.Throws<InvalidOperationException>(() => Result.Failure(Error.None));
        Assert.Equal(Error.NullValue, Result.Success<string>(null!).Error);
        Assert.Equal("value", Result.Success("value").Value);
    }

    [Fact]
    public void ValidationErrors_AreDefensivelyCopied()
    {
        var errors = new[] { Error.Validation };
        var result = ValidationResult.WithErrors(errors);
        var generic = ValidationResult<string>.WithErrors(errors);
        errors[0] = Error.NotFound;
        result.Errors[0] = Error.Conflict;
        generic.Errors[0] = Error.Conflict;
        Assert.Equal(Error.Validation, Assert.Single(result.Errors));
        Assert.Equal(Error.Validation, Assert.Single(generic.Errors));
        Assert.Throws<ArgumentException>(() => ValidationResult.WithErrors([]));
        Assert.Throws<ArgumentException>(() => ValidationResult<string>.WithErrors([Error.NotFound]));
    }

    [Fact]
    public void ErrorEquality_IncludesCodeMessageAndType()
    {
        var first = new Error("code", "message", ErrorType.Validation);
        var same = new Error("code", "message", ErrorType.Validation);
        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, new Error("code", "message", ErrorType.Conflict));
    }
}
