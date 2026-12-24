namespace Domain.Shared
{
    public sealed class ValidationResult<TValue> : Result<TValue>, IValidationResult
    {
        private readonly Error[] _errors;

        private ValidationResult(Error[] errors)
            : base(default, false, IValidationResult.ValidationError)
        {
            _errors = ValidationResult.CopyValidatedErrors(errors);
        }

        public Error[] Errors => (Error[])_errors.Clone();

        public static ValidationResult<TValue> WithErrors(Error[] errors) => new(errors);
    }
}
