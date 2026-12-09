using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OtpNet;

namespace BudgetApp.Controllers;

public sealed class AccountController(
    IConfiguration config,
    IHttpClientFactory httpFactory,
    BudgetDbContext db,
    IDataProtectionProvider dpProvider,
    CurrentUserService currentUser,
    TotpService totpService) : Controller
{
    private const string TwoFactorCookieName = ".Budget.TwoFactor";
    private IDataProtector TfProtector => dpProvider.CreateProtector("BudgetApp.TwoFactor.v1");

    private sealed record TfChallenge(
        string UserId, string Username, string Email,
        string RealmAccess, bool IsApproved, bool IsAdmin, string ReturnUrl, string HouseholdId);

    // ── Login ─────────────────────────────────────────────────────────────────

    [HttpGet, AllowAnonymous]
    public IActionResult Login(string? returnUrl = null)
    {
        returnUrl = SafeReturnUrl(returnUrl);
        if (User.Identity?.IsAuthenticated == true)
            return LocalRedirect(returnUrl);
        ViewBag.ReturnUrl = returnUrl;
        return View();
    }

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string username, string password, string? returnUrl, CancellationToken ct)
    {
        returnUrl = SafeReturnUrl(returnUrl);
        ViewBag.ReturnUrl = returnUrl;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            ViewBag.Error = "Enter your username and password.";
            return View();
        }

        var kc = config.GetSection("Keycloak");
        var tokenUrl = $"{kc["Authority"]}/protocol/openid-connect/token";

        var formData = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"]    = "password",
            ["client_id"]     = kc["ClientId"]!,
            ["client_secret"] = kc["ClientSecret"]!,
            ["username"]      = username,
            ["password"]      = password,
            ["scope"]         = "openid profile email"
        });

        string body;
        try
        {
            using var client = httpFactory.CreateClient();
            var response = await client.PostAsync(tokenUrl, formData, ct).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                ViewBag.Error = ParseKeycloakError(body);
                return View();
            }
        }
        catch (HttpRequestException)
        {
            ViewBag.Error = "Cannot reach the authentication server. Try again later.";
            return View();
        }

        JwtSecurityToken jwt;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
            jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
        }
        catch
        {
            ViewBag.Error = "Authentication error. Please try again.";
            return View();
        }

        var userId            = jwt.Subject;
        var preferredUsername = jwt.Claims.FirstOrDefault(c => c.Type == "preferred_username")?.Value ?? username;
        var email             = jwt.Claims.FirstOrDefault(c => c.Type == "email")?.Value ?? "";

        var budgetUser = await db.BudgetUsers.FindAsync(new object[] { userId }, ct).ConfigureAwait(false);
        if (budgetUser is null)
        {
            var isFirst = !await db.BudgetUsers.AnyAsync(ct).ConfigureAwait(false);
            budgetUser = new BudgetUser
            {
                Id          = userId,
                Email       = email,
                DisplayName = preferredUsername,
                IsApproved  = isFirst,
                IsAdmin     = isFirst,
                CreatedUtc  = DateTime.UtcNow,
                ApprovedUtc = isFirst ? DateTime.UtcNow : null
            };
            db.BudgetUsers.Add(budgetUser);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var householdId = budgetUser.HouseholdId ?? budgetUser.Id;

        // 2FA: redirect to dedicated challenge page
        if (budgetUser.TotpEnabled && !string.IsNullOrEmpty(budgetUser.TotpSecret))
        {
            var tfRealmAccess = jwt.Claims.FirstOrDefault(c => c.Type == "realm_access")?.Value ?? "";
            var challenge = new TfChallenge(userId, preferredUsername, email,
                tfRealmAccess, budgetUser.IsApproved, budgetUser.IsAdmin, returnUrl, householdId);
            var encrypted = TfProtector.Protect(JsonSerializer.Serialize(challenge));
            Response.Cookies.Append(TwoFactorCookieName, encrypted, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Expires  = DateTimeOffset.UtcNow.AddMinutes(5)
            });
            return RedirectToAction(nameof(Verify2FA));
        }

        var claims = BuildClaims(userId, preferredUsername, email,
            jwt.Claims.FirstOrDefault(c => c.Type == "realm_access")?.Value,
            budgetUser.IsApproved, budgetUser.IsAdmin, householdId);

        await SignInAsync(claims, ct).ConfigureAwait(false);

        return budgetUser.IsApproved
            ? LocalRedirect(returnUrl)
            : Redirect("/Account/Pending");
    }

    // ── 2FA challenge ─────────────────────────────────────────────────────────

    [HttpGet, AllowAnonymous]
    public IActionResult Verify2FA()
    {
        if (!Request.Cookies.ContainsKey(TwoFactorCookieName))
            return RedirectToAction(nameof(Login));
        return View();
    }

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Verify2FA(string code, CancellationToken ct)
    {
        if (!Request.Cookies.TryGetValue(TwoFactorCookieName, out var encrypted))
            return RedirectToAction(nameof(Login));

        TfChallenge challenge;
        try { challenge = JsonSerializer.Deserialize<TfChallenge>(TfProtector.Unprotect(encrypted))!; }
        catch { return RedirectToAction(nameof(Login)); }

        var budgetUser = await db.BudgetUsers.FindAsync(new object[] { challenge.UserId }, ct).ConfigureAwait(false);
        if (budgetUser is null || !budgetUser.TotpEnabled || string.IsNullOrEmpty(budgetUser.TotpSecret))
            return RedirectToAction(nameof(Login));

        if (totpService.IsLockedOut(budgetUser.Id))
        {
            Response.Cookies.Delete(TwoFactorCookieName);
            TempData["Notice"] = "Too many wrong codes. Wait 15 minutes, then sign in again.";
            return RedirectToAction(nameof(Login));
        }

        if (!totpService.Verify(budgetUser, code))
        {
            ViewBag.Error = "Invalid code. Try again.";
            return View();
        }

        Response.Cookies.Delete(TwoFactorCookieName);

        var claims = BuildClaims(challenge.UserId, challenge.Username, challenge.Email,
            challenge.RealmAccess, challenge.IsApproved, challenge.IsAdmin, challenge.HouseholdId);

        await SignInAsync(claims, ct).ConfigureAwait(false);

        return challenge.IsApproved
            ? LocalRedirect(SafeReturnUrl(challenge.ReturnUrl))
            : Redirect("/Account/Pending");
    }

    // ── Logout ────────────────────────────────────────────────────────────────

    [HttpPost, ValidateAntiForgeryToken, Authorize]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
        return Redirect("/Account/Login");
    }

    // ── Register ──────────────────────────────────────────────────────────────

    [HttpGet, AllowAnonymous]
    public async Task<IActionResult> Register(string? token, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated == true) return Redirect("/");

        if (string.IsNullOrEmpty(token))
        {
            ViewBag.TokenError = InviteOnlyMessage;
        }
        else
        {
            var invite = await db.Invitations
                .FirstOrDefaultAsync(i => i.Token == token && !i.IsUsed && i.ExpiresAt > DateTime.UtcNow, ct)
                .ConfigureAwait(false);
            if (invite is null)
            {
                ViewBag.TokenError = "This invite link is invalid or has expired.";
            }
            else
            {
                ViewBag.Token = token;
                ViewBag.InvitedBy = invite.InvitedByName;
            }
        }
        return View();
    }

    // Sign-up is invite-only: an existing member creates a link on their Profile page, and the newcomer
    // joins that member's household already approved. Without a valid link nothing is created in Keycloak.
    private const string InviteOnlyMessage =
        "Sign-up is invite only. Ask a member of your household to send you an invite link from their Profile page.";

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(
        string username, string firstName, string lastName,
        string email, string password, string confirmPassword,
        string? token,
        CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated == true) return Redirect("/");
        if (string.IsNullOrEmpty(token))
        {
            ViewBag.TokenError = InviteOnlyMessage;
            return View();
        }

        var invite = await db.Invitations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Token == token && !i.IsUsed && i.ExpiresAt > DateTime.UtcNow, ct)
            .ConfigureAwait(false);
        if (invite is null)
        {
            ViewBag.TokenError = "This invite link is invalid or has expired. Ask your household member for a new one.";
            return View();
        }
        ViewBag.Token     = token;
        ViewBag.InvitedBy = invite.InvitedByName;

        username = username?.Trim() ?? "";
        email    = email?.Trim() ?? "";
        password ??= "";
        if (username.Length == 0 || email.Length == 0) { ViewBag.Error = "Enter a username and email."; return View(); }
        if (password != confirmPassword) { ViewBag.Error = "Passwords do not match."; return View(); }
        if (password.Length < 8)        { ViewBag.Error = "Password must be at least 8 characters."; return View(); }

        var kc        = config.GetSection("Keycloak");
        var authority = kc["Authority"]!;
        var (adminUrl, realm) = SplitAuthority(authority);

        var adminToken = await GetAdminTokenAsync(adminUrl, kc["AdminUsername"]!, kc["AdminPassword"]!, ct).ConfigureAwait(false);
        if (adminToken is null) { ViewBag.Error = "Registration is temporarily unavailable."; return View(); }

        // Claim the invite before creating the account, so one link can't be used for two sign-ups at once.
        var now = DateTime.UtcNow;
        var claimed = await db.Invitations
            .Where(i => i.Id == invite.Id && !i.IsUsed && i.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.IsUsed, true).SetProperty(i => i.UsedAt, now), ct)
            .ConfigureAwait(false);
        if (claimed != 1)
        {
            ViewBag.Token = null;
            ViewBag.TokenError = "This invite link has already been used. Ask your household member for a new one.";
            return View();
        }

        async Task ReleaseInviteAsync() =>
            await db.Invitations.Where(i => i.Id == invite.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.IsUsed, false).SetProperty(i => i.UsedAt, (DateTime?)null),
                    CancellationToken.None)
                .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(new
        {
            username, firstName, lastName, email,
            enabled = true, emailVerified = true,
            credentials = new[] { new { type = "password", value = password, temporary = false } }
        });

        using var client = httpFactory.CreateClient();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{adminUrl}/admin/realms/{realm}/users")
            {
                Headers = { { "Authorization", $"Bearer {adminToken}" } },
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            }, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            await ReleaseInviteAsync().ConfigureAwait(false);
            ViewBag.Error = "Registration is temporarily unavailable.";
            return View();
        }

        if (!response.IsSuccessStatusCode)
        {
            await ReleaseInviteAsync().ConfigureAwait(false);
            ViewBag.Error = response.StatusCode == System.Net.HttpStatusCode.Conflict
                ? "That username or email is already in use."
                : "Registration failed. Please try again.";
            return View();
        }

        // Pre-create the approved BudgetUser in the inviter's household. Keycloak's create response gives
        // the new user's URL in Location (…/users/{id}); fall back to a search by username.
        try
        {
            var newUserId = response.Headers.Location?.Segments.LastOrDefault()?.TrimEnd('/');
            if (string.IsNullOrEmpty(newUserId))
            {
                var search = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get,
                    $"{adminUrl}/admin/realms/{realm}/users?username={Uri.EscapeDataString(username)}&exact=true")
                { Headers = { { "Authorization", $"Bearer {adminToken}" } } }, ct).ConfigureAwait(false);
                if (search.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await search.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    var users = doc.RootElement.EnumerateArray().ToList();
                    if (users.Count > 0 && users[0].TryGetProperty("id", out var idEl))
                        newUserId = idEl.GetString();
                }
            }

            if (!string.IsNullOrEmpty(newUserId)
                && await db.BudgetUsers.FindAsync(new object[] { newUserId }, ct).ConfigureAwait(false) is null)
            {
                db.BudgetUsers.Add(new BudgetUser
                {
                    Id          = newUserId,
                    Email       = email,
                    DisplayName = username,
                    IsApproved  = true,
                    IsAdmin     = false,
                    CreatedUtc  = DateTime.UtcNow,
                    ApprovedUtc = DateTime.UtcNow,
                    HouseholdId = invite.HouseholdId
                });
            }
            var used = await db.Invitations.FirstAsync(i => i.Id == invite.Id, ct).ConfigureAwait(false);
            used.UsedByDisplayName = username;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or DbUpdateException)
        {
            /* non-fatal: the account exists; an admin can approve it under Admin */
        }

        TempData["Notice"] = $"Account created! You've been added to {invite.InvitedByName}'s household. Sign in now.";
        return RedirectToAction(nameof(Login));
    }

    // ── Invite link generation ────────────────────────────────────────────────

    [HttpPost, Authorize, ValidateAntiForgeryToken]
    public async Task<IActionResult> GenerateInvite(CancellationToken ct)
    {
        var userId     = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var budgetUser = await db.BudgetUsers.FindAsync(new object[] { userId }, ct).ConfigureAwait(false);
        // Invites create approved accounts, so only approved members may hand them out.
        if (budgetUser is not { IsApproved: true }) return Forbid();
        var householdId = budgetUser.HouseholdId ?? userId;

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        db.Invitations.Add(new Invitation
        {
            Token         = token,
            HouseholdId   = householdId,
            InvitedByName = currentUser.DisplayName,
            CreatedAt     = DateTime.UtcNow,
            ExpiresAt     = DateTime.UtcNow.AddDays(7)
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        TempData["InviteLink"] = $"{Request.Scheme}://{Request.Host}/Account/Register?token={token}";
        return RedirectToAction(nameof(Profile));
    }

    // ── Forgot Password ───────────────────────────────────────────────────────

    [HttpGet, AllowAnonymous]
    public IActionResult ForgotPassword() => View();

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(string username, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            var kc = config.GetSection("Keycloak");
            var (adminUrl, realm) = SplitAuthority(kc["Authority"]!);
            var adminToken = await GetAdminTokenAsync(adminUrl, kc["AdminUsername"]!, kc["AdminPassword"]!, ct).ConfigureAwait(false);
            if (adminToken is not null)
            {
                try
                {
                    using var client = httpFactory.CreateClient();
                    var search = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get,
                        $"{adminUrl}/admin/realms/{realm}/users?username={Uri.EscapeDataString(username)}&exact=true")
                    { Headers = { { "Authorization", $"Bearer {adminToken}" } } }, ct).ConfigureAwait(false);

                    if (search.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await search.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                        var users = doc.RootElement.EnumerateArray().ToList();
                        if (users.Count > 0 && users[0].TryGetProperty("id", out var idEl))
                        {
                            await client.SendAsync(new HttpRequestMessage(HttpMethod.Put,
                                $"{adminUrl}/admin/realms/{realm}/users/{idEl.GetString()}/execute-actions-email")
                            {
                                Headers = { { "Authorization", $"Bearer {adminToken}" } },
                                Content = new StringContent("[\"UPDATE_PASSWORD\"]", Encoding.UTF8, "application/json")
                            }, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch { /* always show generic message */ }
            }
        }

        TempData["Notice"] = "If that account exists and email is configured, a reset link has been sent. Otherwise, contact your administrator.";
        return RedirectToAction(nameof(Login));
    }

    // ── Profile ───────────────────────────────────────────────────────────────

    [HttpGet, Authorize]
    public async Task<IActionResult> Profile(CancellationToken ct)
    {
        var userId     = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var user       = await db.BudgetUsers.FindAsync(new object[] { userId }, ct).ConfigureAwait(false);
        var householdId = user?.HouseholdId ?? userId;

        var members = await db.BudgetUsers
            .Where(u => u.HouseholdId == householdId || (u.HouseholdId == null && u.Id == householdId))
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        ViewBag.TotpEnabled      = user?.TotpEnabled ?? false;
        ViewBag.HouseholdMembers = members;
        ViewBag.InviteLink       = TempData["InviteLink"] as string;
        return View();
    }

    [HttpPost, Authorize, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(
        string currentPassword, string newPassword, string confirmPassword, CancellationToken ct)
    {
        if (newPassword != confirmPassword)
        { TempData["PwError"] = "New passwords do not match."; return RedirectToAction(nameof(Profile)); }
        if (newPassword.Length < 8)
        { TempData["PwError"] = "Password must be at least 8 characters."; return RedirectToAction(nameof(Profile)); }

        var kc = config.GetSection("Keycloak");
        var (adminUrl, realm) = SplitAuthority(kc["Authority"]!);

        using var client = httpFactory.CreateClient();
        var verify = await client.PostAsync(
            $"{kc["Authority"]}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = kc["ClientId"]!,
                ["client_secret"] = kc["ClientSecret"]!,
                ["username"] = User.FindFirst("preferred_username")?.Value ?? "",
                ["password"] = currentPassword, ["scope"] = "openid"
            }), ct).ConfigureAwait(false);

        if (!verify.IsSuccessStatusCode)
        { TempData["PwError"] = "Current password is incorrect."; return RedirectToAction(nameof(Profile)); }

        var adminToken = await GetAdminTokenAsync(adminUrl, kc["AdminUsername"]!, kc["AdminPassword"]!, ct).ConfigureAwait(false);
        if (adminToken is null)
        { TempData["PwError"] = "Password change temporarily unavailable."; return RedirectToAction(nameof(Profile)); }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var reset  = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put,
            $"{adminUrl}/admin/realms/{realm}/users/{userId}/reset-password")
        {
            Headers = { { "Authorization", $"Bearer {adminToken}" } },
            Content = new StringContent(
                JsonSerializer.Serialize(new { type = "password", value = newPassword, temporary = false }),
                Encoding.UTF8, "application/json")
        }, ct).ConfigureAwait(false);

        TempData[reset.IsSuccessStatusCode ? "PwSuccess" : "PwError"] =
            reset.IsSuccessStatusCode ? "Password updated successfully." : "Failed to update password. Try again.";
        return RedirectToAction(nameof(Profile));
    }

    // ── 2FA Setup ─────────────────────────────────────────────────────────────

    [HttpGet, Authorize]
    public IActionResult Setup2FA()
    {
        var secret   = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        var username = User.FindFirst("preferred_username")?.Value ?? "user";
        ViewBag.Secret  = secret;
        ViewBag.OtpAuth = $"otpauth://totp/Budget:{Uri.EscapeDataString(username)}?secret={secret}&issuer=Budget&algorithm=SHA1&digits=6&period=30";
        return View();
    }

    [HttpPost, Authorize, ValidateAntiForgeryToken]
    public async Task<IActionResult> Setup2FA(string secret, string code, CancellationToken ct)
    {
        bool valid = false;
        try
        {
            var totp = new Totp(Base32Encoding.ToBytes(secret));
            valid = totp.VerifyTotp(code?.Trim() ?? "", out _, new VerificationWindow(2, 2));
        }
        catch { }

        if (!valid)
        {
            var username = User.FindFirst("preferred_username")?.Value ?? "user";
            ViewBag.Error   = "Invalid code — check your authenticator app and try again.";
            ViewBag.Secret  = secret;
            ViewBag.OtpAuth = $"otpauth://totp/Budget:{Uri.EscapeDataString(username)}?secret={secret}&issuer=Budget&algorithm=SHA1&digits=6&period=30";
            return View();
        }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var user   = await db.BudgetUsers.FindAsync(new object[] { userId! }, ct).ConfigureAwait(false);
        if (user is not null)
        {
            user.TotpSecret  = secret;
            user.TotpEnabled = true;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        TempData["TotpSuccess"] = "Two-factor authentication enabled.";
        return RedirectToAction(nameof(Profile));
    }

    [HttpPost, Authorize, ValidateAntiForgeryToken]
    public async Task<IActionResult> Disable2FA(CancellationToken ct)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var user   = await db.BudgetUsers.FindAsync(new object[] { userId! }, ct).ConfigureAwait(false);
        if (user is not null)
        {
            user.TotpSecret  = null;
            user.TotpEnabled = false;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        TempData["TotpSuccess"] = "Two-factor authentication disabled.";
        return RedirectToAction(nameof(Profile));
    }

    // ── Status pages ──────────────────────────────────────────────────────────

    [HttpGet, Authorize]
    public IActionResult Pending() => View();

    [HttpGet, AllowAnonymous]
    public IActionResult AccessDenied() => View();

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static List<Claim> BuildClaims(
        string userId, string username, string email,
        string? realmAccess, bool isApproved, bool isAdmin, string householdId)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new("preferred_username",      username),
            new(ClaimTypes.Email,          email),
            new(ClaimTypes.Name,           username),
            new("household_id",            householdId),
        };

        if (realmAccess is not null)
        {
            try
            {
                using var ra = JsonDocument.Parse(realmAccess);
                if (ra.RootElement.TryGetProperty("roles", out var roles))
                    foreach (var role in roles.EnumerateArray())
                        if (role.GetString() is { } r)
                            claims.Add(new Claim(ClaimTypes.Role, r));
            }
            catch { }
        }

        if (isApproved) claims.Add(new Claim("budget_approved", "true"));
        if (isAdmin)    claims.Add(new Claim("budget_admin",    "true"));
        return claims;
    }

    private async Task SignInAsync(List<Claim> claims, CancellationToken ct)
    {
        _ = ct;
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(10) })
            .ConfigureAwait(false);
    }

    /// <summary>Only same-site paths are allowed as a post-login destination; anything else goes home.</summary>
    private string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/";

    private static (string adminUrl, string realm) SplitAuthority(string authority)
    {
        var idx    = authority.IndexOf("/realms/", StringComparison.Ordinal);
        var admin  = idx >= 0 ? authority[..idx] : authority;
        var realm  = idx >= 0 ? authority[(idx + 8)..].Split('/')[0] : "budget";
        return (admin, realm);
    }

    private async Task<string?> GetAdminTokenAsync(string adminUrl, string username, string password, CancellationToken ct)
    {
        try
        {
            using var client = httpFactory.CreateClient();
            var response = await client.PostAsync(
                $"{adminUrl}/realms/master/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "password",
                    ["client_id"]  = "admin-cli",
                    ["username"]   = username,
                    ["password"]   = password
                }), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.GetProperty("access_token").GetString();
        }
        catch { return null; }
    }

    private static string ParseKeycloakError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error_description", out var desc))
            {
                var raw = desc.GetString() ?? "";
                if (raw.Contains("not fully set up", StringComparison.OrdinalIgnoreCase))
                    return "Your password must be changed — contact your administrator.";
                if (raw.Contains("Account disabled", StringComparison.OrdinalIgnoreCase))
                    return "Your account has been disabled.";
            }
        }
        catch { }
        return "Invalid username or password.";
    }
}
