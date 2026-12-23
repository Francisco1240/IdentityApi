namespace Application.Users;

public static class PasswordPolicy
{
    public const int MinimumScalars = 15;
    public const int MaximumScalars = 128;
    // A Unicode scalar may occupy two UTF-16 code units.
    public const int MaximumInputLength = 2 * MaximumScalars;
}
