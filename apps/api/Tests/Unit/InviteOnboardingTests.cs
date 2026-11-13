using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Auth;
using BusinessOS.Application.ViewModels.Users;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Invite flow: the owner enters email + role + branch; the invited person signs in with the mailed code and
// then fills in name, phone, birth date, address and a password before working in that branch.
public class InviteOnboardingTests
{
    private sealed class Tokens : ITokenService
    {
        public string CreateAccessToken(string userId, string companyId, Role role, string? branchId = null) => $"access:{userId}";
        public (string Token, string Jti) CreateRefreshToken(string userId) => ($"refresh:{userId}", Guid.NewGuid().ToString());
        public RefreshTokenPayload? ValidateRefreshToken(string token) => null;
        public RefreshTokenPayload? DecodeRefreshTokenUnsafe(string token) => null;
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public Branch North { get; }
        public User Owner { get; }
        public UsersService Users { get; }
        public AuthService Auth { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            North = Db.Add(new Branch { CompanyId = Company.Id, Name = "North" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "owner@acme.test", Role = Role.Owner, ProfileCompletedAt = DateTime.UtcNow });
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            Users = new UsersService(Db.Context, new FakePasswordHasher(), new FakeFileStorageService(), new NoopBackgroundTaskQueue(), new AuditLogService(Db.Context), notifications, new NoopLimitEnforcementService());
            Auth = new AuthService(Db.Context, new FakePasswordHasher(), new Tokens(), new RoleSeedingService(Db.Context), new AuditLogService(Db.Context), new NoopBackgroundTaskQueue());
        }

        public async Task<User> InviteAsync(string email = "sam@acme.test", string code = "123456")
        {
            var dto = await Users.InviteAsync(Company.Id, Owner.Id, new InviteUserRequest(null, email, Role.Sales, BranchId: North.Id));
            var user = Db.Context.Users.IgnoreQueryFilters().Single(u => u.Id == dto.Id);
            user.EmailVerificationCodeHash = $"hashed:{code}"; // the real code is random and only mailed
            await Db.Context.SaveChangesAsync();
            return user;
        }

