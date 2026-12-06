using System.Net;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A class's [ServerList] with its own message, and a command in it with a list and no message of its own.</summary>
[ServerList("stage8-b", Message = "Only in b")]
public static class Stage8ListClass
{
    [SlashCommand("stage8-own-list", "Has its own list, so the class's message isn't its")]
    [ServerList("stage8-a")]
    public static void Own() { }

    [SlashCommand("stage8-class-list", "Has no list, so the class's list and message count")]
    public static void FromClass() { }

    [SlashCommand("stage8-own-message", "Has its own list and message")]
    [ServerList("stage8-a", Message = "Only in a")]
    public static void OwnMessage() { }
}

/// <summary>The same through a base class.</summary>
[ServerList("stage8-base", Message = "Only in the base")]
public abstract class Stage8ListBase;

public sealed class Stage8ListDerived : Stage8ListBase
{
    [SlashCommand("stage8-base-own-list", "Has its own list, so the base class's message isn't its")]
    [ServerList("stage8-a")]
    public static void Own() { }

    [SlashCommand("stage8-base-class-list", "Has no list, so the base class's list and message count")]
    public static void FromBase() { }
}

/// <summary>A provider that registers nothing, for the test of the registry's event.</summary>
internal sealed class Stage8Provider : IGeneratedManifestProvider
{
    public IGeneratedManifest CreateManifest() => throw new InvalidOperationException("Not used: a stand-in provider");
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage8CommandsFixTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage8CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    private static InteractionCreateEvent Event(string name = "x") => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = 55, Username = "sam" },
        Data = new ApplicationCommandData { Name = name, Type = 1 }
    };

    private static string Route((HttpMethod Method, string Path, string? Body) request) => $"{request.Method} {request.Path}";

    private static int Callbacks(Stage3Rest rest) => rest.Handler.Sent.Count(static r => r.Path.EndsWith("/callback", StringComparison.Ordinal));

    // ----- E-1: a slash rule is found by the name Discord sends -----

    [Fact]
    public void A_slash_rule_registered_with_capitals_or_spaces_applies_to_the_command_Discord_sends()
    {
        CommandPermissionService rules = new(new NativeLogger(LogLevel.Critical));
        using RestFixture rest = new();
        InteractionContext ctx = new(rest.Rest, Event("ban"));

        rules.RegisterGuildRule("3", "Ban ", _ => false);

        Assert.False(rules.CheckPermission("3", "ban", ctx));
        // Another case or spaces in the check find it as well
        Assert.False(rules.CheckPermission("3", " BAN", ctx));

        // The rule is cleared by any spelling too, and the command is open again
        rules.ClearGuildRule("3", "bAn");
        Assert.True(rules.CheckPermission("3", "ban", ctx));
    }

    [Fact]
    public void Two_spellings_of_one_slash_command_share_their_rules_and_a_menu_command_keeps_its_name_as_given()
    {
        CommandPermissionService rules = new(new NativeLogger(LogLevel.Critical));
        using RestFixture rest = new();
        InteractionContext ctx = new(rest.Rest, Event("ban"));
        int calls = 0;

        rules.RegisterGuildRule("3", "Ban", _ => { calls++; return true; });
        rules.RegisterGuildRule("3", "ban", _ => { calls++; return true; });
        Assert.True(rules.CheckPermission("3", "ban", ctx));
        Assert.Equal(2, calls);

        // A menu command's name is sent as registered, with its case, so only that spelling matches
        rules.RegisterGuildRule("3", MenuCommandType.User, "Report User", _ => false);
        Assert.False(rules.CheckPermission("3", MenuCommandType.User, "Report User", ctx));
        Assert.True(rules.CheckPermission("3", MenuCommandType.User, "report user", ctx));
        // and it doesn't touch the slash command of the lowercase name
        Assert.True(rules.CheckPermission("3", "report user", ctx));
    }

    // ----- E-2: the error text names an attribute that exists -----

    [Fact]
    public async Task Opening_a_modal_after_the_interaction_was_deferred_says_to_use_NoDefer()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Event());
        await ctx.DeferAsync(ct: Ct);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => { _ = ctx.OpenModalAsync("m", "Title", Ct); });

        Assert.Contains("[NoDefer]", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("[Defer]", error.Message, StringComparison.Ordinal);
    }

    // ----- E-3: the class's message goes with the class's list only -----

    private static async Task<string?> RefusalAsync(string command)
    {
        // No server lists are loaded in the context, so the list check refuses and shows its message
        using RestFixture rest = new();
        CommandHandler handler = Manifest.Ungrouped[command];
        return await handler.Checks![0](new InteractionContext(rest.Rest, Event()), Ct);
    }

    [Fact]
    public async Task A_command_with_its_own_server_list_does_not_show_the_classs_message()
    {
        Assert.Equal("❌ This isn't available in this server.", await RefusalAsync("stage8-own-list"));
        Assert.Equal("❌ This isn't available in this server.", await RefusalAsync("stage8-base-own-list"));
    }

    [Fact]
    public async Task A_command_that_uses_its_classs_or_base_classs_list_shows_that_message_and_its_own_message_wins()
    {
        Assert.Equal("Only in b", await RefusalAsync("stage8-class-list"));
        Assert.Equal("Only in the base", await RefusalAsync("stage8-base-class-list"));
        Assert.Equal("Only in a", await RefusalAsync("stage8-own-message"));
    }

    // ----- E-4: a bot that fails to take a provider doesn't stop the others -----

    [Fact]
    public void A_subscriber_of_ProviderAdded_that_throws_neither_stops_the_others_nor_fails_Register()
    {
        Stage8Provider provider = new();
        int later = 0;
        Action<IGeneratedManifestProvider> failing = static _ => throw new InvalidOperationException("this bot can't take it");
        Action<IGeneratedManifestProvider> counting = _ => later++;
        GeneratedRegistry.ProviderAdded += failing;
        GeneratedRegistry.ProviderAdded += counting;
        try
        {
            GeneratedRegistry.Register(provider);
        }
        finally
        {
            GeneratedRegistry.ProviderAdded -= failing;
            GeneratedRegistry.ProviderAdded -= counting;
            GeneratedRegistry.Unregister(provider);
        }

        Assert.Equal(1, later);
    }

    // ----- E-5: a first answer Discord took is kept whatever the caller's token does afterwards -----

    [Fact]
    public async Task A_message_answer_whose_token_is_cancelled_after_Discord_took_it_still_counts_as_the_answer()
    {
        using Stage3Rest rest = new();
        using CancellationTokenSource cts = new();
        rest.Handler.Respond = (_, _) =>
        {
            cts.Cancel(); // the caller gives up while Discord takes the answer
            return Task.FromResult(Stage3Http.Ok("{}"));
        };
        InteractionContext ctx = new(rest.Rest, Event());

        await ctx.RespondAsync("first", ct: cts.Token);
        // A second answer is not a second callback, which Discord refuses
        await ctx.RespondAsync("second", ct: Ct);

        Assert.Equal(1, Callbacks(rest));
        Assert.Single(rest.Handler.Sent);
    }

    [Fact]
    public async Task A_component_update_whose_token_is_cancelled_after_Discord_took_it_still_counts_as_the_answer()
    {
        using Stage3Rest rest = new();
        using CancellationTokenSource cts = new();
        rest.Handler.Respond = (_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(Stage3Http.Ok("{}"));
        };
        InteractionContext ctx = new(rest.Rest, Event());

        await ctx.UpdateMessageAsync("first", ct: cts.Token);
        await ctx.UpdateMessageAsync("second", ct: Ct);

        Assert.Equal(1, Callbacks(rest));
        Assert.Single(rest.Handler.Sent);
    }

    [Fact]
    public async Task A_modal_whose_token_is_cancelled_after_Discord_took_it_still_counts_as_the_answer()
    {
        using Stage3Rest rest = new();
        using CancellationTokenSource cts = new();
        rest.Handler.Respond = (_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(Stage3Http.Ok("{}"));
        };
        InteractionContext ctx = new(rest.Rest, Event());

        await ctx.OpenModalAsync("m", "Title", cts.Token);

        // The interaction is answered: a second modal is refused here, not sent as a second callback
        Assert.Throws<InvalidOperationException>(() => { _ = ctx.OpenModalAsync("m2", "Title", Ct); });
        Assert.Single(rest.Handler.Sent);
    }

    [Fact]
    public async Task A_message_answer_with_a_token_already_cancelled_is_not_sent_and_leaves_the_interaction_open()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Event());
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.RespondAsync("first", ct: cancelled.Token));
        Assert.Empty(rest.Handler.Sent);

        await ctx.RespondAsync("again", ct: Ct);
        Assert.Equal(["POST /api/v10/interactions/1/t/callback"], rest.Handler.Sent.Select(Route));
    }
}
