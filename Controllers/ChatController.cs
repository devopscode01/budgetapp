using BudgetApp.Data;
using BudgetApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BudgetApp.Controllers;

public sealed record ChatAskRequest(string Question, IReadOnlyList<ChatTurn>? History);

[Authorize]
public sealed class ChatController(BudgetDbContext db, CurrentUserService currentUser, ChatService chat, ChatJobs jobs) : Controller
{
    [HttpGet]
    public IActionResult Index()
    {
        ViewBag.Configured = chat.IsConfigured;
        return View();
    }

    /// <summary>Starts answering in the background; the page polls <see cref="Result"/>.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Ask([FromBody] ChatAskRequest req, CancellationToken ct)
    {
        if (!currentUser.IsApproved) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Question)) return BadRequest(new { error = "Type a question." });
        var hids = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var id = jobs.Start(currentUser.UserId, currentUser.DisplayName, hids, req.History ?? [], req.Question.Trim());
        return Json(new { id });
    }

    [HttpGet]
    public IActionResult Result(string id)
    {
        var (found, answer) = jobs.Poll(id, currentUser.UserId);
        if (!found) return NotFound();
        return answer is null ? Json(new { done = false }) : Json(new { done = true, answer.Answer, answer.Lookups });
    }
}
