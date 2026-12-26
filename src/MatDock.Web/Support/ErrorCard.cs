namespace MatDock.Web.Support;

/// <summary>What the card of an error page says (<c>_ErrorCard</c>): the error as a pill, what happened in one sentence, and the ways on.</summary>
public sealed record ErrorCard(string Pill, string Icon, string Title, string Text, string? RetryUrl = null, string? RequestId = null);
