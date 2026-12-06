using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Auth;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

public class AuthServiceTests
{
    private const string Password = "correct-password";

    // Token service whose refresh tokens can actually be validated/decoded ("refresh:{userId}:{jti}").
    private sealed class RoundTripTokenService : ITokenService
    {
        public string CreateAccessToken(string userId, string companyId, Role role, string? branchId = null) => $"access:{userId}";

        public (string Token, string Jti) CreateRefreshToken(string userId)
        {
            var jti = Guid.NewGuid().ToString();
            return ($"refresh:{userId}:{jti}", jti);
        }

        public RefreshTokenPayload? ValidateRefreshToken(string token) => Decode(token);

        public RefreshTokenPayload? DecodeRefreshTokenUnsafe(string token) => Decode(token);

        private static RefreshTokenPayload? Decode(string token)
        {
            var parts = token.Split(':');
            return parts.Length == 3 && parts[0] == "refresh" ? new RefreshTokenPayload(parts[1], parts[2]) : null;
        }
    }

    private sealed class Sut(TestDb db, AuthService service, FakePasswordHasher hasher) : IDisposable
    {
        public TestDb Db { get; } = db;
        public AuthService Service { get; } = service;
        public FakePasswordHasher Hasher { get; } = hasher;
        public void Dispose() => Db.Dispose();
    }

    private static Sut Create()
    {
        var db = new TestDb();
        var hasher = new FakePasswordHasher();
        var service = new AuthService(db.Context, hasher, new RoundTripTokenService(), new RoleSeedingService(db.Context), new AuditLogService(db.Context), new NoopBackgroundTaskQueue());
        return new Sut(db, service, hasher);
    }

    private static async Task<User> AddUserAsync(Sut s, UserStatus status = UserStatus.Active, string email = "alice@acme.tj", string? password = Password)
    {
        var company = new Company { Name = "Acme" };
        var user = new User
        {
            CompanyId = company.Id,
            Company = company,
            Name = "Alice",
            Email = email,
            PasswordHash = password is null ? null : await s.Hasher.HashAsync(password),
            Status = status,
        };
        s.Db.Context.Companies.Add(company);
        s.Db.Context.Users.Add(user);
        await s.Db.Context.SaveChangesAsync();
        return user;
    }

    private static async Task SetCodeAsync(Sut s, User user, string code, TimeSpan validFor)
    {
        user.EmailVerificationCodeHash = await s.Hasher.HashAsync(code);
        user.EmailVerificationCodeExpiresAt = DateTime.UtcNow.Add(validFor);
        await s.Db.Context.SaveChangesAsync();
    }

    // ---------- Login ----------

