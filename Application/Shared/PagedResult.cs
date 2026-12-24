namespace Application.Shared;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, long TotalCount);

internal static class Pagination
{
    internal static bool IsValid(int page, int size) =>
        page > 0 && size is >= 1 and <= 100 && (long)(page - 1) * size <= int.MaxValue;
}
