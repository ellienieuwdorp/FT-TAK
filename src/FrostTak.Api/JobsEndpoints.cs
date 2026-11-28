using FrostTak.Api.HostedServices;
using FrostTak.Application.Admin;
using FrostTak.Domain.Jobs;

namespace FrostTak.Api;

/// <summary>
/// Scheduled maintenance jobs (camelCase JSON): list, reschedule/toggle, and
/// run-now. Jobs are code-defined kinds seeded at boot — admins plan them, the
/// <see cref="JobSchedulerService"/> executes them.
/// </summary>
public static class JobsEndpoints
{
    public static void MapJobsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/jobs", async (IAdminStore<ScheduledJob> store, JobRegistry registry, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(ct))
                .OrderBy(j => j.Name)
                .Select(j => new
                {
                    j.Id,
                    j.Name,
                    j.Kind,
                    j.Description,
                    j.Enabled,
                    j.IntervalMinutes,
                    j.ParamDays,
                    j.LastRunAt,
                    j.LastResult,
                    j.LastDurationMs,
                    runnable = registry.Knows(j.Kind),
                    nextRunAt = j.Enabled
                        ? (j.LastRunAt?.AddMinutes(Math.Max(1, j.IntervalMinutes)))
                        : null,
                })));

        api.MapPut("/jobs/{id}", async (
            string id, UpdateJobRequest req, IAdminStore<ScheduledJob> store, CancellationToken ct) =>
        {
            var job = await store.GetAsync(id, ct);
            if (job is null)
            {
                return Results.NotFound();
            }

            if (req.Enabled is not null)
            {
                job.Enabled = req.Enabled.Value;
            }

            if (req.IntervalMinutes is > 0)
            {
                job.IntervalMinutes = req.IntervalMinutes.Value;
            }

            if (req.ParamDays is > 0)
            {
                job.ParamDays = req.ParamDays.Value;
            }

            await store.UpdateAsync(job, ct);
            return Results.Ok(job);
        });

        api.MapPost("/jobs/{id}/run", async (
            string id, IAdminStore<ScheduledJob> store, JobRegistry registry, CancellationToken ct) =>
        {
            var job = await store.GetAsync(id, ct);
            if (job is null)
            {
                return Results.NotFound();
            }

            if (!registry.Knows(job.Kind))
            {
                return Results.BadRequest(new { error = $"no runner for kind '{job.Kind}'" });
            }

            var result = await registry.RunAndRecordAsync(job, store, ct);
            return Results.Ok(new { job.Id, result, durationMs = job.LastDurationMs });
        });
    }
}

internal sealed record UpdateJobRequest(bool? Enabled, int? IntervalMinutes, int? ParamDays);
