namespace MatDock.Web.Support;

/// <summary>A host a list could not read, and why (the partial <c>_HostErrors</c>).</summary>
public sealed record HostError(long EnvId, string Environment, string Message)
{
    /// <summary>Without Docker's own words behind it (<c>DockerErrorMessages</c>): the page of the environment has them.</summary>
    public string Short => Shorten(Message);

    public static string Shorten(string message) => message.Split(" Details: ")[0];
}
