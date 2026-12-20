namespace Domain.Shared
{
    public sealed class ValidationResult : Result, IValidationResult
    {
        private readonly Error[] _errors;

        private ValidationResult(Error[] errors)
            : base(false, IValidationResult.ValidationError)
        {
            _errors = CopyValidatedErrors(errors);
        }

        public Error[] Errors => (Error[])_errors.Clone();

        public static ValidationResult WithErrors(Error[] errors) => new(errors);

        internal static Error[] CopyValidatedErrors(Error[] errors)
        {
            ArgumentNullException.ThrowIfNull(errors);
            if (errors.Length == 0)
                throw new ArgumentException("At least one validation error is required.", nameof(errors));

            var copy = (Error[])errors.Clone();
            foreach (var error in copy)
            {
                if (error is null || error == Error.None || error.Type != ErrorType.Validation)
                    throw new ArgumentException("Errors must contain only non-null validation errors other than Error.None.", nameof(errors));
            }

            return copy;
        }
    }
}
