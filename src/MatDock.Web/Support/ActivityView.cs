using System.Text.RegularExpressions;

namespace MatDock.Web.Support;

/// <summary>
/// An entry of the activity log in words ("Deployed stack gitea"). The log keeps the page and its handler ("Stacks / Edit · SaveDeploy"), the call of the API or
/// the tool of an AI client; only the display changes. What is not known here is shown as it was stored.
/// </summary>
public static partial class ActivityView
{
    /// <summary>What a page is about, in the singular.</summary>
    private static readonly Dictionary<string, string> Things = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Apps / Edit"] = "template",
        ["Backups"] = "backup",
        ["Backups / Targets"] = "archive",
        ["Containers"] = "container",
        ["Containers / ContainerDetail"] = "container",
        ["Containers / Create"] = "container",
        ["Containers / Edit"] = "container",
        ["Containers / Scale"] = "service",
        ["Containers / Stack"] = "stack",
        ["Environments / Edit"] = "environment",
        ["GitCredentials / Edit"] = "Git credential",
        ["GitRepos / Edit"] = "Git repository",
        ["Images"] = "image",
        ["Images / Detail"] = "image",
        ["Images / Pull"] = "image",
        ["Networks"] = "network",
        ["Networks / Create"] = "network",
        ["Networks / Detail"] = "network",
        ["Proxy"] = "route",
        ["Schedules"] = "schedule",
        ["Schedules / Edit"] = "schedule",
        ["Settings"] = "backup target",
        ["Settings / ApiKeyEdit"] = "API key",
        ["Settings / ApiKeys"] = "API key",
        ["Settings / BackupTargetEdit"] = "backup target",
        ["Settings / ChannelEdit"] = "channel",
        ["Settings / Proxies / Edit"] = "proxy",
        ["Settings / Registries / Edit"] = "registry",
        ["Settings / TagEdit"] = "tag",
        ["Settings / Tags"] = "tag",
        ["Stacks"] = "stack",
        ["Stacks / Edit"] = "stack",
        ["Stacks / SyncJobs"] = "sync job",
        ["Stacks / SyncJobs / Edit"] = "sync job",
        ["Stacks / Update"] = "stack",
        ["Updates"] = "stack",
        ["Users / Edit"] = "user",
        ["Volumes"] = "volume",
        ["Volumes / Create"] = "volume",
        ["Volumes / Detail"] = "volume",
        ["Volumes / FileEdit"] = "file",
        ["Volumes / Files"] = "file",
    };

    /// <summary>What was done, for every page with a thing. The checks and tests are no longer written; older entries still have them.</summary>
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = "Saved",
        ["Adopt"] = "Took over",
        ["Add"] = "Added",
        ["Backup"] = "Backed up",
        ["BundleBackup"] = "Backed up",
        ["Cancel"] = "Stopped",
        ["Check"] = "Checked",
        ["Copy"] = "Copied",
        ["Create"] = "Created",
        ["Delete"] = "Deleted",
        ["Deploy"] = "Deployed",
        ["Down"] = "Took down",
        ["Kill"] = "Killed",
        ["Lint"] = "Checked",
        ["Move"] = "Moved",
        ["Pause"] = "Paused",
        ["ProjectRestart"] = "Restarted",
        ["ProjectStart"] = "Started",
        ["ProjectStop"] = "Stopped",
        ["Push"] = "Pushed",
        ["Recreate"] = "Recreated",
        ["Remove"] = "Deleted",
        ["Rename"] = "Renamed",
        ["Restart"] = "Restarted",
        ["Revoke"] = "Deleted",
        ["Run"] = "Ran",
        ["RunNow"] = "Ran",
        ["Save"] = "Saved",
        ["SaveDeploy"] = "Deployed",
        ["Scan"] = "Scanned",
        ["Start"] = "Started",
        ["Stop"] = "Stopped",
        ["Tag"] = "Tagged",
        ["Test"] = "Tested",
        ["Unpause"] = "Resumed",
        ["Update"] = "Updated",
        ["UpdateOne"] = "Updated",
        ["UpdateProject"] = "Updated",
        ["Upload"] = "Uploaded",
    };

    /// <summary>What the two lists above do not say well; {0} is the target, and what stands before it without one is a whole sentence.</summary>
    private static readonly Dictionary<string, string> Sentences = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Account / AppLink · Allow"] = "Signed in an app",
        ["Account / AppLink · Deny"] = "Refused to sign in an app",
        ["Account / Profile"] = "Changed the own profile",
        ["Account / Profile · Disconnect"] = "Signed out an app",
        ["Backups · CancelJob"] = "Stopped a backup",
        ["Backups · DeleteBundle"] = "Deleted backup {0}",
        ["Backups · RestoreBundle"] = "Restored backup {0}",
        ["Backups · RunJob"] = "Ran a backup",
        ["Backups / Restore"] = "Restored a backup",
        ["Backups / Targets · Restore"] = "Restored archive {0}",
        ["Containers · Bulk"] = "Changed several containers",
        ["Containers · Prune"] = "Deleted the stopped containers",
        ["Containers / Create"] = "Created container {0}",
        ["Containers / Scale"] = "Scaled {0}",
        ["Containers / Stack · Service"] = "Changed a service of stack {0}",
        ["Containers / Stack · Stack"] = "Changed stack {0}",
        ["Environments / Cleanup"] = "Cleaned up an environment",
        ["Environments / Detail · Alerts"] = "Changed the alert limits of an environment",
        ["Environments / Detail · Cleanup"] = "Cleaned up an environment",
        ["Environments / Edit · ForgetHostKey"] = "Forgot the host key of environment {0}",
        ["Environments / Edit · Toggle"] = "Enabled or disabled environment {0}",
        ["Environments / Migrate"] = "Migrated volumes",
        ["Images · Bulk"] = "Changed several images",
        ["Images · Prune"] = "Deleted the unused images",
        ["Images / Load"] = "Loaded an image from a file",
        ["Images / Pull"] = "Pulled an image",
        ["Networks · Bulk"] = "Changed several networks",
        ["Networks / Connect"] = "Connected a container to a network",
        ["Networks / Create"] = "Created network {0}",
        ["Networks / Detail · Disconnect"] = "Disconnected a container from network {0}",
        ["Networks / Prune"] = "Deleted the unused networks",
        ["Settings · Default"] = "Changed the default backup target",
        ["Settings · LocalDefault"] = "Changed the default backup target",
        ["Settings / ApiKeyEdit"] = "Created API key {0}",
        ["Settings / EmailEdit · Save"] = "Changed the e-mail settings",
        ["Settings / Notifications · Alerts"] = "Changed the notifications",
        ["Settings / Notifications · Save"] = "Changed the notifications",
        ["Settings / SelfBackup · Cancel"] = "Dropped the restore of MatDock",
        ["Settings / SelfBackup · Download"] = "Downloaded a backup of MatDock",
        ["Settings / SelfBackup · Restart"] = "Restarted MatDock",
        ["Settings / SelfBackup · Restore"] = "Prepared a restore of MatDock",
        ["Settings / WebhookEdit · Save"] = "Changed the webhook",
        // The list of the stacks has the actions of their containers as well, stored under the same words: the name says which.
        ["Stacks · Kill"] = "Killed {0}",
        ["Stacks · Pause"] = "Paused {0}",
        ["Stacks · Restart"] = "Restarted {0}",
        ["Stacks · Start"] = "Started {0}",
        ["Stacks · Stop"] = "Stopped {0}",
        ["Stacks · Unpause"] = "Resumed {0}",
        ["Stacks / Copy"] = "Copied a stack",
        ["Stacks / Edit · SyncNow"] = "Synced stack {0}",
        ["Stacks / Edit · Webhook"] = "Changed the webhook of stack {0}",
        ["Stacks / FromContainer"] = "Made a stack from a container",
        ["Stacks / Image"] = "Changed the image of a service of stack {0}",
        ["Stacks / Image · Reset"] = "Went back to the compose file's image in stack {0}",
        ["Stacks / Import · Import"] = "Imported stacks",
        ["Stacks / SyncJobs / Edit · Regenerate"] = "Made a new webhook address for sync job {0}",
        ["Stacks / Update · Pin"] = "Pinned or unpinned a service of stack {0}",
        ["Updates · UpdateAll"] = "Updated all stacks",
        ["Updates · UpgradeDocker"] = "Updated Docker on host {0}",
        ["Updates / Rules"] = "Changed an update rule",
        ["Volumes · Bulk"] = "Changed several volumes",
        ["Volumes / Create"] = "Created volume {0}",
        ["Volumes / Files · NewFile"] = "Created file {0}",
        ["Volumes / Files · NewFolder"] = "Created folder {0}",
        ["Volumes / Prune"] = "Deleted the unused volumes",
    };

    /// <summary>The change in words; <paramref name="action"/> as it was stored when it is not known.</summary>
    public static string Words(string action, string? target)
    {
        var what = Known(action);
        if (what is null)
        {
            return string.IsNullOrEmpty(target) ? action : $"{action} {target}";
        }

        // Without a name the sentence ends before it ("Deleted schedule"); a number is the id of something that had no name in the form.
        var name = string.IsNullOrWhiteSpace(target) ? null
            : target.All(char.IsAsciiDigit) ? "#" + target
            : LongId().IsMatch(target) ? target.Replace("sha256:", string.Empty)[..12] : target;
        return what.Contains("{0}", StringComparison.Ordinal) ? what.Replace("{0}", name ?? string.Empty, StringComparison.Ordinal).TrimEnd()
            : name is null || name[0] == '#' ? what : $"{what}: {name}";
    }

    /// <summary>The sentence of a stored action, or null when it is shown as it is.</summary>
    public static string? Known(string action)
    {
        if (Sentences.TryGetValue(action, out var sentence))
        {
            return sentence;
        }

        var parts = action.Split(" · ", 2);
        return Things.TryGetValue(parts[0], out var thing) && Verbs.TryGetValue(parts.Length > 1 ? parts[1] : string.Empty, out var verb) ? $"{verb} {thing} {{0}}" : null;
    }

    [GeneratedRegex("^(sha256:)?[0-9a-f]{40,}$")]
    private static partial Regex LongId();
}