        public User Reload(string id)
        {
            Db.Context.ChangeTracker.Clear();
            return Db.Context.Users.IgnoreQueryFilters().AsNoTracking().Single(u => u.Id == id);
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Invite_PutsThePersonInTheChosenBranch_WithAWeekLongCode_AndAnUnfinishedProfile()
    {
        using var f = new Fixture();

        var dto = await f.Users.InviteAsync(f.Company.Id, f.Owner.Id, new InviteUserRequest(null, "sam@acme.test", Role.Sales, BranchId: f.North.Id));

        var user = f.Reload(dto.Id);
        Assert.Equal((UserStatus.Invited, f.North.Id, "sam"), (user.Status, user.BranchId, user.Name));
        Assert.True(user.EmailVerificationCodeExpiresAt > DateTime.UtcNow.AddDays(6));
        Assert.False(dto.ProfileCompleted);
    }

    [Fact]
    public async Task Invite_ToABranchOfAnotherCompany_IsRefused()
    {
        using var f = new Fixture();
        var other = f.Db.Add(new Company { Name = "Other" });
        var foreignBranch = f.Db.Add(new Branch { CompanyId = other.Id, Name = "X" });

        await Assert.ThrowsAsync<NotFoundException>(() =>
            f.Users.InviteAsync(f.Company.Id, f.Owner.Id, new InviteUserRequest(null, "sam@acme.test", Role.Sales, BranchId: foreignBranch.Id)));
    }

    [Fact]
    public void Invite_AsOwner_IsRejectedByValidation()
    {
        var result = new InviteUserRequestValidator().Validate(new InviteUserRequest(null, "x@acme.test", Role.Owner));
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task CodeLogin_SignsIn_ButTheProfileStillHasToBeFilled()
    {
        using var f = new Fixture();
        var user = await f.InviteAsync();

        var tokens = await f.Auth.LoginWithCodeAsync(new LoginWithCodeRequest("sam@acme.test", "123456"));

        Assert.False(tokens.User.ProfileCompleted);
        Assert.Equal(f.North.Id, tokens.User.BranchId);
        Assert.Equal(UserStatus.Active, f.Reload(user.Id).Status);
    }

    [Fact]
    public async Task CodeLogin_BurnsTheCodeAfterFiveWrongTries()
    {
        using var f = new Fixture();
        await f.InviteAsync();

        for (var i = 0; i < InviteCodes.MaxAttempts; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedAppException>(() => f.Auth.LoginWithCodeAsync(new LoginWithCodeRequest("sam@acme.test", "000000")));
        }

        // Even the right code no longer works; a new one must be sent.
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => f.Auth.LoginWithCodeAsync(new LoginWithCodeRequest("sam@acme.test", "123456")));
    }

    [Fact]
    public async Task ResendingTheCode_ResetsTheAttempts()
    {
        using var f = new Fixture();
        var user = await f.InviteAsync();
        await Assert.ThrowsAsync<UnauthorizedAppException>(() => f.Auth.LoginWithCodeAsync(new LoginWithCodeRequest("sam@acme.test", "000000")));
        Assert.Equal(1, f.Reload(user.Id).InviteCodeFailedAttempts);

        await f.Auth.ResendInviteCodeAsync(new ResendInviteCodeRequest("sam@acme.test"));

        var reloaded = f.Reload(user.Id);
        Assert.Equal(0, reloaded.InviteCodeFailedAttempts);
        Assert.True(reloaded.EmailVerificationCodeExpiresAt > DateTime.UtcNow.AddDays(6));
    }

    [Fact]
    public async Task CompleteProfile_StoresTheDetailsAndPassword_KeepsEmailRoleBranch_AndOnlyOnce()
    {
        using var f = new Fixture();
        var user = await f.InviteAsync();
        await f.Auth.LoginWithCodeAsync(new LoginWithCodeRequest("sam@acme.test", "123456"));

        var dto = await f.Users.CompleteProfileAsync(user.Id,
            new CompleteProfileRequest(" Samir Karimov ", "+992 90 123 4567", new DateOnly(1998, 5, 1), "Dushanbe, Rudaki 10", "s3cret-pass"));

        Assert.True(dto.ProfileCompleted);
        var saved = f.Reload(user.Id);
        Assert.Equal(("Samir Karimov", "+992 90 123 4567", new DateOnly(1998, 5, 1), "Dushanbe, Rudaki 10"), (saved.Name, saved.Phone, saved.BirthDate, saved.Address));
        Assert.Equal("hashed:s3cret-pass", saved.PasswordHash);
        Assert.Equal(("sam@acme.test", Role.Sales, f.North.Id), (saved.Email, saved.Role, saved.BranchId));

        await Assert.ThrowsAsync<ConflictException>(() => f.Users.CompleteProfileAsync(user.Id,
            new CompleteProfileRequest("Other", "+992901234567", new DateOnly(1998, 5, 1), "x", "another-pass")));
    }

    [Theory]
    [InlineData("Sam", "+992 90 123 4567", 20, "Dushanbe", "s3cret-pass", true)]
    [InlineData("", "+992 90 123 4567", 20, "Dushanbe", "s3cret-pass", false)]
    [InlineData("Sam", "12345", 20, "Dushanbe", "s3cret-pass", false)]
    [InlineData("Sam", "phone", 20, "Dushanbe", "s3cret-pass", false)]
    [InlineData("Sam", "+992 90 123 4567", 10, "Dushanbe", "s3cret-pass", false)]
    [InlineData("Sam", "+992 90 123 4567", 20, "", "s3cret-pass", false)]
    [InlineData("Sam", "+992 90 123 4567", 20, "Dushanbe", "short", false)]
    public void CompleteProfile_Validation(string name, string phone, int age, string address, string password, bool valid)
    {
        var birth = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-age).AddDays(-1);
        var result = new CompleteProfileRequestValidator().Validate(new CompleteProfileRequest(name, phone, birth, address, password));
        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public async Task SelfRegisteredOwner_DoesNotGetTheInviteProfileForm()
    {
        using var f = new Fixture();
        f.Db.Add(new SubscriptionPlan { Id = "plan-pro", Name = "Pro", PriceMonthly = 650, PriceYearly = 6500 }); // trial plan

        await f.Auth.RegisterAsync(new RegisterRequest("Shop", "Nigora", "nigora@shop.test", "s3cret-pass", "Founder"));

        Assert.NotNull(f.Db.Context.Users.IgnoreQueryFilters().Single(u => u.Email == "nigora@shop.test").ProfileCompletedAt);
    }
}
