using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Environments;

/// <summary>Frees disk space on one environment: what is ticked (containers, images, networks, build cache) goes in one run, in the background. Admins only.</summary>
public class CleanupModel : PageModel
{
    private readonly EnvironmentService _environments;
    private readonly OperationRegistry _operations;

    public CleanupModel(EnvironmentService environments, OperationRegistry operations)
    {
        _environments = environments;
        _operations = operations;
    }

    public DockerEnvironment Environment { get; private set; } = null!;

    /// <summary>The run that was started here (<c>?op=</c>).</summary>
    public OperationConsoleModel? Console { get; private set; }

    public async Task<IActionResult> OnGetAsync(long id, string? op)
    {
        if (await _environments.GetAsync(id, HttpContext.RequestAborted) is not { IsEnabled: true } env)
        {
            return NotFound();
        }

        Environment = env;
        if (!string.IsNullOrEmpty(op) && _operations.Get(op) is { } run)
        {
            Console = new OperationConsoleModel(run, run.IsFinished ? "Cleanup" : "Cleaning up…", $"cleanup-{env.Name}");
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(long id, bool containers, bool danglingImages, bool allImages, bool networks, bool buildCache)
    {
        if (await _environments.GetAsync(id, HttpContext.RequestAborted) is not { IsEnabled: true } env)
        {
            return NotFound();
        }

        var cleanup = new SystemCleanup(containers, danglingImages, allImages, networks, buildCache);
        var operation = _operations.Start("system-cleanup", env.Name, $"cleanup:{id}", async ctx =>
        {
            var target = await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(id, ctx.CancellationToken);
            if (target is null)
            {
                return OperationOutcome.Failure("Environment not found.");
            }

            var (ok, lines) = await ctx.Services.GetRequiredService<DockerSystemService>().CleanupAsync(target, cleanup, ctx.CancellationToken);
            foreach (var line in lines)
            {
                ctx.Log(line);
            }

            return ok ? OperationOutcome.Success() : OperationOutcome.Failure("A step failed; see above.");
        });
        return RedirectToPage(new { id, op = operation.Id });
    }
}
