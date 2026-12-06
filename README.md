# SimpleDiscordDotNet

A dependency-free Discord bot library for .NET 10. It talks to Discord API v10 (REST and gateway) and uses a source generator to find your commands, so you write a method, add an attribute, and the library does the rest.

- **No dependencies.** The package uses only the .NET base class library.
- **Attribute based.** `[SlashCommand]`, `[ButtonHandler]`, `[OnMemberJoined]` and more. No registration code.
- **Native AOT and trim compatible.** No reflection at start-up.
- **Built for busy bots.** Bucket-aware rate limiting, a cache, sharding, message queues and traffic control.

## Install

```bash
dotnet add package SimpleDiscordDotNet
```

You need the .NET 10 SDK and a bot token from the [Discord Developer Portal](https://discord.com/developers/applications). [Getting Started](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Getting-Started) walks through making the bot and adding it to a server.

## Quick example

```csharp
using SimpleDiscordNet;
using SimpleDiscordNet.Commands;

string token = Environment.GetEnvironmentVariable("DISCORD_TOKEN")
    ?? throw new InvalidOperationException("Set the DISCORD_TOKEN environment variable first.");

await using DiscordBot bot = DiscordBot.NewBuilder()
    .WithToken(token)
    .WithIntents(DiscordIntents.Guilds)
    .WithCommandRegistration(CommandRegistration.PerServer) // new commands show up at once
    .Build();

await bot.StartAsync();
await Task.Delay(Timeout.Infinite);

public sealed class AppCommands
{
    [SlashCommand("hello", "Say hello")]
    public async Task HelloAsync(InteractionContext ctx)
    {
        EmbedBuilder embed = new EmbedBuilder()
            .WithTitle("Hello!")
            .WithDescription("Welcome to SimpleDiscordDotNet")
            .WithColor(DiscordColor.Green);

        await ctx.RespondAsync(embed: embed);
    }

    [SlashCommand("ping", "Check that the bot is awake")]
    public string Ping() => "Pong!";
}
```

Commands are answered for you if they take longer than a moment (they defer automatically), and `[Ephemeral]` makes a reply visible only to the person who ran the command.

## What it can do

Every item links to a wiki page with a simple example, a more realistic one, and the details.

**Start here:** [Installation](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Installation), [Getting Started](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Getting-Started), [Beginners Guide](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Beginners-Guide), [Examples](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Examples), [Feature Examples](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Feature-Examples), [FAQ](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/FAQ)

**Commands and components**
- Slash commands, groups, options and enum choices: [Commands](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Commands)
- Checks, cooldowns and permissions: [Command Checks and Cooldowns](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Command-Checks-and-Cooldowns), [Permissions](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Permissions)
- Where a command works (servers, DMs, user install): [Command Registration](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Command-Registration)
- Buttons, menus and forms: [Components](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Components), [Modals](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Modals), [Interactive Questions](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Interactive-Questions)
- Translations, a generated help command and error handling: [Command Translations](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Command-Translations), [Help Command](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Help-Command), [Command Errors](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Command-Errors)

**Messages and data**
- Embeds, layout messages and text formatting: [Embeds](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Embeds), [Layout Messages](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Layout-Messages), [Text Formatting](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Text-Formatting)
- Servers, channels, members, messages, polls and threads: [Entities](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Entities)
- The cache and what it keeps: [Entity Cache and Preload](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Entity-Cache-and-Preload)
- Lists that update a desktop UI: [Live Collections](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Live-Collections)
- Gateway events as attributes: [Events](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Events)
- Bot status: [Presence](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Presence)

**Moderation**
- Bans, kicks, timeouts and roles: [Moderation](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Moderation), [Voice Moderation](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Voice-Moderation), [Audit Logs](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Audit-Logs)

**Running at scale**
- Sharding in one process or across machines: [Sharding](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Sharding)
- Rate limits, fair sharing between servers and message queues: [Rate Limit Monitoring](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Rate-Limit-Monitoring), [Traffic Control](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Traffic-Control), [Message Queues](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Message-Queues)
- Statistics and warnings: [Statistics](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Statistics)
- Finding servers by name or label: [Server Index](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Server-Index)
- Raw gateway events and a gateway-only mode: [Raw Mode](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Raw-Mode), [Owner Events](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Owner-Events)
- Your own REST calls: [Raw REST Calls](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Raw-REST-Calls)
- Hosting other bots, custom addresses and proxies: [Server Hosting](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Server-Hosting), [Custom Addresses and Proxy](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Custom-Addresses-and-Proxy)
- Speed and Native AOT: [Performance](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Performance-Optimizations)

**Setup and reference**
- Settings, intents and dependency injection: [Configuration](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Configuration), [Bot Options Reference](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Bot-Options-Reference)
- Every public type and member: [API Reference](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/API-Reference)
- Compile errors from the generator: [Generator Errors](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Generator-Errors)

The whole wiki is at https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki.

## Contributing

Issues and pull requests are welcome. Please keep the code dependency-free and in the style of the existing code.

## Community

Join the Discord community for support, discussions and updates: https://discord.gg/2KrUPCgh

## License

Licensed under the Apache License, Version 2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE) for details.

## Version History

### v1.11.0

A large release with many new attribute features, a reworked sharding system, and fixes across the library. It includes behavior changes, so read the full [Changelog 1.11.0](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Changelog-1.11.0) before you update. Release notes for earlier versions are on [Version History](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Version-History).

**Before you update**

- **Re-sync your commands.** The first start after the update sends your command list again. `ulong` parameters are now string options, because Discord's integer options can't hold a snowflake.
- **Running a cluster (distributed sharding)? Update every node together.** Cluster traffic is now signed, and nodes of different versions can't talk to each other. The mode is still experimental.
- **Do you implement `IDiscordBot` or `IDiscordContextOperations` yourself?** They gained members. Cached lookups such as `GetGuildAsync` and `GetMemberAsync` now return `ValueTask`: await each result once, and call `.AsTask()` before `Task.WhenAll`.
- **Some attributes and settings are gone.** `[GuildOnly]` and `[AllowInDMs]` no longer exist: commands are server-only unless you add `[Global(AllowDMs = true)]`. `WithDevelopmentMode` and `WithDevelopmentGuild` are gone: use `WithCommandRegistration(CommandRegistration.PerServer)`. `InteractionContext.ShardId` is gone: use a `[ShardContext]` parameter.

**What is new**

- Checks and cooldowns, enum options, replying by returning a value, data in component IDs, confirmations and pagination, forms as plain classes, and constructor injection for handlers.
- Over 40 event attributes such as `[OnMemberJoined]`, plus owner-only attributes for raw gateway events, shards and statistics warnings.
- Command translation, DM and user-install support, and a generated help command.
- Polls, threads, forum posts, layout messages (Components V2), forwarding, member and message search, bulk bans and application emojis.
- Sharding in one process, or distributed across machines (experimental), with shard information for the bot's owner.
- A raw mode, server hosting for other bots, custom addresses and proxy support, raw REST calls, message queues, traffic control, statistics and a server index.

**Distributed sharding timing.** A new cluster starts its shards one startup wait (50 seconds) after the coordinator starts. If you set `WithMinimumClusterSize` and the workers join more than 15 seconds after the coordinator, the first shards start one startup wait after the workers join. See [Cluster Settings](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Cluster-Settings).

For every breaking change, new feature and fix, see [Changelog 1.11.0](https://github.com/Simple-DotNet/SimpleDiscordDotNet/wiki/Changelog-1.11.0).
