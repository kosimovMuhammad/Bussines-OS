using BusinessOS.Domain.Entities;

namespace BusinessOS.Application.ViewModels.Users;

public record UserDto(
    string Id,
    string CompanyId,
    string Name,
    string Email,
    string Role,
    string? AvatarUrl,
    string? CoverUrl,
    string Status,
    DateTime? LastLoginAt,
    DateTime CreatedAt,
    bool HasPassword,
    bool IsPlatformAdmin,
    // false = invited user who still has to fill in their profile (the UI shows that form first)
    bool ProfileCompleted = true,
    string? BranchId = null,
    string? Phone = null,
    DateOnly? BirthDate = null,
    string? Address = null)
{
    public static UserDto From(User user) => new(
        user.Id,
        user.CompanyId,
        user.Name,
        user.Email,
        user.Role.ToString(),
        user.AvatarUrl,
        user.CoverUrl,
        user.Status.ToString(),
        user.LastLoginAt,
        user.CreatedAt,
        user.PasswordHash is not null,
        user.IsPlatformAdmin,
        user.ProfileCompletedAt is not null,
        user.BranchId,
        user.Phone,
        user.BirthDate,
        user.Address);
}
