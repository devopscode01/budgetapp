using BudgetApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class PlaidController(
    PlaidService plaid,
    CurrentUserService currentUser) : Controller
{
    public sealed class CreateLinkTokenRequest
    {
        public int? UpdatePlaidItemId { get; set; }
    }

    public sealed class ExchangeTokenRequest
    {
        public string? PublicToken { get; set; }
        public string? InstitutionId { get; set; }
        public string? InstitutionName { get; set; }
        public int? UpdatePlaidItemId { get; set; }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateLinkToken([FromBody] CreateLinkTokenRequest? req, CancellationToken ct)
    {
        var (token, error) = await plaid.CreateLinkTokenAsync(
            currentUser.UserId, req?.UpdatePlaidItemId, ct).ConfigureAwait(false);

        if (token is null)
            return BadRequest(new { error = error ?? "Unable to start Plaid Link." });

        return Ok(new { linkToken = token });
    }

    /// <summary>
    /// Landing page for Chase / Bank of America OAuth redirects. Resumes Plaid Link using the link_token stored in sessionStorage.
    /// </summary>
    [HttpGet]
    public IActionResult OAuthCallback() => View();

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ExchangeToken([FromBody] ExchangeTokenRequest? req, CancellationToken ct)
    {
        if (req is null)
            return BadRequest(new { ok = false, error = "Invalid request." });

        var (item, sync, error) = await plaid.CompleteLinkAsync(
            currentUser.UserId,
            req.PublicToken,
            req.InstitutionId,
            req.InstitutionName,
            req.UpdatePlaidItemId,
            ct).ConfigureAwait(false);

        if (error is not null || item is null)
            return BadRequest(new { ok = false, error = error ?? "Could not complete bank connection." });

        var verb = req.UpdatePlaidItemId.HasValue ? "Reconnected" : "Connected";
        string msg;
        bool ok;
        if (sync is not null && sync.Success)
        {
            msg = $"{verb} {item.InstitutionName} — {sync.Added} new transaction(s) imported" +
                  (sync.Skipped > 0 ? $", {sync.Skipped} already imported." : ".");
            ok = true;
        }
        else
        {
            msg = $"{verb} {item.InstitutionName}, but initial sync reported: {sync?.Error ?? "unknown error"}";
            ok = false;
        }

        TempData["ImportMsg"] = msg;
        TempData["ImportSuccess"] = ok;
        return Ok(new { ok = true, message = msg, redirectUrl = Url.Action("Index", "Import") ?? "/Import" });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncNow(int id, string? ym, CancellationToken ct)
    {
        var res = await plaid.SyncItemAsync(id, currentUser.UserId, ct).ConfigureAwait(false);
        if (res.Success)
        {
            TempData["ImportMsg"] =
                $"{res.InstitutionName}: {res.Added} new transaction(s) added" +
                (res.Updated > 0 ? $", {res.Updated} updated" : "") +
                (res.Removed > 0 ? $", {res.Removed} removed" : "") +
                (res.Skipped > 0 ? $", {res.Skipped} already imported." : ".");
            TempData["ImportSuccess"] = true;
        }
        else
        {
            TempData["ImportMsg"] = $"{res.InstitutionName} sync failed: {res.Error}";
            TempData["ImportSuccess"] = false;
        }

        return RedirectToAction("Index", "Import", new { ym });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncAll(string? ym, CancellationToken ct)
    {
        var results = await plaid.SyncUserItemsAsync(currentUser.UserId, ct).ConfigureAwait(false);
        if (results.Count == 0)
        {
            TempData["ImportMsg"] = "No connected banks ready to sync.";
            TempData["ImportSuccess"] = false;
            return RedirectToAction("Index", "Import", new { ym });
        }

        var added = results.Sum(r => r.Added);
        var skipped = results.Sum(r => r.Skipped);
        var failed = results.Count(r => !r.Success);
        var log = string.Join("\n", results.Select(r => r.Success
            ? $"{r.InstitutionName}: +{r.Added} new, {r.Updated} updated, {r.Skipped} already imported"
            : $"{r.InstitutionName}: FAILED — {r.Error}"));

        TempData["ImportMsg"] = $"Bank sync: {added} new transaction(s) imported, {skipped} already imported" +
                                (failed > 0 ? $" ({failed} failed — see details)." : ".");
        TempData["ImportSuccess"] = failed == 0;
        TempData["ImportLog"] = log;
        return RedirectToAction("Index", "Import", new { ym });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Disconnect(int id, string? ym, CancellationToken ct)
    {
        var (ok, msg) = await plaid.DisconnectItemAsync(id, currentUser.UserId, ct).ConfigureAwait(false);
        TempData["ImportMsg"] = msg;
        TempData["ImportSuccess"] = ok;
        return RedirectToAction("Index", "Import", new { ym });
    }
}
