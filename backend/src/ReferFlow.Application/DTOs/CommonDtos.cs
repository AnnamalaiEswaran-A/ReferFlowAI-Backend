namespace ReferFlow.Application.DTOs;

public record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

public record DateRangeQuery(DateTime? From = null, DateTime? To = null);

public record ApiErrorResponse(string Code, string Message, IDictionary<string, string[]>? Errors = null);
