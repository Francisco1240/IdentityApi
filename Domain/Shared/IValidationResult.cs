
namespace Domain.Shared
{
    public interface IValidationResult
    {
        public static readonly Error ValidationError = new("ValidationError", "A validation problem occurred.", ErrorType.Validation);
        Error[] Errors { get; }
    }
}
