using FinancialAppApi.Models;
using FinancialAppApi.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OtpNet;
using System.Text.Json;

namespace FinancialAppApi.Tests;

public class AuthAccountServiceTests
{
    [Fact]
    public async Task RegisterAsync_CreatesFirstUser()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);

        var result = await service.RegisterAsync("alice", "password123");

        Assert.IsType<OkObjectResult>(result);
        Assert.Single(context.AppUsers);
        Assert.Equal("alice", context.AppUsers.Single().Username);
    }

    [Fact]
    public async Task RegisterAsync_WhenClosed_RejectsSecondRegistrationAndProvisionsNothing()
    {
        // Default configuration keeps the app single-user: once anyone is registered, a second
        // registration is refused and no extra account or seeded data is created.
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context);
        Assert.IsType<OkObjectResult>(await service.RegisterAsync("alice", "password123"));

        var second = await service.RegisterAsync("bob", "password123");

        Assert.IsType<BadRequestObjectResult>(second);
        Assert.Single(context.AppUsers);
        Assert.Equal("alice", context.AppUsers.Single().Username);
        Assert.Equal(1, await context.FinancialSettings.IgnoreQueryFilters().CountAsync());
        Assert.Equal(11, await context.TransactionCategories.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task RegisterAsync_WhenAdditionalUsersAreEnabled_ProvisionsSeparateUserData()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var configuration = TestHelpers.NewConfiguration(("Auth:AllowAdditionalUsers", "true"));
        var service = NewService(context, configuration);

        Assert.IsType<OkObjectResult>(await service.RegisterAsync("alice", "password123"));
        Assert.IsType<OkObjectResult>(await service.RegisterAsync("bob", "password123"));

        Assert.Equal(2, await context.AppUsers.CountAsync());
        Assert.Equal(2, await context.FinancialSettings.IgnoreQueryFilters().CountAsync());
        Assert.Equal(22, await context.TransactionCategories.IgnoreQueryFilters().CountAsync());
        Assert.All(context.AppUsers, user => Assert.Null(user.RegistrationSlot));
    }

    [Fact]
    public async Task RegisterAsync_WithMaxUsersCap_AllowsUpToLimitThenCloses()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxUsers", "2")));

        Assert.IsType<OkObjectResult>(await service.RegisterAsync("alice", "password123"));
        Assert.IsType<OkObjectResult>(await service.RegisterAsync("bob", "password123"));
        var thirdResult = await service.RegisterAsync("carol", "password123");

        Assert.IsType<BadRequestObjectResult>(thirdResult);
        Assert.Equal(2, await context.AppUsers.CountAsync());
        // Each accepted user occupies a distinct slot in [1..MaxUsers]; the unique index on that
        // slot is what makes the cap race-safe.
        var slots = await context.AppUsers.Select(u => u.RegistrationSlot).ToListAsync();
        Assert.Equal(new int?[] { 1, 2 }, slots.OrderBy(slot => slot));
    }

    [Fact]
    public async Task RegisterAsync_RetriesASlotCollisionWhileAnotherSlotIsFree()
    {
        // The first save fails the way a lost race on the slot's unique index does.
        var options = new DbContextOptionsBuilder<Database.AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(new FailFirstSaveInterceptor())
            .Options;
        await using var context = new Database.AppDbContext(options);
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxUsers", "2")));

        var result = await service.RegisterAsync("alice", "password123");

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, await context.AppUsers.IgnoreQueryFilters().CountAsync());
    }

    private sealed class FailFirstSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _failed;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_failed && eventData.Context!.ChangeTracker.Entries<AppUser>().Any(e => e.State == EntityState.Added))
            {
                _failed = true;
                throw new DbUpdateException("duplicate key value violates unique constraint \"IX_AppUsers_RegistrationSlot\"");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task GetStatusAsync_ReportsRegistrationOpenUntilCapReached()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxUsers", "2")));

        Assert.True(ResultBody(await service.GetStatusAsync()).GetProperty("registrationOpen").GetBoolean());

        await service.RegisterAsync("alice", "password123");
        Assert.True(ResultBody(await service.GetStatusAsync()).GetProperty("registrationOpen").GetBoolean());

        await service.RegisterAsync("bob", "password123");
        var full = ResultBody(await service.GetStatusAsync());
        Assert.False(full.GetProperty("registrationOpen").GetBoolean());
        Assert.True(full.GetProperty("isRegistered").GetBoolean());
    }

    [Fact]
    public async Task GetStatusAsync_ScopesDeviceUnlockAvailabilityToRequestedUser()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxUsers", "2")));
        await service.RegisterAsync("alice", "password123");
        await service.RegisterAsync("bob", "password123");
        var alice = await context.AppUsers.SingleAsync(user => user.NormalizedUsername == "ALICE");
        context.SetCurrentUser(alice.Id);
        context.WebAuthnCredentials.Add(new WebAuthnCredential
        {
            CredentialId = [1, 2, 3],
            UserId = alice.Id,
            Username = alice.Username,
            PublicKey = [4, 5, 6],
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var aliceStatus = ResultBody(await service.GetStatusAsync(" Alice "));
        var bobStatus = ResultBody(await service.GetStatusAsync("bob"));

        Assert.True(aliceStatus.GetProperty("hasFingerprint").GetBoolean());
        Assert.False(bobStatus.GetProperty("hasFingerprint").GetBoolean());
        Assert.False(aliceStatus.GetProperty("hasFingerprintOnDevice").GetBoolean());

        var aliceDeviceStatus = ResultBody(await service.GetStatusAsync("alice", "010203"));
        var wrongDeviceStatus = ResultBody(await service.GetStatusAsync("alice", "040506"));
        var unknownDeviceStatus = ResultBody(await service.GetStatusAsync("alice", "already_enrolled"));

        Assert.True(aliceDeviceStatus.GetProperty("hasFingerprintOnDevice").GetBoolean());
        Assert.False(wrongDeviceStatus.GetProperty("hasFingerprintOnDevice").GetBoolean());
        Assert.False(unknownDeviceStatus.GetProperty("hasFingerprintOnDevice").GetBoolean());
    }

    [Fact]
    public async Task RegisterAsync_ReusesASlotFreedByADeletedUser()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxUsers", "2")));
        await service.RegisterAsync("alice", "password123");
        await service.RegisterAsync("bob", "password123");

        var bob = await context.AppUsers.SingleAsync(u => u.NormalizedUsername == "BOB");
        context.AppUsers.Remove(bob);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        // With a slot freed, a new registration is accepted again and takes the vacated slot.
        Assert.IsType<OkObjectResult>(await service.RegisterAsync("carol", "password123"));
        var slots = await context.AppUsers.Select(u => u.RegistrationSlot).ToListAsync();
        Assert.Equal(new int?[] { 1, 2 }, slots.OrderBy(slot => slot));
    }

    [Fact]
    public async Task LoginAsync_LocksAccountAfterRepeatedFailures()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedUser(context, "alice", "correct-password");
        var service = NewService(context, TestHelpers.NewConfiguration(("Auth:MaxFailedLoginAttempts", "2"), ("Auth:LockoutMinutes", "15")));

        await service.LoginAsync("alice", "wrong", null, null, null, null);
        var secondFailure = await service.LoginAsync("alice", "wrong", null, null, null, null);
        var lockedResult = await service.LoginAsync("alice", "correct-password", null, null, null, null);

        Assert.IsType<UnauthorizedObjectResult>(secondFailure);
        var statusResult = Assert.IsType<ObjectResult>(lockedResult);
        Assert.Equal(429, statusResult.StatusCode);
    }

    [Fact]
    public async Task VerifyPasswordAsync_UnlocksCurrentSession()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var user = SeedUser(context, "alice", "password123");
        user.PasswordVerificationFailedAttempts = 2;
        context.UserSessions.Add(new UserSession
        {
            Token = "token",
            Username = "alice",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            IsLocked = true
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var result = await service.VerifyPasswordAsync("alice", "password123", "token");

        var body = ResultBody(result);
        Assert.True(body.GetProperty("verified").GetBoolean());
        Assert.False(context.UserSessions.Single().IsLocked);
        Assert.Equal(0, user.PasswordVerificationFailedAttempts);
        Assert.Null(user.PasswordVerificationLockedUntil);
    }

    [Fact]
    public async Task VerifyPasswordAsync_LocksAtThresholdWithoutChangingLoginLockout()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var user = SeedUser(context, "alice", "password123");
        context.UserSessions.Add(new UserSession
        {
            Token = "token",
            Username = "alice",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            IsLocked = true
        });
        await context.SaveChangesAsync();
        var configuration = TestHelpers.NewConfiguration(
            ("Auth:MaxPasswordVerificationAttempts", "2"),
            ("Auth:PasswordVerificationLockoutMinutes", "15"));
        var service = NewService(context, configuration);

        var firstFailure = ResultBody(await service.VerifyPasswordAsync("alice", "wrong", "token"));
        var thresholdFailure = ResultBody(await service.VerifyPasswordAsync("alice", "wrong", "token"));
        var correctPasswordWhileLocked = ResultBody(
            await service.VerifyPasswordAsync("alice", "password123", "token"));

        Assert.False(firstFailure.GetProperty("verified").GetBoolean());
        Assert.False(firstFailure.TryGetProperty("locked", out _));
        Assert.False(thresholdFailure.GetProperty("verified").GetBoolean());
        Assert.True(thresholdFailure.GetProperty("locked").GetBoolean());
        Assert.True(thresholdFailure.GetProperty("retryAfterSeconds").GetInt32() > 0);
        Assert.True(correctPasswordWhileLocked.GetProperty("locked").GetBoolean());
        Assert.True(context.UserSessions.Single().IsLocked);
        Assert.Equal(0, user.FailedLoginAttempts);
        Assert.Null(user.LockedUntil);
        Assert.NotNull(user.PasswordVerificationLockedUntil);
    }

    [Fact]
    public async Task VerifyPasswordAsync_ExpiredVerificationLockoutCanUnlockAndReset()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var user = SeedUser(context, "alice", "password123");
        user.PasswordVerificationFailedAttempts = 3;
        user.PasswordVerificationLockedUntil = DateTime.UtcNow.AddMinutes(-1);
        context.UserSessions.Add(new UserSession
        {
            Token = "token",
            Username = "alice",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            IsLocked = true
        });
        await context.SaveChangesAsync();
        var service = NewService(context);

        var body = ResultBody(await service.VerifyPasswordAsync("alice", "password123", "token"));

        Assert.True(body.GetProperty("verified").GetBoolean());
        Assert.False(context.UserSessions.Single().IsLocked);
        Assert.Equal(0, user.PasswordVerificationFailedAttempts);
        Assert.Null(user.PasswordVerificationLockedUntil);
    }

    [Fact]
    public async Task LoginTwoFactorAsync_RejectsAReplayedTotpCode()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        SeedUser(context, "alice", "password123", protector.Protect(secret));
        var service = NewService(context, provider: provider);

        var firstPending = PendingToken(await service.LoginAsync("alice", "password123", null, null, null, null));
        var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
        Assert.IsType<OkObjectResult>(await service.LoginTwoFactorAsync(firstPending, code, null, null));

        var secondPending = PendingToken(await service.LoginAsync("alice", "password123", null, null, null, null));
        var replay = await service.LoginTwoFactorAsync(secondPending, code, null, null);

        Assert.IsType<UnauthorizedObjectResult>(replay);
    }

    [Fact]
    public async Task LoginTwoFactorAsync_LockoutSpansReplacementPendingTokens()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        SeedUser(context, "alice", "password123", protector.Protect(secret));
        var config = TestHelpers.NewConfiguration(
            ("Auth:MaxTwoFactorAttempts", "2"),
            ("Auth:TwoFactorLockoutMinutes", "15"));
        var service = NewService(context, config, provider);

        var firstPending = PendingToken(await service.LoginAsync("alice", "password123", null, null, null, null));
        Assert.IsType<UnauthorizedObjectResult>(await service.LoginTwoFactorAsync(firstPending, "000000", null, null));

        var replacementPending = PendingToken(await service.LoginAsync("alice", "password123", null, null, null, null));
        var locked = await service.LoginTwoFactorAsync(replacementPending, "000000", null, null);

        Assert.Equal(429, Assert.IsType<ObjectResult>(locked).StatusCode);
        Assert.Empty(context.PendingTwoFactors);
    }

    [Fact]
    public async Task EnableTotpAsync_RevokesOtherSessionsButKeepsTheCurrentSession()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedUser(context, "alice", "password123");
        context.UserSessions.AddRange(
            new UserSession
            {
                Token = "current-token",
                Username = "alice",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7)
            },
            new UserSession
            {
                Token = "other-token",
                Username = "alice",
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                ExpiresAt = DateTime.UtcNow.AddDays(7)
            });
        await context.SaveChangesAsync();

        var service = NewService(context);
        var setup = ResultBody(await service.SetupTotpAsync("alice", "password123", "current-token"));
        var secret = setup.GetProperty("secret").GetString()!;
        var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();

        Assert.IsType<BadRequestObjectResult>(await service.SetupTotpAsync("alice", "wrong-password", "other-token"));
        Assert.IsType<BadRequestObjectResult>(await service.EnableTotpAsync("alice", code, "other-token"));
        var result = await service.EnableTotpAsync("alice", code, "current-token");

        Assert.IsType<OkObjectResult>(result);
        Assert.Contains(context.UserSessions, session => session.Token == "current-token");
        Assert.DoesNotContain(context.UserSessions, session => session.Token == "other-token");
        Assert.True(context.AppUsers.Single().TotpEnabled);
    }

    [Fact]
    public async Task LoginAsync_SweepsAbandonedExpiredTwoFactorTokens()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        SeedUser(context, "alice", "password123", protector.Protect(secret));
        context.PendingTwoFactors.Add(new PendingTwoFactor
        {
            Username = "alice",
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        });
        await context.SaveChangesAsync();
        var service = NewService(context, provider: provider);

        await service.LoginAsync("alice", "password123", null, null, null, null);

        Assert.Single(context.PendingTwoFactors);
        Assert.All(context.PendingTwoFactors, pending => Assert.True(pending.ExpiresAt > DateTime.UtcNow));
    }

    [Fact]
    public async Task SecurityQuestions_RecoveryReset_WithAllAnswersCorrect_ResetsPasswordAndRevokesSessions()
    {
        // The recovery/reset endpoint is unauthenticated, so there is no current-user DB
        // scope. Run without one to faithfully reproduce production (and guard the regression
        // where session revocation threw "No authenticated user is associated with this scope").
        await using var context = TestHelpers.NewInMemoryContext(currentUserId: null);
        var user = SeedUser(context, "alice", "old-password");
        context.UserSessions.Add(new UserSession
        {
            Token = "existing-session",
            Username = "alice",
            UserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        });
        context.PendingTwoFactors.Add(new PendingTwoFactor
        {
            UserId = user.Id,
            Username = user.Username,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
        });
        context.SaveChanges();
        var service = NewService(context);

        var setup = await service.SetupSecurityQuestionsAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        });

        Assert.IsType<OkObjectResult>(setup);
        Assert.True(context.AppUsers.Single().HasSetupSecurityQuestions);

        // Answer normalization tolerates case/whitespace, but every distinct answer is required.
        var reset = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "  rEx " },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        }, "new-password");

        Assert.IsType<OkObjectResult>(reset);
        // All prior sessions are revoked.
        Assert.Empty(context.UserSessions);
        Assert.Empty(context.PendingTwoFactors);
        // Old password no longer works; the new one does.
        Assert.IsType<UnauthorizedObjectResult>(await service.LoginAsync("alice", "old-password", null, null, null, null));
        Assert.IsType<OkObjectResult>(await service.LoginAsync("alice", "new-password", null, null, null, null));
    }

    [Fact]
    public async Task SecurityQuestions_RecoveryReset_WithTooManyWrongAnswers_IsRejected()
    {
        await using var context = TestHelpers.NewInMemoryContext(currentUserId: null);
        SeedUser(context, "alice", "old-password");
        var service = NewService(context);

        await service.SetupSecurityQuestionsAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        });

        // Only one correct -> below the 2-of-3 threshold, rejected.
        var reset = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "wrong" },
            new() { QuestionId = 1, Answer = "wrong" },
            new() { QuestionId = 2, Answer = "London" },
        }, "new-password");

        Assert.IsType<BadRequestObjectResult>(reset);
        // Password is unchanged: the original still works.
        Assert.IsType<OkObjectResult>(await service.LoginAsync("alice", "old-password", null, null, null, null));
    }

    [Fact]
    public async Task SecurityQuestions_RecoveryReset_RejectsDuplicateQuestionIds()
    {
        await using var context = TestHelpers.NewInMemoryContext(currentUserId: null);
        SeedUser(context, "alice", "old-password");
        var service = NewService(context);
        await service.SetupSecurityQuestionsAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        });

        var reset = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "wrong" },
        }, "new-password");

        Assert.IsType<BadRequestObjectResult>(reset);
        Assert.IsType<OkObjectResult>(await service.LoginAsync("alice", "old-password", null, null, null, null));
    }

    [Fact]
    public async Task SecurityQuestions_RecoveryReset_RejectsOversizedAnswersBeforeHashing()
    {
        await using var context = TestHelpers.NewInMemoryContext(currentUserId: null);
        SeedUser(context, "alice", "old-password");
        var service = NewService(context);
        await service.SetupSecurityQuestionsAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        });

        var reset = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = new string('x', 257) },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        }, "new-password");

        Assert.IsType<BadRequestObjectResult>(reset);
        Assert.Equal(0, context.AppUsers.Single().SecurityQuestionRecoveryFailedAttempts);
    }

    [Fact]
    public async Task SecurityQuestions_RecoveryReset_LocksAfterRepeatedFailures()
    {
        await using var context = TestHelpers.NewInMemoryContext(currentUserId: null);
        SeedUser(context, "alice", "old-password");
        var service = NewService(context, TestHelpers.NewConfiguration(
            ("Auth:MaxSecurityQuestionRecoveryAttempts", "2"),
            ("Auth:SecurityQuestionRecoveryLockoutMinutes", "15")));
        await service.SetupSecurityQuestionsAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        });
        var wrongAnswers = new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "wrong" },
            new() { QuestionId = 1, Answer = "wrong" },
            new() { QuestionId = 2, Answer = "wrong" },
        };

        Assert.IsType<BadRequestObjectResult>(
            await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", wrongAnswers, "new-password"));
        var threshold = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", wrongAnswers, "new-password");
        Assert.Equal(429, Assert.IsType<ObjectResult>(threshold).StatusCode);
        var correctWhileLocked = await service.VerifySecurityQuestionsAndResetPasswordAsync("alice", new List<QuestionAnswerDto>
        {
            new() { QuestionId = 0, Answer = "Rex" },
            new() { QuestionId = 1, Answer = "Civic" },
            new() { QuestionId = 2, Answer = "London" },
        }, "new-password");
        Assert.Equal(429, Assert.IsType<ObjectResult>(correctWhileLocked).StatusCode);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public async Task RegisterAsync_RejectsPasswordsOutsideTheSupportedLength(string password)
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var result = await NewService(context).RegisterAsync("alice", password);
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(context.AppUsers);
    }

    [Fact]
    public async Task ChangePasswordAsync_UsesTheSharedPasswordVerificationLockout()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        SeedUser(context, "alice", "old-password");
        var service = NewService(context, TestHelpers.NewConfiguration(
            ("Auth:MaxPasswordVerificationAttempts", "2"),
            ("Auth:PasswordVerificationLockoutMinutes", "15")));

        Assert.IsType<BadRequestObjectResult>(
            await service.ChangePasswordAsync("alice", "wrong", "new-password", "token"));
        var threshold = await service.ChangePasswordAsync("alice", "wrong", "new-password", "token");
        Assert.Equal(429, Assert.IsType<ObjectResult>(threshold).StatusCode);
        var correctWhileLocked = await service.ChangePasswordAsync(
            "alice", "old-password", "new-password", "token");
        Assert.Equal(429, Assert.IsType<ObjectResult>(correctWhileLocked).StatusCode);
    }

    [Fact]
    public async Task ChangePasswordAsync_RejectsSamePasswordWithoutRevokingOtherSessions()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var user = SeedUser(context, "alice", "same-password-123");
        var sessionService = new AuthSessionService(context);
        var current = await sessionService.CreateSessionAsync(user, "dev-1", "Phone", "127.0.0.1", "UA");
        var other = await sessionService.CreateSessionAsync(user, "dev-2", "Laptop", "127.0.0.1", "UA");
        var service = NewService(context);

        var result = await service.ChangePasswordAsync(
            "alice",
            "same-password-123",
            "same-password-123",
            current.Token);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(badRequest.Value));
        Assert.Equal("New password must be different from your current password.", json.RootElement.GetProperty("message").GetString());
        Assert.Equal(2, context.UserSessions.Count(s => s.UserId == user.Id));
        Assert.Contains(context.UserSessions, s => s.Id == other.Id);
    }

    [Fact]
    public async Task ChangePasswordRevokesPendingTwoFactorSignIns()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        SeedUser(context, "alice", "old-password", protector.Protect(secret));
        var service = NewService(context, provider: provider);
        await service.LoginAsync("alice", "old-password", null, null, null, null);
        var pendingId = Assert.Single(context.PendingTwoFactors).Id;

        Assert.IsType<OkObjectResult>(await service.ChangePasswordAsync("alice", "old-password", "new-password", "current"));
        Assert.Empty(context.PendingTwoFactors);
        var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
        Assert.IsType<UnauthorizedObjectResult>(await service.LoginTwoFactorAsync(pendingId.ToString(), code, null, null));
    }

    [Fact]
    public void RecoveryStartAlwaysReturnsThePublicQuestionCatalog()
    {
        var known = ResultBody(AuthAccountService.GetSecurityQuestionsForRecovery("known"));
        var other = ResultBody(AuthAccountService.GetSecurityQuestionsForRecovery("other"));
        Assert.Equal(known.GetProperty("questions").GetRawText(), other.GetProperty("questions").GetRawText());
        Assert.Equal(AuthAccountService.GetAvailableSecurityQuestions().Count, known.GetProperty("questions").GetArrayLength());
    }

    [Fact]
    public async Task RegeneratingRecoveryCodesRequiresAnExistingSecondFactor()
    {
        await using var context = TestHelpers.NewInMemoryContext();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        SeedUser(context, "alice", "password123", protector.Protect(secret));
        var service = NewService(context, provider: provider);
        Assert.IsType<BadRequestObjectResult>(await service.RegenerateRecoveryCodesAsync("alice", "password123", null));

        var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();
        Assert.IsType<OkObjectResult>(await service.RegenerateRecoveryCodesAsync("alice", "password123", code));
        Assert.IsType<BadRequestObjectResult>(await service.RegenerateRecoveryCodesAsync("alice", "password123", code));
    }

    private static AuthAccountService NewService(
        Database.AppDbContext context,
        IConfiguration? configuration = null,
        IDataProtectionProvider? provider = null)
    {
        var protector = new SecretProtector(provider ?? new EphemeralDataProtectionProvider());
        var sessionService = new AuthSessionService(context);
        return new AuthAccountService(
            context,
            configuration ?? TestHelpers.NewConfiguration(),
            new TotpService(),
            protector,
            new RecoveryCodeService(context, TestHelpers.FastPasswordHasher),
            sessionService,
            passwordHasher: TestHelpers.FastPasswordHasher);
    }

    private static AppUser SeedUser(
        Database.AppDbContext context,
        string username,
        string password,
        string? protectedTotpSecret = null)
    {
        var user = new AppUser
        {
            Id = TestHelpers.DefaultUserId,
            Username = username,
            TotpEnabled = protectedTotpSecret != null,
            TotpSecret = protectedTotpSecret
        };
        user.PasswordHash = TestHelpers.FastPasswordHasher.HashPassword(user.Username, password);
        context.AppUsers.Add(user);
        context.SaveChanges();
        return user;
    }

    private static JsonElement ResultBody(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        return json.RootElement.Clone();
    }

    private static string PendingToken(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        return json.RootElement.GetProperty("pendingToken").GetString()!;
    }
}
