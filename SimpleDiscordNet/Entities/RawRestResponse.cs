namespace SimpleDiscordNet.Entities;

/// <summary>
/// The reply to a raw REST call: the status code and the body as Discord sent it. Error statuses are
/// returned, not thrown, so a proxy can pass them on. 429s are waited out and retried before this is returned.
/// </summary>
public sealed record RawRestResponse
{
    public required int StatusCode { get; init; }

    /// <summary>The body bytes, usually UTF-8 JSON. Empty for 204 No Content.</summary>
    public required byte[] Body { get; init; }

    /// <summary>The body's media type, for example application/json, or null when there is none.</summary>
    public string? ContentType { get; init; }
}
