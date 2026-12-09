using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Controllers;

public sealed record ChatAskRequest(
    string Question,
    IReadOnlyList<ChatTurn>? History,
    string? Correction = null,
    IReadOnlyList<int>? UndoActionIds = null);

public sealed record ChatUndoRequest(int LogId);
public sealed record ChatSaveMemoryRequest(string Note, string? SourceQuestion = null);

[Authorize]
public sealed class ChatController(BudgetDbContext db, CurrentUserService currentUser, ChatService chat, ChatJobs jobs) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Configured = chat.IsConfigured;
        var hids = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var hid = currentUser.HouseholdId;

        ViewBag.Memories = await db.AiMemories.AsNoTracking()
            .Where(m => m.HouseholdId == hid)
            .OrderByDescending(m => m.CreatedUtc)
            .Take(25)
            .ToListAsync(ct).ConfigureAwait(false);

        ViewBag.RecentLogs = await db.AiActionLogs.AsNoTracking()
            .Where(l => hids.Contains(l.UserId))
            .OrderByDescending(l => l.CreatedUtc)
            .Take(25)
            .ToListAsync(ct).ConfigureAwait(false);

        return View();
    }

    /// <summary>Starts answering (or revising a flagged answer) in the background; the page polls <see cref="Result"/>.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Ask([FromBody] ChatAskRequest req, CancellationToken ct)
    {
        if (!currentUser.IsApproved) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Question)) return BadRequest(new { error = "Type a message." });
        var hids = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var id = jobs.Start(
            currentUser.UserId,
            currentUser.DisplayName,
            currentUser.HouseholdId,
            hids,
            req.History ?? [],
            req.Question.Trim(),
            req.Correction,
            req.UndoActionIds);
        return Json(new { id });
    }

    [HttpGet]
    public IActionResult Result(string id)
    {
        var (found, answer) = jobs.Poll(id, currentUser.UserId);
        if (!found) return NotFound();
        return answer is null
            ? Json(new { done = false })
            : Json(new { done = true, answer.Answer, answer.Lookups, answer.Actions });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Undo([FromBody] ChatUndoRequest req, CancellationToken ct)
    {
        if (!currentUser.IsApproved) return Forbid();
        var hids = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var res = await chat.UndoActionAsync(req.LogId, hids, ct).ConfigureAwait(false);
        return res.Ok ? Json(new { ok = true, res.Message }) : BadRequest(new { ok = false, res.Message });
    }

    [HttpGet]
    public async Task<IActionResult> Logs(CancellationToken ct)
    {
        var hids = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var logs = await db.AiActionLogs.AsNoTracking()
            .Where(l => hids.Contains(l.UserId))
            .OrderByDescending(l => l.CreatedUtc)
            .Take(25)
            .Select(l => new { l.Id, l.ActionType, l.Summary, l.IsUndone, createdUtc = l.CreatedUtc.ToString("O") })
            .ToListAsync(ct).ConfigureAwait(false);
        return Json(logs);
    }

    [HttpGet]
    public async Task<IActionResult> Memories(CancellationToken ct)
    {
        var hid = currentUser.HouseholdId;
        var memories = await db.AiMemories.AsNoTracking()
            .Where(m => m.HouseholdId == hid)
            .OrderByDescending(m => m.CreatedUtc)
            .Take(25)
            .Select(m => new { m.Id, m.Note, m.SourceQuestion, createdUtc = m.CreatedUtc.ToString("O") })
            .ToListAsync(ct).ConfigureAwait(false);
        return Json(memories);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveMemory([FromBody] ChatSaveMemoryRequest req, CancellationToken ct)
    {
        if (!currentUser.IsApproved) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Note)) return BadRequest(new { ok = false, error = "Note is required." });

        var note = req.Note.Trim();
        if (note.Length > 1000) note = note[..1000];
        var mem = new AiMemory
        {
            UserId = currentUser.UserId,
            HouseholdId = currentUser.HouseholdId,
            Note = note,
            SourceQuestion = string.IsNullOrWhiteSpace(req.SourceQuestion) ? null : req.SourceQuestion.Trim()[..Math.Min(500, req.SourceQuestion.Trim().Length)],
            CreatedUtc = DateTime.UtcNow
        };
        db.AiMemories.Add(mem);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Json(new { ok = true, id = mem.Id, note = mem.Note });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteMemory(int id, CancellationToken ct)
    {
        if (!currentUser.IsApproved) return Forbid();
        var hid = currentUser.HouseholdId;
        var mem = await db.AiMemories.FirstOrDefaultAsync(m => m.Id == id && m.HouseholdId == hid, ct).ConfigureAwait(false);
        if (mem is not null)
        {
            db.AiMemories.Remove(mem);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return Json(new { ok = true });
    }
}
