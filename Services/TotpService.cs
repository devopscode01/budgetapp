using BudgetApp.Models;
using Microsoft.Extensions.Caching.Memory;
using OtpNet;

namespace BudgetApp.Services;

/// <summary>Checks 6-digit authenticator codes and locks a user out for a while after repeated wrong codes.</summary>
public sealed class TotpService(IMemoryCache cache)
{
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockoutWindow = TimeSpan.FromMinutes(15);

    private static string Key(string userId) => $"totp-failures:{userId}";

    public bool IsLockedOut(string userId) =>
        cache.TryGetValue(Key(userId), out int failures) && failures >= MaxFailures;

    /// <summary>True when the code is right. Wrong codes count toward the lockout; a right code clears it.</summary>
    public bool Verify(BudgetUser user, string? code)
    {
        if (string.IsNullOrEmpty(user.TotpSecret) || IsLockedOut(user.Id)) return false;

        var valid = false;
        try
        {
            var totp = new Totp(Base32Encoding.ToBytes(user.TotpSecret));
            valid = totp.VerifyTotp(code?.Trim() ?? "", out _, new VerificationWindow(2, 2));
        }
        catch (ArgumentException) { }

        if (valid)
        {
            cache.Remove(Key(user.Id));
        }
        else
        {
            var failures = cache.TryGetValue(Key(user.Id), out int n) ? n + 1 : 1;
            cache.Set(Key(user.Id), failures, LockoutWindow);
        }
        return valid;
    }
}
