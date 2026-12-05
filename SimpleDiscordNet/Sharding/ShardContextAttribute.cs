namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Fills a <see cref="ShardInfo"/>? parameter of an interaction handler (slash command, menu command, button,
/// select menu, modal or autocomplete) with what the bot's owner shares about the receiving shard for this server.
/// It isn't sent to Discord as an option. Nothing is shared by default, so the parameter is null, and handler code
/// (plugins included) doesn't learn that the bot is sharded. The owner shares with bot.ShareShardData; fields
/// not shared are null. The parameter must be nullable.
/// Example:
/// <code>
/// [SlashCommand("shard", "Get shard info")]
/// public async Task ShardAsync(InteractionContext ctx, [ShardContext] ShardInfo? shard)
/// {
///     await ctx.RespondAsync(shard?.Latency is int ms ? $"Latency here: {ms} ms" : "No shard data is shared here.");
/// }
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class ShardContextAttribute : Attribute
{
}