    [Fact]
    public async Task Login_Success_ReturnsTokensAndUserAndStoresHashedRefreshToken()
    {
        using var s = Create();
        var user = await AddUserAsync(s);

        var result = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), "1.2.3.4", "ua");

        Assert.Equal($"access:{user.Id}", result.AccessToken);
        Assert.Equal(user.Email, result.User.Email);
        var record = await s.Db.Context.RefreshTokens.SingleAsync(r => r.UserId == user.Id);
        Assert.False(record.Revoked);
        Assert.Equal($"hashed:{result.RefreshToken}", record.TokenHash);
        Assert.True(record.ExpiresAt > DateTime.UtcNow.AddDays(29));
        Assert.NotNull((await s.Db.Context.Users.SingleAsync(u => u.Id == user.Id)).LastLoginAt);
    }

    [Fact]
    public async Task Login_WrongPassword_ThrowsAndIssuesNoToken()
    {
        using var s = Create();
        var user = await AddUserAsync(s);

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginAsync(new LoginRequest(user.Email, "nope"), null, null));

        Assert.Empty(s.Db.Context.RefreshTokens);
    }

    [Fact]
    public async Task Login_UnknownEmail_Throws()
    {
        using var s = Create();
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginAsync(new LoginRequest("x@y.tj", Password), null, null));
    }

    [Fact]
    public async Task Login_UserWithoutPassword_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.Invited, password: null);
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null));
    }

    [Fact]
    public async Task Login_PendingVerification_ThrowsAndRecordsReason()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.PendingVerification);

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginAsync(new LoginRequest(user.Email, Password), "1.1.1.1", "ua"));

        var entry = Assert.Single(s.Db.Context.LoginHistories);
        Assert.Equal("pending_verification", entry.FailureReason);
    }

    [Fact]
    public async Task Login_Suspended_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.Suspended);
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null));
        Assert.Empty(s.Db.Context.RefreshTokens);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/120.0 Safari/537", "Chrome / Windows")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/120.0 Edg/120.0", "Edge / Windows")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X) Version/17 Safari/605", "Safari / macOS")]
    [InlineData("Mozilla/5.0 (Android 14) Firefox/120.0", "Firefox / Android")]
    [InlineData("something-else", "Unknown / Unknown")]
    public async Task Login_ParsesDeviceInfoFromUserAgent(string ua, string expected)
    {
        using var s = Create();
        var user = await AddUserAsync(s);

        await s.Service.LoginAsync(new LoginRequest(user.Email, Password), "1.2.3.4", ua);

        Assert.Equal(expected, (await s.Db.Context.RefreshTokens.SingleAsync()).DeviceInfo);
    }

    // ---------- Register ----------

    [Fact]
    public async Task Register_CreatesPendingOwnerCompanyTrialAndCode()
    {
        using var s = Create();
        s.Db.Context.SubscriptionPlans.Add(new SubscriptionPlan { Id = "plan-pro", Name = "Pro", PriceMonthly = 650, PriceYearly = 6500 });
        await s.Db.Context.SaveChangesAsync();

        var result = await s.Service.RegisterAsync(new RegisterRequest("NewCo", "Bob", "bob@newco.tj", "password123", Phone: " +992 90 123 45 67 "));

        Assert.Equal("bob@newco.tj", result.Email);
        Assert.True(result.RequiresVerification);
        var user = await s.Db.Context.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == "bob@newco.tj");
        Assert.Equal(UserStatus.PendingVerification, user.Status);
        Assert.Equal(Role.Owner, user.Role);
        Assert.NotNull(user.RbacRoleId);
        Assert.Equal("+992 90 123 45 67", user.Phone);
        Assert.NotNull(user.EmailVerificationCodeHash);
        Assert.True(user.EmailVerificationCodeExpiresAt > DateTime.UtcNow);
        var sub = await s.Db.Context.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.CompanyId == user.CompanyId);
        Assert.Equal(SubscriptionStatus.Trialing, sub.Status);
    }

    [Fact]
    public async Task Register_DuplicateEmail_ThrowsConflict()
    {
        using var s = Create();
        var user = await AddUserAsync(s);

        await Assert.ThrowsAsync<ConflictException>(() =>
            s.Service.RegisterAsync(new RegisterRequest("Co", "Bob", user.Email, "password123", OnboardingRoles.Founder)));
    }

    // ---------- VerifyEmail ----------

    [Fact]
    public async Task VerifyEmail_ValidCode_ActivatesUserAndReturnsTokens()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.PendingVerification);
        await SetCodeAsync(s, user, "123456", TimeSpan.FromMinutes(5));

        var result = await s.Service.VerifyEmailAsync(new VerifyEmailRequest(user.Email, "123456"));

        Assert.NotEmpty(result.AccessToken);
        Assert.Equal(UserStatus.Active, user.Status);
        Assert.Null(user.EmailVerificationCodeHash);
        Assert.Null(user.EmailVerificationCodeExpiresAt);
    }

    [Fact]
    public async Task VerifyEmail_WrongCode_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.PendingVerification);
        await SetCodeAsync(s, user, "123456", TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.VerifyEmailAsync(new VerifyEmailRequest(user.Email, "000000")));
        Assert.Equal(UserStatus.PendingVerification, user.Status);
    }

    [Fact]
    public async Task VerifyEmail_ExpiredCode_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.PendingVerification);
        await SetCodeAsync(s, user, "123456", TimeSpan.FromMinutes(-1));

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.VerifyEmailAsync(new VerifyEmailRequest(user.Email, "123456")));
    }

    [Fact]
    public async Task VerifyEmail_AlreadyActiveOrUnknown_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        await SetCodeAsync(s, user, "123456", TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.VerifyEmailAsync(new VerifyEmailRequest(user.Email, "123456")));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.VerifyEmailAsync(new VerifyEmailRequest("ghost@x.tj", "123456")));
    }

    // ---------- ResendVerification ----------

    [Fact]
    public async Task ResendVerification_Pending_RefreshesCodeExpiry()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.PendingVerification);
        await SetCodeAsync(s, user, "123456", TimeSpan.FromMinutes(-1));

        var result = await s.Service.ResendVerificationAsync(new ResendVerificationRequest(user.Email));

        Assert.True(result.RequiresVerification);
        Assert.True(user.EmailVerificationCodeExpiresAt > DateTime.UtcNow);
        Assert.NotNull(user.EmailVerificationCodeHash);
    }

    [Fact]
    public async Task ResendVerification_UnknownOrActive_ReturnsSameResponseWithoutChanges()
    {
        using var s = Create();
        var user = await AddUserAsync(s);

        var unknown = await s.Service.ResendVerificationAsync(new ResendVerificationRequest("ghost@x.tj"));
        var active = await s.Service.ResendVerificationAsync(new ResendVerificationRequest(user.Email));

        Assert.True(unknown.RequiresVerification);
        Assert.True(active.RequiresVerification);
        Assert.Null(user.EmailVerificationCodeHash);
    }

    // ---------- LoginWithCode (invited users) ----------

    [Fact]
    public async Task LoginWithCode_ValidCode_ActivatesInvitedUser()
    {
        using var s = Create();
        var user = await AddUserAsync(s, UserStatus.Invited, password: null);
        await SetCodeAsync(s, user, "654321", TimeSpan.FromMinutes(5));

        var result = await s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(user.Email, "654321"));

        Assert.Equal($"access:{user.Id}", result.AccessToken);
        Assert.Equal(UserStatus.Active, user.Status);
        Assert.Null(user.EmailVerificationCodeHash);
    }

    [Fact]
    public async Task LoginWithCode_WrongExpiredOrNotAllowed_Throws()
    {
        using var s = Create();
        var invited = await AddUserAsync(s, UserStatus.Invited, "inv@acme.tj", null);
        await SetCodeAsync(s, invited, "654321", TimeSpan.FromMinutes(5));
        var expired = await AddUserAsync(s, UserStatus.Invited, "exp@acme.tj", null);
        await SetCodeAsync(s, expired, "654321", TimeSpan.FromMinutes(-1));
        var pending = await AddUserAsync(s, UserStatus.PendingVerification, "pend@acme.tj");
        await SetCodeAsync(s, pending, "654321", TimeSpan.FromMinutes(5));
        var suspended = await AddUserAsync(s, UserStatus.Suspended, "susp@acme.tj");
        await SetCodeAsync(s, suspended, "654321", TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(invited.Email, "111111")));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(expired.Email, "654321")));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(pending.Email, "654321")));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(suspended.Email, "654321")));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest("ghost@x.tj", "654321")));
    }

    [Fact]
    public async Task LoginWithCode_ActiveUser_SignsInOnceAndStaysActive()
    {
        using var s = Create();
        var active = await AddUserAsync(s, UserStatus.Active, "act@acme.tj");
        await SetCodeAsync(s, active, "654321", TimeSpan.FromMinutes(5));

        var tokens = await s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(active.Email, "654321"));

        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));
        Assert.Equal(UserStatus.Active, active.Status);
        Assert.Null(active.EmailVerificationCodeHash);
        // the code is single-use
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.LoginWithCodeAsync(new LoginWithCodeRequest(active.Email, "654321")));
    }

    // ---------- ResendInviteCode ----------

    [Fact]
    public async Task ResendInviteCode_InvitedAndActiveGetCode_OthersGetSameResponse()
    {
        using var s = Create();
        var invited = await AddUserAsync(s, UserStatus.Invited, "inv@acme.tj", null);
        var active = await AddUserAsync(s, UserStatus.Active, "act@acme.tj");
        var pending = await AddUserAsync(s, UserStatus.PendingVerification, "pend@acme.tj");

        var r1 = await s.Service.ResendInviteCodeAsync(new ResendInviteCodeRequest(invited.Email));
        var r2 = await s.Service.ResendInviteCodeAsync(new ResendInviteCodeRequest(active.Email));
        var r3 = await s.Service.ResendInviteCodeAsync(new ResendInviteCodeRequest("ghost@x.tj"));
        var r4 = await s.Service.ResendInviteCodeAsync(new ResendInviteCodeRequest(pending.Email));

        Assert.True(r1.RequiresVerification && r2.RequiresVerification && r3.RequiresVerification && r4.RequiresVerification);
        Assert.NotNull(invited.EmailVerificationCodeHash);
        Assert.True(invited.EmailVerificationCodeExpiresAt > DateTime.UtcNow);
        // an active user's sign-in code is short-lived
        Assert.NotNull(active.EmailVerificationCodeHash);
        Assert.True(active.EmailVerificationCodeExpiresAt <= DateTime.UtcNow.AddMinutes(15));
        Assert.Null(pending.EmailVerificationCodeHash);
    }

    // ---------- Forgot / reset password ----------

    [Fact]
    public async Task ForgotPassword_OnlyActiveGetCode_AllGetSameResponse()
    {
        using var s = Create();
        var active = await AddUserAsync(s, UserStatus.Active, "act@acme.tj");
        var pending = await AddUserAsync(s, UserStatus.PendingVerification, "pend@acme.tj");

        var r1 = await s.Service.ForgotPasswordAsync(new ForgotPasswordRequest(active.Email));
        var r2 = await s.Service.ForgotPasswordAsync(new ForgotPasswordRequest(pending.Email));
        var r3 = await s.Service.ForgotPasswordAsync(new ForgotPasswordRequest("ghost@x.tj"));

        Assert.Equal(r1, r2 with { Email = r1.Email });
        Assert.Equal(r1, r3 with { Email = r1.Email });
        Assert.NotNull(active.EmailVerificationCodeHash);
        Assert.Null(pending.EmailVerificationCodeHash);
    }

    [Fact]
    public async Task ResetPassword_RightCode_SetsPasswordAndRevokesSessions()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        var login = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null);
        user.EmailVerificationCodeHash = await s.Hasher.HashAsync("123456");
        user.EmailVerificationCodeExpiresAt = DateTime.UtcNow.AddMinutes(10);
        await s.Db.Context.SaveChangesAsync();

        await s.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, "123456", "new-password-1"));

        Assert.True(await s.Hasher.VerifyAsync(user.PasswordHash!, "new-password-1"));
        Assert.Null(user.EmailVerificationCodeHash);
        Assert.All(await s.Db.Context.RefreshTokens.Where(r => r.UserId == user.Id).ToListAsync(), r => Assert.True(r.Revoked));
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync(login.RefreshToken));
        // the code is single-use
        await Assert.ThrowsAsync<BadRequestException>(() =>
            s.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, "123456", "other-password")));
    }

    [Fact]
    public async Task ResetPassword_WrongOrExpiredCode_KeepsPasswordAndLocksAfterMaxAttempts()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        user.EmailVerificationCodeHash = await s.Hasher.HashAsync("123456");
        user.EmailVerificationCodeExpiresAt = DateTime.UtcNow.AddMinutes(10);
        await s.Db.Context.SaveChangesAsync();
        var oldHash = user.PasswordHash;

        for (var i = 0; i < InviteCodes.MaxAttempts; i++)
        {
            await Assert.ThrowsAsync<BadRequestException>(() =>
                s.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, "000000", "new-password-1")));
        }

        Assert.Null(user.EmailVerificationCodeHash);
        Assert.Equal(oldHash, user.PasswordHash);
        // after the lock even the right code no longer works
        await Assert.ThrowsAsync<BadRequestException>(() =>
            s.Service.ResetPasswordAsync(new ResetPasswordRequest(user.Email, "123456", "new-password-1")));
    }

    // ---------- Refresh ----------

    [Fact]
    public async Task Refresh_ValidToken_RotatesAndRevokesOld()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        var login = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null);

        var refreshed = await s.Service.RefreshAsync(login.RefreshToken);

        Assert.NotEqual(login.RefreshToken, refreshed.RefreshToken);
        var records = await s.Db.Context.RefreshTokens.Where(r => r.UserId == user.Id).ToListAsync();
        Assert.Equal(2, records.Count);
        Assert.Single(records, r => !r.Revoked);
    }

    [Fact]
    public async Task Refresh_ReusingOldToken_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        var login = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null);
        await s.Service.RefreshAsync(login.RefreshToken);

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync(login.RefreshToken));
    }

    [Fact]
    public async Task Refresh_GarbageExpiredOrTamperedToken_Throws()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        var login = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null);

        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync("garbage"));

        var record = await s.Db.Context.RefreshTokens.SingleAsync();
        record.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await s.Db.Context.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync(login.RefreshToken));

        record.ExpiresAt = DateTime.UtcNow.AddDays(1);
        record.TokenHash = "hashed:other";
        await s.Db.Context.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync(login.RefreshToken));
    }

    // ---------- Logout ----------

    [Fact]
    public async Task Logout_RevokesToken_ThenRefreshFails()
    {
        using var s = Create();
        var user = await AddUserAsync(s);
        var login = await s.Service.LoginAsync(new LoginRequest(user.Email, Password), null, null);

        await s.Service.LogoutAsync(login.RefreshToken);

        Assert.True((await s.Db.Context.RefreshTokens.SingleAsync()).Revoked);
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => s.Service.RefreshAsync(login.RefreshToken));
    }

    [Fact]
    public async Task Logout_InvalidToken_DoesNotThrow()
    {
        using var s = Create();
        await s.Service.LogoutAsync("garbage");
        await s.Service.LogoutAsync($"refresh:u:{Guid.NewGuid()}");
    }

    [Fact]
    public async Task LogoutAll_RevokesOnlyThatUsersSessions()
    {
        using var s = Create();
        var alice = await AddUserAsync(s);
        var bob = await AddUserAsync(s, email: "bob@acme.tj");
        await s.Service.LoginAsync(new LoginRequest(alice.Email, Password), null, null);
        await s.Service.LoginAsync(new LoginRequest(alice.Email, Password), null, null);
        await s.Service.LoginAsync(new LoginRequest(bob.Email, Password), null, null);

        await s.Service.LogoutAllAsync(alice.CompanyId, alice.Id);

        var tokens = await s.Db.Context.RefreshTokens.ToListAsync();
        Assert.All(tokens.Where(t => t.UserId == alice.Id), t => Assert.True(t.Revoked));
        Assert.All(tokens.Where(t => t.UserId == bob.Id), t => Assert.False(t.Revoked));
    }

    // ---------- Validators ----------

    [Fact]
    public void Validators_RejectBadInput_AcceptGoodInput()
    {
        Assert.True(new LoginRequestValidator().Validate(new LoginRequest("a@b.tj", "x")).IsValid);
        Assert.False(new LoginRequestValidator().Validate(new LoginRequest("not-an-email", "x")).IsValid);
        Assert.False(new LoginRequestValidator().Validate(new LoginRequest("a@b.tj", "")).IsValid);

        var register = new RegisterRequestValidator();
        const string phone = "+992 90 123 45 67";
        Assert.True(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "password123", OnboardingRoles.Founder, phone)).IsValid);
        // The onboarding role is optional now; the phone is required and must look like one.
        Assert.True(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "password123", Phone: phone)).IsValid);
        Assert.False(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "password123")).IsValid);
        Assert.False(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "password123", Phone: "12-34")).IsValid);
        Assert.False(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "short", OnboardingRoles.Founder, phone)).IsValid);
        Assert.False(register.Validate(new RegisterRequest("Co", "Bob", "a@b.tj", "password123", "wizard", phone)).IsValid);

        Assert.True(new VerifyEmailRequestValidator().Validate(new VerifyEmailRequest("a@b.tj", "123456")).IsValid);
        Assert.False(new VerifyEmailRequestValidator().Validate(new VerifyEmailRequest("a@b.tj", "123")).IsValid);
        Assert.False(new LoginWithCodeRequestValidator().Validate(new LoginWithCodeRequest("a@b.tj", "")).IsValid);
        Assert.False(new ResendVerificationRequestValidator().Validate(new ResendVerificationRequest("bad")).IsValid);
        Assert.False(new ResendInviteCodeRequestValidator().Validate(new ResendInviteCodeRequest("bad")).IsValid);
    }
}
