using System.Security.Claims;
using ReferFlow.Application.Interfaces;

namespace ReferFlow.Api.Services;

public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _http;

    public CurrentUserService(IHttpContextAccessor http)
    {
        _http = http;
    }

    public bool IsAuthenticated => _http.HttpContext?.User?.Identity?.IsAuthenticated == true;

    public Guid UserId
    {
        get
        {
            var raw = _http.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                      ?? _http.HttpContext?.User?.FindFirstValue("sub");
            return Guid.TryParse(raw, out var id)
                ? id
                : throw new UnauthorizedAccessException("User identity claim is missing.");
        }
    }

    public string Email => _http.HttpContext?.User?.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
}
