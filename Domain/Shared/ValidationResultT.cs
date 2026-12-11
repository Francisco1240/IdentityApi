using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Domain.Shared
{
    public sealed class ValidationResult<TValue> : Result<TValue>, IValidationResult
    {
        private readonly Error[] _errors;

        private ValidationResult(Error[] errors)
            : base(default, false, IValidationResult.ValidationError)
        {
            ArgumentNullException.ThrowIfNull(errors);

            if (errors.Length == 0)
            {
                throw new ArgumentException("At least one validation error is required.", nameof(errors));
            }

            _errors = (Error[])errors.Clone();

            foreach (var error in _errors)
            {
                if (error is null || error == Error.None || error.Type != ErrorType.Validation)
                {
                    throw new ArgumentException("Errors must contain only non-null validation errors other than Error.None.", nameof(errors));
                }
            }
        }

        public Error[] Errors => (Error[])_errors.Clone();

        public static ValidationResult<TValue> WithErrors(Error[] errors) => new(errors);
    }

}
