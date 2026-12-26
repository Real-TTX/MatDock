using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;

namespace MatDock.Web.Pages.Images;

/// <summary>Pulls an image onto an environment (admins only); the list shows the download as it goes.</summary>
public class PullModel : PageModel
{
    private readonly EnvironmentService _environments;
    private readonly OperationRegistry _operations;

    public PullModel(EnvironmentService environments, OperationRegistry operations)
    {
        _environments = environments;
        _operations = operations;
    }

    [BindProperty] public long? EnvironmentId { get; set; }
    [BindProperty] public string? Reference { get; set; }

    public List<DockerEnvironment> Environments { get; private set; } = new();

    public async Task OnGetAsync()
    {
        Environments = await _environments.GetEnabledAsync(HttpContext.RequestAborted);
        EnvironmentId = EnvSelection.Current(HttpContext) is { } chosen && Environments.Any(e => e.Id == chosen) ? chosen
            : Environments.Count == 1 ? Environments[0].Id : null;
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Environments = await _environments.GetEnabledAsync(HttpContext.RequestAborted);
        var env = Environments.FirstOrDefault(e => e.Id == EnvironmentId);
        if (env is null)
        {
            ModelState.AddModelError(nameof(EnvironmentId), "Choose an environment.");
        }

        var reference = (Reference ?? string.Empty).Trim();
        if (!MatDock.Core.Images.ImageCommands.IsValidImageRef(reference))
        {
            ModelState.AddModelError(nameof(Reference), "Enter an image like nginx:1.27.");
        }

        if (env is null || !ModelState.IsValid)
        {
            return Page();
        }

        // In the background: a pull of gigabytes does not hang on the request.
        var settings = _environments.BuildSettings(env);
        var label = $"{reference} → {env.Name}";
        var operation = _operations.Start("image-pull", label, $"image-pull:{env.Id}:{reference}", async ctx =>
        {
            ctx.Operation.Steps.Add("pull", label);
            ctx.Operation.Steps.Set("pull", StepState.Running);
            var connection = ctx.Services.GetRequiredService<IEnvironmentConnectionService>();
            bool ok;
            string message;
            using (MatDock.Core.Execution.CommandOutput.Redirect(ctx.Operation.Append))
            {
                (ok, message) = await connection.PullImageAsync(settings, reference, ctx.CancellationToken);
            }

            ctx.Operation.Steps.Set("pull", ok ? StepState.Done : StepState.Failed, ok ? null : message);
            ctx.Services.GetRequiredService<IMemoryCache>().Remove($"images:{env.Id}");
            return ok ? OperationOutcome.Success() : OperationOutcome.Failure(message);
        });
        var list = EnvSelection.List(HttpContext, "/Images", env.Id);
        return Redirect(list + (list.Contains('?') ? '&' : '?') + "op=" + operation.Id);
    }
}
