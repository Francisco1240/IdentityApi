namespace Application.Administration;

public static class ProtectedRoles
{
    public static readonly Guid Root = Guid.Parse("ca1792eb-8324-46b8-870e-94677814fb5f");
    public static readonly Guid Admin = Guid.Parse("50171188-a87f-47dc-85f2-b94f09445cae");
    public static bool IsProtected(Guid id) => id == Root || id == Admin;
    public static bool Reserved(string name) => name.StartsWith("Identity.", StringComparison.OrdinalIgnoreCase);
}
