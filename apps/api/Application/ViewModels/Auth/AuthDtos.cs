using BusinessOS.Application.Constants;
using BusinessOS.Application.ViewModels.Users;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Auth;

// Role is the optional onboarding survey answer ("what do you do"), not a permission:
// whoever registers a company always becomes its Owner. Phone is the owner's contact number.
public record RegisterRequest(string CompanyName, string Name, string Email, string Password, string? Role = null, string? Phone = null);

public record LoginRequest(string Email, string Password);

public record LoginWithCodeRequest(string Email, string Code);

public record VerifyEmailRequest(string Email, string Code);

public record ResendVerificationRequest(string Email);

public record ResendInviteCodeRequest(string Email);

// Forgot password: a 6-digit code goes to the email, then the code + a new password set it.
public record ForgotPasswordRequest(string Email);

public record ResetPasswordRequest(string Email, string Code, string NewPassword);

public record RegistrationPendingDto(string Email, bool RequiresVerification);

public record AuthTokens(string AccessToken, string RefreshToken, UserDto User);

public class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.CompanyName).NotEmpty();
        RuleFor(x => x.Name).NotEmpty();
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8);
        RuleFor(x => x.Role).Must(r => OnboardingRoles.All.Contains(r!))
            .When(x => !string.IsNullOrEmpty(x.Role))
            .WithMessage($"Role must be one of: {string.Join(", ", OnboardingRoles.All)}");
        // Same format rule as CompleteProfileRequest's phone.
        RuleFor(x => x.Phone).NotEmpty().Matches(@"^\+?[0-9\s\-()]{9,20}$")
            .Must(p => p is not null && p.Count(char.IsDigit) is >= 9 and <= 15).WithMessage("Phone must have 9 to 15 digits");
    }
}

public class VerifyEmailRequestValidator : AbstractValidator<VerifyEmailRequest>
{
    public VerifyEmailRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Code).NotEmpty().Length(6);
    }
}

public class ResendVerificationRequestValidator : AbstractValidator<ResendVerificationRequest>
{
    public ResendVerificationRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Password).NotEmpty();
    }
}

public class LoginWithCodeRequestValidator : AbstractValidator<LoginWithCodeRequest>
{
    public LoginWithCodeRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Code).NotEmpty().Length(6);
    }
}

public class ResendInviteCodeRequestValidator : AbstractValidator<ResendInviteCodeRequest>
{
    public ResendInviteCodeRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Code).NotEmpty().Length(6);
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8);
    }
}
