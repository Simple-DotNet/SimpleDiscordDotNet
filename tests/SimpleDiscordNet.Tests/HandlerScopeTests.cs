using System.Collections.Concurrent;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Where handler class instances live: in each bot, released when it is disposed.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class HandlerScopeTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private static InteractionCreateEvent Interaction() => new() { Id = "1", Token = "t", ApplicationId = "2", Type = InteractionType.MessageComponent };

    [Fact]
    public void Disposing_a_bot_releases_its_instances_and_keeps_none_made_afterwards()
    {
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        HandlerInstances<PerBotGreeting> instances = new(_ => new PerBotGreeting("kept"));

        PerBotGreeting first = instances.For(bot);
        Assert.Same(first, instances.For(bot));
        Assert.Equal(1, bot.HandlerScope.Count);

        bot.Dispose();

        Assert.Equal(0, bot.HandlerScope.Count);
        Assert.NotSame(instances.For(bot), instances.For(bot));
        Assert.Equal(0, bot.HandlerScope.Count);
    }

    [Fact]
    public void The_context_the_bot_and_the_events_sender_reach_the_same_instance()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        HandlerInstances<PerBotGreeting> instances = new(_ => new PerBotGreeting("same"));

        PerBotGreeting viaBot = instances.For(bot);

        Assert.Same(viaBot, instances.For(new InteractionContext(_rest.Rest, bot.WithShardLookup(Interaction()))));
        Assert.Same(viaBot, instances.ForEvent(bot));
    }

    [Fact]
    public void Calls_without_a_bot_share_an_instance_built_without_services()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        List<HandlerServices> built = [];
        HandlerInstances<PerBotServices> instances = new(services =>
        {
            built.Add(services);
            return new PerBotServices(new PerBotGreeting("unbound"));
        });

        PerBotServices unbound = instances.ForEvent(null);

        Assert.Same(unbound, instances.ForEvent("not a bot"));
        Assert.Same(unbound, instances.For(new InteractionContext(_rest.Rest, Interaction())));
        Assert.NotSame(unbound, instances.For(bot));
        Assert.Equal(2, built.Count);
        Assert.Throws<InvalidOperationException>(() => built[0].Get<IDiscordBot>());
        Assert.Same(bot, built[1].Get<IDiscordBot>());
    }

    [Fact]
    public void A_creation_that_fails_is_tried_again()
    {
        HandlerScope scope = new(new HandlerServices(null, null));
        int attempts = 0;

        Assert.Throws<InvalidOperationException>(() => scope.Get<PerBotGreeting>(_ =>
        {
            attempts++;
            throw new InvalidOperationException("not yet");
        }));
        PerBotGreeting made = scope.Get(_ =>
        {
            attempts++;
            return new PerBotGreeting("second try");
        });

        Assert.Same(made, scope.Get<PerBotGreeting>(_ => throw new InvalidOperationException("not called again")));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void Forgetting_an_assembly_drops_only_its_classes_instances()
    {
        HandlerScope scope = new(new HandlerServices(null, null));
        scope.Get(_ => new PerBotGreeting("test assembly"));
        scope.Get(_ => new StringWriter());

        scope.Forget(typeof(PerBotGreeting).Assembly);

        Assert.Equal(1, scope.Count);
    }

    [Fact]
    public async Task Errors_from_event_handlers_name_the_bot_as_sender()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        ConcurrentQueue<object?> senders = new();
        InvalidOperationException failure = new("handler failed");
        EventHandler<Exception> record = (sender, ex) =>
        {
            if (ex == failure) senders.Enqueue(sender);
        };
        DiscordEvents.Error += record;
        try
        {
            // The task ends once the failure has been raised to every Error handler, so a second, wrong sender
            // couldn't arrive later. The app's [OnError] handlers that this raised may still run during the next test:
            // tests that count errors look only for their own exception (ConvenienceCommands.ErrorsHandled)
            await GeneratedEvents.RunAsync(bot, () => throw failure);
        }
        finally
        {
            DiscordEvents.Error -= record;
        }

        Assert.Same(bot, Assert.Single(senders));
    }
}
