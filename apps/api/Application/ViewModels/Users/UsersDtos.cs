using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Users;

public record UpdateUserRequest(string? Name, string? AvatarUrl, string? CoverUrl, UserStatus? Status);

// RbacRoleId optionally assigns a custom RBAC role in one shot; when omitted, the invited
// user's role is resolved from the legacy Role via SystemRoles.ForLegacyRole (see UsersService).
// The inviter only needs email, role and (optionally) branch; the invited person fills in their own name,
// phone, birth date and address on first sign-in (CompleteProfileRequest). Name is kept as an optional hint.
public record InviteUserRequest(string? Name, string Email, Role? Role, string? RbacRoleId = null, string? BranchId = null);

// First sign-in of an invited user. Email, role and branch are fixed by the invite and not part of this.
public record CompleteProfileRequest(string Name, string Phone, DateOnly BirthDate, string Address, string Password);

public record UpdateRoleRequest(Role Role, string? RbacRoleId = null);

// For a user who was invited and logged in with an email code and has no password yet.
// Distinct from ChangePasswordRequest, which requires proving knowledge of the current one.
public record SetPasswordRequest(string NewPassword);

public record ChangePasswordRequest(string CurrentPassword, string NewPassword);

// Email is also the login identifier, so changing it goes through the same style of
// code-verification as registration/invite (see AuthService) rather than applying immediately.
public record RequestEmailChangeRequest(string NewEmail);

public record ConfirmEmailChangeRequest(string Code);

public class UpdateUserRequestValidator : AbstractValidator<UpdateUserRequest>
{
    public UpdateUserRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().When(x => x.Name is not null);
        RuleFor(x => x.Status).IsInEnum().When(x => x.Status is not null);
    }
}

public class InviteUserRequestValidator : AbstractValidator<InviteUserRequest>
{
    public InviteUserRequestValidator()
    {
        RuleFor(x => x.Name).MaximumLength(200).When(x => x.Name is not null);
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Role).IsInEnum().When(x => x.Role is not null);
        RuleFor(x => x.Role).NotEqual(Role.Owner).WithMessage("An owner cannot be invited; transfer ownership instead");
    }
}

public class CompleteProfileRequestValidator : AbstractValidator<CompleteProfileRequest>
{
    public const int MinAge = 14;
    public const int MaxAge = 100;

    public CompleteProfileRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        // Digits with an optional leading +, spaces/dashes/brackets allowed for readability: 9-15 digits in total.
        RuleFor(x => x.Phone).NotEmpty().Matches(@"^\+?[0-9\s\-()]{9,20}$")
            .Must(p => p.Count(char.IsDigit) is >= 9 and <= 15).WithMessage("Phone must have 9 to 15 digits");
        RuleFor(x => x.BirthDate)
            .Must(d => Age(d) is >= MinAge and <= MaxAge).WithMessage($"Age must be between {MinAge} and {MaxAge}");
        RuleFor(x => x.Address).NotEmpty().MaximumLength(500);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8);
    }

    public static int Age(DateOnly birthDate)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var age = today.Year - birthDate.Year;
        return birthDate > today.AddYears(-age) ? age - 1 : age;
    }
}

public class UpdateRoleRequestValidator : AbstractValidator<UpdateRoleRequest>
{
    public UpdateRoleRequestValidator()
    {
        RuleFor(x => x.Role).IsInEnum();
    }
}

public class SetPasswordRequestValidator : AbstractValidator<SetPasswordRequest>
{
    public SetPasswordRequestValidator()
    {
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8);
    }
}

public class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    public ChangePasswordRequestValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8);
    }
}

public record BulkInviteUsersRequest(List<InviteUserRequest> Users);

public record BulkInviteResultItem(string Email, bool Success, string? Error, string? UserId);

public record BulkInviteResult(int SuccessCount, int FailureCount, IReadOnlyList<BulkInviteResultItem> Results)
{
    public static BulkInviteResult From(IReadOnlyList<BulkInviteResultItem> results) =>
        new(results.Count(r => r.Success), results.Count(r => !r.Success), results);
}

public class RequestEmailChangeRequestValidator : AbstractValidator<RequestEmailChangeRequest>
{
    public RequestEmailChangeRequestValidator()
    {
        RuleFor(x => x.NewEmail).NotEmpty().EmailAddress();
    }
}

public class ConfirmEmailChangeRequestValidator : AbstractValidator<ConfirmEmailChangeRequest>
{
    public ConfirmEmailChangeRequestValidator()
    {
        RuleFor(x => x.Code).NotEmpty().Length(6);
    }
}

public class BulkInviteUsersRequestValidator : AbstractValidator<BulkInviteUsersRequest>
{
    public BulkInviteUsersRequestValidator()
    {
        RuleFor(x => x.Users).NotEmpty().Must(u => u.Count <= 200).WithMessage("A bulk operation is limited to 200 users at a time");
        RuleForEach(x => x.Users).SetValidator(new InviteUserRequestValidator());
    }
}
