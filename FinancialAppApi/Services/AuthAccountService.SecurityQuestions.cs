using FinancialAppApi.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

public partial class AuthAccountService
{
    private const int MaxSecurityQuestionAnswerLength = 256;

    public static List<string> GetAvailableSecurityQuestions()
    {
        // Append-only: the position (index) of each entry is the persisted QuestionId,
        // so never reorder or remove existing questions — only add new ones at the end.
        return new List<string>
        {
            "What was the name of your first pet?",
            "What was the model of your first car?",
            "In what city were you born?",
            "What is your mother's maiden name?",
            "What was the name of your elementary school?",
            "What was your childhood nickname?",
            "What is the name of your favourite teacher?",
            "What was the name of the street you grew up on?",
            "What is your favourite book?",
            "What was the name of your first employer?",
            "In what city did your parents meet?",
            "What is the name of your favourite childhood friend?",
            "What was your dream job as a child?",
            "What is the make and model of your dream car?",
            "What is your favourite movie?",
            "What was the destination of your first flight?"
        };
    }

    public async Task<IActionResult> SetupSecurityQuestionsAsync(
        string? username,
        List<QuestionAnswerDto> answers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(username)) return new UnauthorizedResult();
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(u => u.Username == username, cancellationToken);
        if (user == null) return new UnauthorizedResult();

        if (user.HasSetupSecurityQuestions)
        {
            return new BadRequestObjectResult(new { message = "Security questions are already set up." });
        }

