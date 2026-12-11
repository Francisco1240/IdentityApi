using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Domain.Shared
{
    /// <summary>
    /// Represents a structured domain error.
    /// This pattern works with Result to encapsulate an operation's success or failure.
    /// </summary>
    public class Error : IEquatable<Error>
    {
        // ------------------------
        // Global predefined errors
        // ------------------------

        /// <summary>
        /// No error. Used for successful operations.
        /// </summary>
        public static readonly Error None = new(string.Empty, string.Empty, ErrorType.None);

        /// <summary>
        /// Null values are not allowed.
        /// </summary>
        public static readonly Error NullValue = new("Error.NullValue", "The specified result value is null.", ErrorType.Validation);

        /// <summary>
        /// Resource not found.
        /// </summary>
        public static readonly Error NotFound = new("Error.NotFound", "The requested resource was not found.", ErrorType.NotFound);

        /// <summary>
        /// Data validation error.
        /// </summary>
        public static readonly Error Validation = new("Error.Validation", "One or more validation errors occurred.", ErrorType.Validation);

        /// <summary>
        /// Authorization error.
        /// </summary>
        public static readonly Error Unauthorized = new("Error.Unauthorized", "Authentication is required.", ErrorType.Unauthorized);

        public static readonly Error Forbidden = new("Error.Forbidden", "User is not allowed to perform this action.", ErrorType.Forbidden);

        public static readonly Error Conflict = new("Error.Conflict", "The operation conflicts with the current resource state.", ErrorType.Conflict);

        /// <summary>
        /// Invalid operation error.
        /// </summary>
        public static readonly Error InvalidOperation = new("Error.InvalidOperation", "The requested operation is invalid.");

        // ------------------------
        // Properties
        // ------------------------

        /// <summary>
        /// Unique error code (e.g., "User.NotFound").
        /// Used to identify the error type consistently.
        /// </summary>
        public string Code { get; }

        /// <summary>
        /// Descriptive message for display or logging.
        /// </summary>
        public string Message { get; }

        public ErrorType Type { get; }

        // ------------------------
        // Constructor
        // ------------------------

        public Error(string code, string message, ErrorType type = ErrorType.Failure)
        {
            ArgumentNullException.ThrowIfNull(code);
            ArgumentNullException.ThrowIfNull(message);

            if (!Enum.IsDefined(type))
            {
                throw new ArgumentOutOfRangeException(nameof(type), type, "Type must be a defined ErrorType value.");
            }

            Code = code;
            Message = message;
            Type = type;
        }

        // ------------------------
        // Implicit conversion
        // ------------------------

        /// <summary>
        /// Allows direct conversion of an Error to a string (returns Code).
        /// </summary>
        public static implicit operator string(Error error) => error.Code;

        // ------------------------
        // Equality operators
        // ------------------------

        public static bool operator ==(Error? a, Error? b)
        {
            if (a is null && b is null)
            {
                return true;
            }

            if (a is null || b is null)
            {
                return false;
            }

            return a.Equals(b);
        }

        public static bool operator !=(Error? a, Error? b) => !(a == b);

        // ------------------------
        // Equality methods (Value Object)
        // ------------------------

        public virtual bool Equals(Error? other)
        {
            if (other is null)
            {
                return false;
            }

            return Code == other.Code && Message == other.Message && Type == other.Type;
        }

        public override bool Equals(object? obj) => obj is Error error && Equals(error);

        public override int GetHashCode() => HashCode.Combine(Code, Message, Type);

        public override string ToString() => Code;

        // ------------------------
        // Factory methods for greater flexibility
        // ------------------------

        /// <summary>
        /// Creates a not-found error for a specific entity.
        /// </summary>
        public static Error NotFoundEntity(string entityName, object id) =>
            new($"{entityName}.NotFound", $"{entityName} with ID '{id}' was not found.", ErrorType.NotFound);

        /// <summary>
        /// Creates a validation error for a specific field.
        /// </summary>
        public static Error InvalidField(string fieldName, string message) =>
            new($"Error.Invalid.{fieldName}", message, ErrorType.Validation);
    }
}
