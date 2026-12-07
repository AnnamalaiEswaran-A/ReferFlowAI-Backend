using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReferFlow.Application.DTOs;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Exceptions;
using ReferFlow.Infrastructure.Persistence;

namespace ReferFlow.Infrastructure.Services;

public interface IAuthService
{
    Task<AuthResponse> RegisterAsync(RegisterRequest request, CancellationToken ct = default);
    Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct = default);
    Task<string> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct = default);
    Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default);
    Task<UserSummaryDto> GetCurrentUserAsync(Guid userId, CancellationToken ct = default);
}

public static class PasswordHasherHelper
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        return $"v1.{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        var parts = storedHash.Split('.');
        if (parts.Length != 4 || parts[0] != "v1" || !int.TryParse(parts[1], out var iterations))
            return false;

        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

public static class JwtTokenHelper
{
    public static string CreateToken(ApplicationUser user, IConfiguration config, out DateTime expiresAt)
    {
        var secret = config["Jwt:SecretKey"] ?? "ReferFlow_Local_Dev_Super_Secret_Key_Change_In_Production_2026!";
        var issuer = config["Jwt:Issuer"] ?? "ReferFlow";
        var audience = config["Jwt:Audience"] ?? "ReferFlowClient";
        var expiryHours = int.TryParse(config["Jwt:ExpiryHours"], out var h) ? h : 24;
        expiresAt = DateTime.UtcNow.AddHours(expiryHours);

        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var expUnix = new DateTimeOffset(expiresAt).ToUnixTimeSeconds();
        var iatUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = user.Id.ToString(),
            email = user.Email,
            name = user.FullName,
            iss = issuer,
            aud = audience,
            iat = iatUnix,
            exp = expUnix
        }));

        var signingInput = $"{header}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{sig}";
    }

    public static ClaimsPrincipal? ValidateToken(string token, IConfiguration config)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;

        var secret = config["Jwt:SecretKey"] ?? "ReferFlow_Local_Dev_Super_Secret_Key_Change_In_Production_2026!";
        var issuer = config["Jwt:Issuer"] ?? "ReferFlow";
        var audience = config["Jwt:Audience"] ?? "ReferFlowClient";

        var signingInput = $"{parts[0]}.{parts[1]}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expectedSig = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
        var actualSig = Base64UrlDecode(parts[2]);
        if (actualSig is null || !CryptographicOperations.FixedTimeEquals(expectedSig, actualSig))
            return null;

        var payloadBytes = Base64UrlDecode(parts[1]);
        if (payloadBytes is null) return null;

        using var doc = JsonDocument.Parse(payloadBytes);
        var root = doc.RootElement;

        if (root.TryGetProperty("iss", out var issEl) && issEl.GetString() != issuer) return null;
        if (root.TryGetProperty("aud", out var audEl) && audEl.GetString() != audience) return null;
        if (!root.TryGetProperty("exp", out var expEl) || DateTimeOffset.FromUnixTimeSeconds(expEl.GetInt64()) <= DateTimeOffset.UtcNow)
            return null;

        var sub = root.GetProperty("sub").GetString() ?? string.Empty;
        var email = root.TryGetProperty("email", out var emEl) ? emEl.GetString() ?? string.Empty : string.Empty;
        var name = root.TryGetProperty("name", out var nmEl) ? nmEl.GetString() ?? string.Empty : string.Empty;

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, sub),
            new Claim("sub", sub),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Name, name)
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? Base64UrlDecode(string input)
    {
        try
        {
            var s = input.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            return Convert.FromBase64String(s);
        }
        catch { return null; }
    }
}

public class JwtBearerAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IConfiguration _config;

    public JwtBearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration config) : base(options, logger, encoder)
    {
        _config = config;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = null;
        var authHeader = Request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }
        else if (Request.Path.StartsWithSegments("/hubs") && Request.Query.TryGetValue("access_token", out var qToken))
        {
            token = qToken.ToString();
        }

        if (string.IsNullOrWhiteSpace(token))
            return Task.FromResult(AuthenticateResult.NoResult());

        var principal = JwtTokenHelper.ValidateToken(token, _config);
        if (principal is null)
            return Task.FromResult(AuthenticateResult.Fail("Invalid or expired JWT token."));

        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

public class JwtAuthService : IAuthService
{
    private readonly ReferFlowDbContext _db;
    private readonly IConfiguration _config;

    public JwtAuthService(ReferFlowDbContext db, IConfiguration config)
    {
        _db = db;
        _config = config;
    }

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, CancellationToken ct = default)
    {
        var emailNorm = request.Email.Trim().ToUpperInvariant();
        if (await _db.Users.AnyAsync(u => u.NormalizedEmail == emailNorm, ct))
            throw new ConflictException("An account with this email already exists.", "EMAIL_IN_USE");

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            Email = request.Email.Trim(),
            NormalizedEmail = emailNorm,
            FullName = request.FullName.Trim(),
            PasswordHash = PasswordHasherHelper.HashPassword(request.Password)
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);

        _db.UserProfiles.Add(new UserProfile
        {
            UserId = user.Id,
            FullName = user.FullName,
            ContactEmail = user.Email,
            OnboardingCompleted = false
        });

        await _db.SaveChangesAsync(ct);
        return await BuildAuthResponseAsync(user, ct);
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        var emailNorm = request.Email.Trim().ToUpperInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == emailNorm, ct);
        if (user is null || !PasswordHasherHelper.VerifyPassword(request.Password, user.PasswordHash))
            throw new DomainException("Invalid email or password.", "INVALID_CREDENTIALS", 401);

        return await BuildAuthResponseAsync(user, ct);
    }

    public async Task<string> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct = default)
    {
        var emailNorm = request.Email.Trim().ToUpperInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == emailNorm, ct);
        if (user is null)
            return "If an account exists for that email, a reset token has been generated.";

        var rawToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        user.PasswordResetTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        user.PasswordResetTokenExpiresAt = DateTime.UtcNow.AddMinutes(30);
        await _db.SaveChangesAsync(ct);
        return rawToken;
    }

    public async Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        var emailNorm = request.Email.Trim().ToUpperInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == emailNorm, ct)
            ?? throw new NotFoundException("User", request.Email);

        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Token.Trim())));
        if (user.PasswordResetTokenHash != tokenHash || user.PasswordResetTokenExpiresAt < DateTime.UtcNow)
            throw new DomainException("Password reset token is invalid or expired.", "INVALID_RESET_TOKEN");

        user.PasswordHash = PasswordHasherHelper.HashPassword(request.NewPassword);
        user.PasswordResetTokenHash = null;
        user.PasswordResetTokenExpiresAt = null;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<UserSummaryDto> GetCurrentUserAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new NotFoundException("User", userId);
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == user.Id, ct);
        return new UserSummaryDto(user.Id, user.Email, user.FullName, profile?.OnboardingCompleted ?? false);
    }

    private async Task<AuthResponse> BuildAuthResponseAsync(ApplicationUser user, CancellationToken ct)
    {
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == user.Id, ct);
        var jwt = JwtTokenHelper.CreateToken(user, _config, out var expiresAt);
        return new AuthResponse(jwt, expiresAt, new UserSummaryDto(user.Id, user.Email, user.FullName, profile?.OnboardingCompleted ?? false));
    }
}
