using System.Text;

namespace SimpleDiscordNet.Entities;

/// <summary>
/// A webhook. <see cref="Token"/> and <see cref="Url"/> let anyone who holds them post to the webhook, so
/// <see cref="object.ToString"/> (and so a log line or a debugger view built from it) leaves both out.
/// </summary>
public sealed record DiscordWebhook
{
    public required string Id { get; init; }
    public int? Type { get; init; }
    public string? Guild_Id { get; init; }
    public required string Channel_Id { get; init; }
    public DiscordUser? User { get; init; }
    public string? Name { get; init; }
    public string? Avatar { get; init; }
    public string? Token { get; init; }
    public string? Application_Id { get; init; }
    public string? Url { get; init; }

    // The text a record's ToString is made of; the generated one would print the token and the URL
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Id = ").Append(Id)
            .Append(", Type = ").Append(Type)
            .Append(", Guild_Id = ").Append(Guild_Id)
            .Append(", Channel_Id = ").Append(Channel_Id)
            .Append(", User = ").Append(User)
            .Append(", Name = ").Append(Name)
            .Append(", Avatar = ").Append(Avatar)
            .Append(", Application_Id = ").Append(Application_Id);
        return true;
    }
}
