using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Comms;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Shared operator notes (camelCase JSON) backing the comms panel's Notes
/// channel. Author identity comes from the bearer token (the auth middleware
/// has already validated it); edits and deletes are limited to the author or
/// an administrator.
/// </summary>
public static class NotesEndpoints
{
    public static void MapNotesEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // Oldest first so the panel reads top-down like a log.
        api.MapGet("/notes", async (IAdminStore<Note> store, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(ct)).OrderBy(n => n.CreatedAt)));

        api.MapPost("/notes", async (
            NoteRequest req, HttpContext ctx, IAdminStore<Note> store,
            IAdminStore<AuthToken> tokens, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text))
            {
                return Results.BadRequest(new { error = "text is required" });
            }

            var note = new Note
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Text = req.Text.Trim(),
                Author = (await Caller(ctx, tokens, ct))?.Username ?? "operator",
                CreatedAt = clock.UtcNow,
            };
            await store.AddAsync(note, ct);
            return Results.Created($"/api/notes/{note.Id}", note);
        });

        api.MapPut("/notes/{id}", async (
            string id, NoteRequest req, HttpContext ctx, IAdminStore<Note> store,
            IAdminStore<AuthToken> tokens, ISystemClock clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text))
            {
                return Results.BadRequest(new { error = "text is required" });
            }

            var note = await store.GetAsync(id, ct);
            if (note is null)
            {
                return Results.NotFound();
            }

            if (!await CanManage(note, ctx, tokens, ct))
            {
                return Results.Json(new { error = "only the author or an administrator can edit a note" }, statusCode: 403);
            }

            note.Text = req.Text.Trim();
            note.UpdatedAt = clock.UtcNow;
            await store.UpdateAsync(note, ct);
            return Results.Ok(note);
        });

        api.MapDelete("/notes/{id}", async (
            string id, HttpContext ctx, IAdminStore<Note> store,
            IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            var note = await store.GetAsync(id, ct);
            if (note is null)
            {
                return Results.NotFound();
            }

            if (!await CanManage(note, ctx, tokens, ct))
            {
                return Results.Json(new { error = "only the author or an administrator can delete a note" }, statusCode: 403);
            }

            await store.DeleteAsync(id, ct);
            return Results.NoContent();
        });
    }

    private static async Task<AuthToken?> Caller(HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct)
    {
        var bearer = AuthMiddleware.ExtractBearer(ctx);
        return bearer is null ? null : await tokens.GetAsync(bearer, ct);
    }

    private static async Task<bool> CanManage(Note note, HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct)
    {
        var token = await Caller(ctx, tokens, ct);
        if (token is null)
        {
            return false;
        }

        return string.Equals(token.Role, "administrator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token.Username, note.Author, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record NoteRequest(string Text);
