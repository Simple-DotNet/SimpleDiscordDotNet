using SimpleDiscordNet.Entities;

namespace SimpleDiscordNet.Models.Requests;

internal sealed class ChannelPinsResponse
{
    public ChannelPinEntry[] items { get; set; } = [];
    public bool has_more { get; set; }
}

internal sealed class ChannelPinEntry
{
    // Nullable, as the REST code reads them: a reply may hold null or leave them out
    public string? pinned_at { get; set; }
    public DiscordMessage? message { get; set; }
}
