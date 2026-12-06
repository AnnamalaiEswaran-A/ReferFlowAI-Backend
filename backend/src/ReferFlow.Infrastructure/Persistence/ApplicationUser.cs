using ReferFlow.Domain.Common;

namespace ReferFlow.Infrastructure.Persistence;

public class ApplicationUser : BaseEntity
{
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public bool EmailConfirmed { get; set; } = true;
    public string? PasswordResetTokenHash { get; set; }
    public DateTime? PasswordResetTokenExpiresAt { get; set; }
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
}
