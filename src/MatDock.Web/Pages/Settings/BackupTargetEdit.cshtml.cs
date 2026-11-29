using System.ComponentModel.DataAnnotations;
using MatDock.Core.Backups;
using MatDock.Core.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

public class BackupTargetEditModel : PageModel
{
    private readonly BackupTargetService _targetService;

    public BackupTargetEditModel(BackupTargetService targetService)
    {
        _targetService = targetService;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Input.Id is > 0;
    public string? TestMessage { get; private set; }
    public bool TestOk { get; private set; }

    public class InputModel
    {
        public long? Id { get; set; }

        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(200)]
        public string Name { get; set; } = string.Empty;

        public bool IsDefault { get; set; }

        /// <summary>Smb or Restic; fixed once the target exists (its backups were written that way).</summary>
        public BackupTargetType Type { get; set; } = BackupTargetType.Smb;

        // SMB — required only for Smb (checked by BackupTargetService.ValidateInput)
        [Display(Name = "Host")]
        public string? SmbHost { get; set; }

        [Display(Name = "Share")]
        public string? SmbShare { get; set; }

        [Display(Name = "Subfolder")]
        public string? SmbDirectory { get; set; }

        [Display(Name = "User")]
        public string? SmbUsername { get; set; }

        [Display(Name = "Domain")]
        public string? SmbDomain { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? SmbPassword { get; set; }

        // restic
        [Display(Name = "Repository")]
        public string? ResticRepository { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Repository password")]
        public string? ResticPassword { get; set; }

        [Display(Name = "Access keys")]
        public string? ResticEnv { get; set; }

        [Display(Name = "Folder address")]
        public string? WebDavUrl { get; set; }

        [Display(Name = "User")]
        public string? WebDavUsername { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? WebDavPassword { get; set; }

        [Display(Name = "Host")]
        public string? SftpHost { get; set; }

        [Range(1, 65535, ErrorMessage = "The port must be between 1 and 65535.")]
        [Display(Name = "Port")]
        public int? SftpPort { get; set; }

        [Display(Name = "Folder")]
        public string? SftpDirectory { get; set; }

        [Display(Name = "User")]
        public string? SftpUsername { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? SftpPassword { get; set; }

        [Display(Name = "Private key")]
        public string? SftpPrivateKey { get; set; }

        public bool ResetSftpHostKey { get; set; }

        [Display(Name = "Host")]
        public string? FtpHost { get; set; }

        [Range(1, 65535, ErrorMessage = "The port must be between 1 and 65535.")]
        [Display(Name = "Port")]
        public int? FtpPort { get; set; }

        [Display(Name = "Folder")]
        public string? FtpDirectory { get; set; }

        [Display(Name = "User")]
        public string? FtpUsername { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? FtpPassword { get; set; }

        public FtpEncryption FtpEncryption { get; set; } = FtpEncryption.Explicit;

        public bool ResetFtpCertificate { get; set; }
    }

    /// <summary>The saved host key of an SFTP target (shown, never editable).</summary>
    public string? SftpHostKey { get; private set; }

    /// <summary>The pinned TLS certificate of an FTPS target (shown, never editable).</summary>
    public string? FtpCertificate { get; private set; }

    public async Task<IActionResult> OnGetAsync(long? id)
    {
        if (id is > 0)
        {
            var t = await _targetService.GetAsync(id.Value, HttpContext.RequestAborted);
            if (t is null)
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Id = t.Id,
                Name = t.Name,
                IsDefault = t.IsDefault,
                Type = t.Type is BackupTargetType.Restic or BackupTargetType.WebDav or BackupTargetType.Sftp or BackupTargetType.Ftp ? t.Type : BackupTargetType.Smb,
                SmbHost = t.SmbHost,
                SmbShare = t.SmbShare,
                SmbDirectory = t.SmbDirectory,
                SmbUsername = t.SmbUsername,
                SmbDomain = t.SmbDomain,
                // The repository is not a secret; the password and the keys are never sent back.
                ResticRepository = t.ResticRepository,
                WebDavUrl = t.WebDavUrl,
                WebDavUsername = t.WebDavUsername,
                SftpHost = t.SftpHost,
                SftpPort = t.SftpPort,
                SftpDirectory = t.SftpDirectory,
                SftpUsername = t.SftpUsername,
                FtpHost = t.FtpHost,
                FtpPort = t.FtpPort,
                FtpDirectory = t.FtpDirectory,
                FtpUsername = t.FtpUsername,
                FtpEncryption = t.FtpEncryption ?? FtpEncryption.Explicit,
            };
            SftpHostKey = t.SftpHostKeyFingerprint;
            FtpCertificate = t.FtpCertificateFingerprint;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        if (!await IsValidAsync())
        {
            return Page();
        }

        var input = ToInput();
        if (IsEdit)
        {
            var ok = await _targetService.UpdateAsync(Input.Id!.Value, input, HttpContext.RequestAborted);
            if (!ok)
            {
                return NotFound();
            }
        }
        else
        {
            await _targetService.CreateAsync(input, HttpContext.RequestAborted);
        }

        return RedirectToPage("/Settings/Index", new { tab = "backup" });
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        var (ok, message) = await _targetService.DeleteAsync(id, HttpContext.RequestAborted);
        TempData["StatusMessage"] = message;
        TempData["IsError"] = !ok;
        return RedirectToPage("/Settings/Index", new { tab = "backup" });
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        if (!await IsValidAsync())
        {
            return Page();
        }

        var (ok, message) = await _targetService.TestInputAsync(ToInput(), Input.Id, HttpContext.RequestAborted);
        TestOk = ok;
        TestMessage = message;
        if (IsEdit && await _targetService.GetAsync(Input.Id!.Value, HttpContext.RequestAborted) is { } saved)
        {
            // A first successful test pins the host key or certificate: show it at once.
            SftpHostKey = saved.SftpHostKeyFingerprint;
            FtpCertificate = saved.FtpCertificateFingerprint;
        }

        return Page();
    }

    /// <summary>The attributes first, then what depends on the type (host/share for SMB, repository/password/keys for restic).</summary>
    private async Task<bool> IsValidAsync()
    {
        if (Input.Type is not (BackupTargetType.Smb or BackupTargetType.Restic or BackupTargetType.WebDav or BackupTargetType.Sftp or BackupTargetType.Ftp))
        {
            ModelState.AddModelError(string.Empty, "Choose a target type.");
        }

        if (ModelState.IsValid)
        {
            // An existing target keeps its type and, for restic, may leave the password blank.
            var stored = IsEdit ? await _targetService.GetAsync(Input.Id!.Value, HttpContext.RequestAborted) : null;
            SftpHostKey = stored?.SftpHostKeyFingerprint;
            FtpCertificate = stored?.FtpCertificateFingerprint;
            if (stored is not null && stored.Type != Input.Type)
            {
                ModelState.AddModelError(string.Empty, "The type of a target cannot be changed; create a new target.");
            }
            else if (BackupTargetService.ValidateInput(ToInput(), stored?.EncryptedResticPassword is not null,
                         stored is not null && (stored.EncryptedSftpPassword is not null || stored.EncryptedSftpPrivateKey is not null)) is { } problem)
            {
                ModelState.AddModelError(string.Empty, problem);
            }
        }

        return ModelState.IsValid;
    }

    private BackupTargetInput ToInput() => new()
    {
        Name = Input.Name,
        Type = Input.Type,
        IsDefault = Input.IsDefault,
        SmbHost = Input.SmbHost,
        SmbShare = Input.SmbShare,
        SmbDirectory = Input.SmbDirectory,
        SmbUsername = Input.SmbUsername,
        SmbDomain = Input.SmbDomain,
        SmbPassword = Input.SmbPassword,
        ResticRepository = Input.ResticRepository,
        ResticPassword = Input.ResticPassword,
        ResticEnv = Input.ResticEnv,
        WebDavUrl = Input.WebDavUrl,
        WebDavUsername = Input.WebDavUsername,
        WebDavPassword = Input.WebDavPassword,
        SftpHost = Input.SftpHost,
        SftpPort = Input.SftpPort,
        SftpDirectory = Input.SftpDirectory,
        SftpUsername = Input.SftpUsername,
        SftpPassword = Input.SftpPassword,
        SftpPrivateKey = Input.SftpPrivateKey,
        ResetSftpHostKey = Input.ResetSftpHostKey,
        FtpHost = Input.FtpHost,
        FtpPort = Input.FtpPort,
        FtpDirectory = Input.FtpDirectory,
        FtpUsername = Input.FtpUsername,
        FtpPassword = Input.FtpPassword,
        FtpEncryption = Input.FtpEncryption,
        ResetFtpCertificate = Input.ResetFtpCertificate,
    };
}