        return await SaveSecurityQuestionsAsync(user, answers, cancellationToken);
    }

    public async Task<IActionResult> RotateSecurityQuestionsAsync(
        string? username, string password, string? code, List<QuestionAnswerDto> answers, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(username)) return new UnauthorizedResult();
        await using var lease = await LockAuthenticationAsync(username, cancellationToken);
        var user = await _context.AppUsers.SingleOrDefaultAsync(item => item.Username == username, cancellationToken);
        if (user is null) return new UnauthorizedResult();
        var passwordFailure = await VerifyPasswordForSensitiveActionAsync(user, password, cancellationToken);
        if (passwordFailure is not null) return passwordFailure;
        if (user.TotpEnabled && (string.IsNullOrEmpty(user.TotpSecret) ||
            !await VerifySecondFactorAsync(user, code, cancellationToken)))
            return new BadRequestObjectResult(new { message = "Enter a valid verification or recovery code." });

        return await SaveSecurityQuestionsAsync(user, answers, cancellationToken);
    }

    private async Task<IActionResult> SaveSecurityQuestionsAsync(
        AppUser user, List<QuestionAnswerDto> answers, CancellationToken cancellationToken)
    {
        if (answers == null || answers.Count != 3 || answers.Any(answer => answer is null))
        {
            return new BadRequestObjectResult(new { message = "You must provide answers to exactly 3 questions." });
        }

        var uniqueQuestionIds = answers.Select(a => a.QuestionId).Distinct().Count();
        if (uniqueQuestionIds != 3)
        {
            return new BadRequestObjectResult(new { message = "You must select 3 distinct questions." });
        }

        var availableQuestionsCount = GetAvailableSecurityQuestions().Count;
        if (answers.Any(a => a.QuestionId < 0 || a.QuestionId >= availableQuestionsCount))
        {
             return new BadRequestObjectResult(new { message = "Invalid question selected." });
        }

        if (answers.Any(answer => string.IsNullOrWhiteSpace(answer.Answer) ||
            answer.Answer.Length > MaxSecurityQuestionAnswerLength))
            return new BadRequestObjectResult(new { message = $"Answers must be between 1 and {MaxSecurityQuestionAnswerLength} characters." });

        var previous = await _context.SecurityQuestionAnswers.Where(item => item.UserId == user.Id)
            .ToDictionaryAsync(item => item.QuestionId, cancellationToken);
        _context.SecurityQuestionAnswers.RemoveRange(previous.Values
            .Where(item => answers.All(answer => answer.QuestionId != item.QuestionId)));
        foreach (var answer in answers)
        {
            var hash = _passwordHasher.HashPassword(user.Username, SecurityQuestionNormalization.NormalizeAnswer(answer.Answer));
            if (previous.TryGetValue(answer.QuestionId, out var existing))
                existing.AnswerHash = hash;
            else
                _context.SecurityQuestionAnswers.Add(new SecurityQuestionAnswer
                {
                    UserId = user.Id,
                    QuestionId = answer.QuestionId,
                    AnswerHash = hash
                });
        }

        user.HasSetupSecurityQuestions = true;
        await _context.SaveChangesAsync(cancellationToken);

        return new OkObjectResult(new { message = "Security questions configured successfully." });
    }

    public static IActionResult GetSecurityQuestionsForRecovery(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) return new BadRequestObjectResult(new { message = "Username is required." });

        // Recovery must show the same questions even when no account exists.
        var questions = GetAvailableSecurityQuestions().Select((question, id) => new { QuestionId = id, Question = question });
        return new OkObjectResult(new { username = username.Trim(), questions });
    }

    public async Task<IActionResult> VerifySecurityQuestionsAndResetPasswordAsync(
        string username,
        List<QuestionAnswerDto> answers,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(newPassword))
        {
            return new BadRequestObjectResult(new { message = "Username and new password are required." });
        }

        var normalizedUsername = username.Trim().ToUpperInvariant();
        await using var lease = await LockAuthenticationAsync(normalizedUsername, cancellationToken);
        var user = await _context.AppUsers
            .FirstOrDefaultAsync(
                u => u.NormalizedUsername == normalizedUsername,
                cancellationToken);

        if (user == null || !user.HasSetupSecurityQuestions)
            return new BadRequestObjectResult(new { message = "The recovery details did not match." });

        if (user.SecurityQuestionRecoveryLockedUntil.HasValue &&
            user.SecurityQuestionRecoveryLockedUntil.Value > DateTime.UtcNow)
        {
            return SecurityQuestionRecoveryLockedResult(user.SecurityQuestionRecoveryLockedUntil.Value);
        }

        if (answers == null || answers.Count != 3 || answers.Select(answer => answer.QuestionId).Distinct().Count() != 3)
        {
            return new BadRequestObjectResult(new { message = "You must answer all 3 distinct questions." });
        }
        if (answers.Any(answer =>
                string.IsNullOrWhiteSpace(answer.Answer) ||
                answer.Answer.Length > MaxSecurityQuestionAnswerLength))
        {
            return new BadRequestObjectResult(new { message = "Invalid recovery answers." });
        }
        var passwordError = ValidateNewPassword(newPassword);
        if (passwordError != null) return new BadRequestObjectResult(new { message = passwordError });

        var storedAnswers = await _context.SecurityQuestionAnswers
            .Where(sqa => sqa.UserId == user.Id)
            .ToListAsync(cancellationToken);

        if (storedAnswers.Count != 3)
        {
            return new BadRequestObjectResult(new { message = "Internal error regarding stored questions." });
        }

        int correctAnswers = 0;

        foreach (var answer in answers)
        {
            var stored = storedAnswers.FirstOrDefault(s => s.QuestionId == answer.QuestionId);
            if (stored != null)
            {
                var normalized = SecurityQuestionNormalization.NormalizeAnswer(answer.Answer);
                var result = _passwordHasher.VerifyHashedPassword(user.Username, stored.AnswerHash, normalized);
                if (result != PasswordVerificationResult.Failed)
                {
                    correctAnswers++;
                }
            }
        }

        if (correctAnswers == storedAnswers.Count)
        {
            user.PasswordHash = _passwordHasher.HashPassword(user.Username, newPassword);
            user.PendingTotpSecret = null;
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            user.PasswordVerificationFailedAttempts = 0;
            user.PasswordVerificationLockedUntil = null;
            user.TwoFactorFailedAttempts = 0;
            user.TwoFactorLockedUntil = null;
            user.SecurityQuestionRecoveryFailedAttempts = 0;
            user.SecurityQuestionRecoveryLockedUntil = null;

            // Both services share the scoped context. Persist the password and the revocation
            // of authenticated and pending sessions in the same SaveChanges call.
            await RemovePendingTwoFactorsAsync(user.Id, cancellationToken);
            await _authSessionService.RevokeAllSessionsForUserAsync(
                user.Id,
                cancellationToken);

            return new OkObjectResult(new { message = "Password reset successfully." });
        }

        var lockedUntil = await RecordSecurityQuestionRecoveryFailureAsync(user.Id, cancellationToken);
        if (lockedUntil.HasValue && lockedUntil.Value > DateTime.UtcNow)
        {
            return SecurityQuestionRecoveryLockedResult(lockedUntil.Value);
        }

        return new BadRequestObjectResult(new { message = "The recovery details did not match." });
    }
}
