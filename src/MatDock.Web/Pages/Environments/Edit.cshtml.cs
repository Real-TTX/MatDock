using System.ComponentModel.DataAnnotations;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Ssh;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Environments;

public class EditModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;

    public EditModel(EnvironmentService environmentService, IEnvironmentConnectionService connectionService)
    {
        _environmentService = environmentService;
        _connectionService = connectionService;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Input.Id is > 0;

    /// <summary>The saved SSH host key (null = none yet).</summary>
    public string? HostKeyFingerprint { get; private set; }

    /// <summary>Set after "Generate key pair"; shown so the user can install it on the host.</summary>
    public string? GeneratedPublicKey { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public class InputModel
    {
        public long? Id { get; set; }

        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(200)]
        [Display(Name = "Name")]
        public string Name { get; set; } = string.Empty;

        [StringLength(500)]
        [Display(Name = "Description")]
        public string? Description { get; set; }

        [StringLength(500)]
        [Display(Name = "Base URL")]
        public string? BaseUrl { get; set; }

        [Display(Name = "Connection type")]
        public ConnectionType ConnectionType { get; set; } = ConnectionType.Ssh;

        // Host/User are required only for SSH (validated in ValidateConnection). Nullable so the implicit
        // "non-nullable reference type is required" validation doesn't reject an empty field for a local env.
        [StringLength(255)]
        [Display(Name = "Host")]
        public string? Host { get; set; }

        [Range(1, 65535, ErrorMessage = "Port must be between 1 and 65535.")]
        [Display(Name = "Port")]
        public int Port { get; set; } = 22;

        [StringLength(128)]
        [Display(Name = "SSH user")]
        public string? Username { get; set; }

        [Display(Name = "Authentication")]
        public AuthType AuthType { get; set; } = AuthType.Password;

        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? Password { get; set; }

        [Display(Name = "Private SSH key (PEM)")]
        public string? PrivateKeyPem { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Key passphrase")]
        public string? PrivateKeyPassphrase { get; set; }

        public string? TlsCa { get; set; }
        public string? TlsCert { get; set; }
        public string? TlsKey { get; set; }

        // A bridge: the other MatDock (fields of their own, so they never mix with the SSH host and password).
        [StringLength(500)]
        public string? BridgeUrl { get; set; }

        [DataType(DataType.Password)]
        public string? BridgeKey { get; set; }

        [StringLength(200)]
        public string? RemoteEnvironment { get; set; }

        [StringLength(200)]
        public string? CertificateFingerprint { get; set; }

        /// <summary>Off: MatDock does not connect to it, and it is not offered for a choice.</summary>
        public bool Enabled { get; set; } = true;

        // The own alert limits of the host: empty = the limit of the notification settings, 0 = no alert.
        [Range(0, 100, ErrorMessage = "Enter a percentage from 0 to 100.")] public int? AlertCpuPercent { get; set; }
        [Range(0, 100, ErrorMessage = "Enter a percentage from 0 to 100.")] public int? AlertMemPercent { get; set; }
        [Range(0, 100, ErrorMessage = "Enter a percentage from 0 to 100.")] public int? AlertDiskPercent { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(long? id)
    {
        if (id is > 0)
        {
            var entity = await _environmentService.GetAsync(id.Value, HttpContext.RequestAborted);
            if (entity is null)
            {
                return NotFound();
            }

            MapToInput(entity);
            HostKeyFingerprint = entity.HostKeyFingerprint;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostForgetHostKeyAsync(long id)
    {
        var ok = await _environmentService.ForgetHostKeyAsync(id, HttpContext.RequestAborted);
        StatusMessage = ok ? "Host key forgotten. The next connection saves the key the server shows." : "Environment not found.";
        IsError = !ok;
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        var deleted = await _environmentService.DeleteAsync(id, HttpContext.RequestAborted);
        StatusMessage = deleted ? "Environment deleted." : "Environment not found.";
        IsError = !deleted;
        return RedirectToPage("/Environments/Index");
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        ValidateConnection();
        await ValidateSecretsForSaveAsync();
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var input = ToServiceInput();
        if (IsEdit)
        {
            var updated = await _environmentService.UpdateAsync(Input.Id!.Value, input, HttpContext.RequestAborted);
            if (!updated)
            {
                return NotFound();
            }

            StatusMessage = "Environment saved.";
        }
        else
        {
            var created = await _environmentService.CreateAsync(input, HttpContext.RequestAborted);
            Input.Id = created.Id;
            StatusMessage = "Environment created.";
        }

        var saved = Input.Id!.Value;
        await _environmentService.SetAlertLimitsAsync(saved, Input.AlertCpuPercent, Input.AlertMemPercent, Input.AlertDiskPercent, HttpContext.RequestAborted);
        await _environmentService.SetEnabledAsync(saved, Input.Enabled, HttpContext.RequestAborted);
        IsError = false;
        // Test right away: the list shows whether it is reachable and later commands know how Docker is reached there. MatDock does not connect to a disabled one.
        if (Input.Enabled && await _environmentService.TestAndPersistAsync(saved, HttpContext.RequestAborted) is { Success: false } test)
        {
            StatusMessage += " The connection test failed: " + test.Message;
            IsError = true;
        }

        return RedirectToPage("/Environments/Index");
    }

    public IActionResult OnPostGenerateKey()
    {
        var comment = string.IsNullOrWhiteSpace(Input.Host) ? "matdock" : $"matdock@{Input.Host.Trim()}";
        var keyPair = SshKeygen.Generate(comment);

        Input.AuthType = AuthType.PrivateKey;
        Input.PrivateKeyPem = keyPair.PrivateKeyPem;
        Input.Password = null;
        GeneratedPublicKey = keyPair.PublicKeyOpenSsh;

        // Re-render the form with the freshly generated values (drop the posted-back ModelState).
        ModelState.Clear();
        return Page();
    }

    /// <summary>Tries the fields as they are in the form. The answer is only words: what was typed (a password, a key) stays in the page and never comes back in HTML.</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        // Only the connection fields matter for a test.
        foreach (var field in new[] { nameof(Input.Name), nameof(Input.Description), nameof(Input.BaseUrl), nameof(Input.AlertCpuPercent), nameof(Input.AlertMemPercent), nameof(Input.AlertDiskPercent) })
        {
            ModelState.Remove($"Input.{field}");
        }

        ValidateConnection();
        if (!ModelState.IsValid)
        {
            return Answer(false, string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        }

        try
        {
            var settings = await _environmentService.BuildTestSettingsAsync(ToServiceInput(), Input.Id, HttpContext.RequestAborted);
            var result = await _connectionService.TestConnectionAsync(settings, HttpContext.RequestAborted);
            if (result.Success && Input.Id is > 0 && settings.HostKeyFingerprint is null
                && await _environmentService.GetAsync(Input.Id.Value, HttpContext.RequestAborted) is { } saved
                && EnvironmentService.SameEndpoint(saved, ToServiceInput()))
            {
                // The first successful connection to the saved host: its key is the one to expect from now on.
                await _environmentService.RememberHostKeyAsync(saved.Id, result.HostKeyFingerprint, HttpContext.RequestAborted);
            }

            return Answer(result.Success, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Answer(false, $"Credentials could not be read: {ex.Message}");
        }

        static JsonResult Answer(bool ok, string message) => new(new { ok, message });
    }

    private EnvironmentInput ToServiceInput()
    {
        var bridge = Input.ConnectionType == ConnectionType.Bridge;
        return new()
        {
            Name = Input.Name,
            Description = Input.Description,
            BaseUrl = Input.BaseUrl,
            ConnectionType = Input.ConnectionType,
            Host = (bridge ? Input.BridgeUrl : Input.Host) ?? string.Empty,
            Port = Input.Port,
            Username = Input.Username ?? string.Empty,
            AuthType = Input.AuthType,
            Password = bridge ? Input.BridgeKey : Input.Password,
            PrivateKeyPem = Input.PrivateKeyPem,
            PrivateKeyPassphrase = Input.PrivateKeyPassphrase,
            TlsCa = Input.TlsCa,
            TlsCert = Input.TlsCert,
            TlsKey = Input.TlsKey,
            RemoteEnvironment = Input.RemoteEnvironment,
            CertificateFingerprint = Input.CertificateFingerprint,
        };
    }

    private void MapToInput(DockerEnvironment entity)
    {
        Input = new InputModel
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            BaseUrl = entity.BaseUrl,
            ConnectionType = entity.ConnectionType,
            Host = entity.Host,
            Port = entity.Port,
            Username = entity.Username,
            AuthType = entity.AuthType,
            // Certificates are public; the keys and passwords are never sent back to the browser.
            TlsCa = entity.TlsCa,
            TlsCert = entity.TlsCert,
            Enabled = entity.IsEnabled,
            AlertCpuPercent = entity.AlertCpuPercent,
            AlertMemPercent = entity.AlertMemPercent,
            AlertDiskPercent = entity.AlertDiskPercent,
        };
        if (entity.ConnectionType == ConnectionType.Bridge)
        {
            Input.Host = null;
            Input.BridgeUrl = entity.Host;
            Input.RemoteEnvironment = entity.RemoteEnvironment;
            Input.CertificateFingerprint = entity.HostKeyFingerprint;
        }
    }

    /// <summary>SSH environments need a host and user, Docker API ones a host and a complete set of certificates (or none); local ones talk to the mounted socket.</summary>
    private void ValidateConnection()
    {
        if (Input.ConnectionType == ConnectionType.Bridge)
        {
            if (MatDock.Core.Execution.BridgeProtocol.Problem(Input.BridgeUrl) is { } problem)
            {
                ModelState.AddModelError("Input.BridgeUrl", problem);
            }

            if (string.IsNullOrWhiteSpace(Input.RemoteEnvironment))
            {
                ModelState.AddModelError("Input.RemoteEnvironment", "Name the environment on the other MatDock.");
            }

            return;
        }

        if (Input.ConnectionType == ConnectionType.Tcp)
        {
            if (string.IsNullOrWhiteSpace(Input.Host) || !System.Text.RegularExpressions.Regex.IsMatch(Input.Host.Trim(), @"^[A-Za-z0-9.:\[\]-]+$"))
            {
                ModelState.AddModelError("Input.Host", "Please enter the host (a name or an address).");
            }

            if (string.IsNullOrWhiteSpace(Input.TlsCa) != string.IsNullOrWhiteSpace(Input.TlsCert))
            {
                ModelState.AddModelError("Input.TlsCert", "TLS needs the CA and the client certificate (and the key).");
            }

            return;
        }

        if (Input.ConnectionType != ConnectionType.Ssh)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Input.Host))
        {
            ModelState.AddModelError("Input.Host", "Please enter the host.");
        }
        if (string.IsNullOrWhiteSpace(Input.Username))
        {
            ModelState.AddModelError("Input.Username", "Please enter the SSH user.");
        }
    }

    private async Task ValidateSecretsForSaveAsync()
    {
        if (Input.ConnectionType == ConnectionType.Bridge)
        {
            // A blank key keeps the stored one, but only for the address it was saved for.
            if (string.IsNullOrWhiteSpace(Input.BridgeKey)
                && !(IsEdit && await _environmentService.GetAsync(Input.Id!.Value, HttpContext.RequestAborted) is { } saved
                     && EnvironmentService.SameBridge(saved, ToServiceInput()) && saved.EncryptedPassword is not null))
            {
                ModelState.AddModelError("Input.BridgeKey", "Please enter the bridge key.");
            }

            return;
        }

        if (Input.ConnectionType != ConnectionType.Ssh)
        {
            return; // local needs no secrets, the TLS key is checked with the certificates
        }

        if (IsEdit)
        {
            // A blank secret keeps the stored one, but only for the host it was saved for.
            var stored = await _environmentService.GetAsync(Input.Id!.Value, HttpContext.RequestAborted);
            if (stored is null || EnvironmentService.SameEndpoint(stored, ToServiceInput()))
            {
                return;
            }
        }

        if (Input.AuthType == AuthType.Password && string.IsNullOrEmpty(Input.Password))
        {
            ModelState.AddModelError("Input.Password", "Please enter a password.");
        }
        else if (Input.AuthType == AuthType.PrivateKey && string.IsNullOrWhiteSpace(Input.PrivateKeyPem))
        {
            ModelState.AddModelError("Input.PrivateKeyPem", "Please enter the private key.");
        }
    }
}
