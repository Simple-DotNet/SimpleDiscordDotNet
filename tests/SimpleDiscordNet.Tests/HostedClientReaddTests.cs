using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Hosting;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A client removed and added again (a new key or name, say) can still edit the messages it made before, and gets the
/// clicks on them, while the host bot's own messages, from before the removal too, stay the bot's.
/// </summary>
public sealed class HostedClientReaddTests
{
    private const long Minute = 60_000;

    private static ConcurrentDictionary<ulong, HostComponentRecord> Records(ServerHosting host)
        => (ConcurrentDictionary<ulong, HostComponentRecord>)typeof(ServerHosting).GetField("_components", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    private static void Prune(ServerHosting host)
        => typeof(ServerHosting).GetMethod("PruneOnce", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, null);

    /// <summary>A host that has run for 2 hours, whose client made a message 30 minutes ago.</summary>
    private static async Task<(HostRig Rig, ulong ClientMessage)> StartAsync()
    {
        HostRig rig = await HostRig.StartAsync();
        typeof(ServerHosting).GetField("_startedMs", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rig.Host, Stage1.NowMs - 120 * Minute);
        ulong message = Stage1.IdAt(Stage1.NowMs - 30 * Minute);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{message}}","channel_id":"100","content":"x"}""");
        using HttpClient http = rig.Http();
        using HttpResponseMessage made = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"x"}"""));
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        return (rig, message);
    }

    private static async Task<HttpStatusCode> EditAsync(HostRig rig, string key, ulong message)
    {
        using HttpClient http = Stage1.Http(key);
        using HttpResponseMessage reply = await http.PatchAsync($"{rig.Host.RestAddress}/channels/100/messages/{message}", Stage1.JsonBody("""{"content":"changed"}"""));
        return reply.StatusCode;
    }

    /// <summary>Who the host sends a click on a message's button to, when it arrives.</summary>
    private static bool ClickGoesToClient(HostRig rig, ulong message, ulong answered = 0)
    {
        MethodInfo decide = typeof(ServerHosting).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(static m => m.Name == "IsClientInteraction" && m.GetParameters().Length == 2);
        string metadata = answered == 0 ? "" : $$$""","interaction_metadata":{"id":"{{{answered}}}"}""";
        JsonElement click = Json.Parse($$$"""{"id":"1","type":3,"data":{"custom_id":"client:button"},"message":{"id":"{{{message}}}"{{{metadata}}} }}""");
        return (bool)decide.Invoke(rig.Host, [HostRig.Guild, click])!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_added_again_can_edit_its_earlier_message(bool newKey)
    {
        (HostRig rig, ulong message) = await StartAsync();
        await using HostRig disposing = rig;
        string key = newKey ? ServerHosting.NewClientKey() : rig.Key;

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(key, HostRig.Guild, "Customer");

        Assert.Equal(HttpStatusCode.OK, await EditAsync(rig, key, message));
        Assert.Contains(rig.Backend.Calls, c => c.Method == "PATCH" && c.Route.EndsWith(message.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_client_added_again_gets_the_clicks_on_its_earlier_message()
    {
        (HostRig rig, ulong message) = await StartAsync();
        await using HostRig disposing = rig;
        Assert.True(ClickGoesToClient(rig, message));

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");

        Assert.True(ClickGoesToClient(rig, message));
    }

    [Theory]
    [InlineData(-20)] // before the removal
    [InlineData(2)] // after it
    public async Task The_bots_messages_stay_the_bots_when_a_client_is_added_again(int minutes)
    {
        (HostRig rig, _) = await StartAsync();
        await using HostRig disposing = rig;
        ulong bots = Stage1.IdAt(Stage1.NowMs + minutes * Minute);

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");

        Assert.Equal(HttpStatusCode.Forbidden, await EditAsync(rig, rig.Key, bots));
        Assert.False(ClickGoesToClient(rig, bots));
    }

    [Fact]
    public async Task A_button_the_bot_handles_goes_to_the_bot_on_a_removed_clients_message()
    {
        (HostRig rig, ulong message) = await StartAsync();
        await using HostRig disposing = rig;
        rig.Backend.OwnerComponents.Add("client:button");
        Assert.True(ClickGoesToClient(rig, message)); // the client's own message, whoever else uses the ID

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(ServerHosting.NewClientKey(), HostRig.Guild, "Next");

        Assert.False(ClickGoesToClient(rig, message)); // not the next client's
        rig.Backend.OwnerComponents.Clear();
        Assert.True(ClickGoesToClient(rig, message)); // nor the bot's: the custom_id decides
    }

    [Fact]
    public async Task A_message_made_while_its_client_was_removed_can_be_edited_once_the_client_is_back()
    {
        (HostRig rig, _) = await StartAsync();
        await using HostRig disposing = rig;
        ulong message = Stage1.IdAt(Stage1.NowMs - 10 * Minute);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{message}}","channel_id":"100","content":"x"}""");
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "POST /channels/100/messages") return;
            held.TrySetResult();
            await release.Task;
        };
        using HttpClient http = rig.Http();
        Task<HttpResponseMessage> posting = http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"x"}"""));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");
        release.SetResult();
        using (await posting) { }

        Assert.Equal(HttpStatusCode.OK, await EditAsync(rig, rig.Key, message));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // while the server has no client
    public async Task A_reply_to_a_removed_clients_interaction_is_no_clients_but_can_be_edited(bool beforeAdding)
    {
        (HostRig rig, _) = await StartAsync();
        await using HostRig disposing = rig;
        ulong interaction = Stage1.IdAt(Stage1.NowMs - 5 * Minute);
        ulong reply = Stage1.IdAt(Stage1.NowMs - 4 * Minute);
        HostComponentRecord record = Records(rig.Host)[HostRig.Guild];
        record.AddInteraction(interaction, Stage1.NowMs);

        Assert.True(rig.Host.RemoveClient(rig.Key));
        if (!beforeAdding) rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");
        // Discord's event for the reply arrives after the removal
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse($$$"""{"id":"{{{reply}}}","guild_id":"10","channel_id":"100","content":"x","interaction_metadata":{"id":"{{{interaction}}}"}}"""));
        if (beforeAdding) rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");

        Assert.Equal(HttpStatusCode.OK, await EditAsync(rig, rig.Key, reply));
        Assert.True(ClickGoesToClient(rig, reply, interaction));
        rig.Backend.OwnerComponents.Add("client:button");
        Assert.False(ClickGoesToClient(rig, reply, interaction)); // the custom_id decides, by the interaction
        Assert.False(ClickGoesToClient(rig, reply)); // and by the message
    }

    [Fact]
    public async Task A_removed_clients_record_is_dropped_only_once_nothing_in_it_is_recent()
    {
        (HostRig rig, ulong message) = await StartAsync();
        await using HostRig disposing = rig;
        const ulong old = 11;
        long eightDaysAgo = Stage1.NowMs - 8 * 24 * 60 * Minute;
        HostComponentRecord aged = new(eightDaysAgo);
        aged.AddMessage(Stage1.IdAt(eightDaysAgo), eightDaysAgo); // recorded then, so only the pruning can drop it
        Records(rig.Host)[old] = aged;
        Assert.True(rig.Host.RemoveClient(rig.Key));

        Prune(rig.Host);

        Assert.Equal([HostRig.Guild], Records(rig.Host).Keys);
        rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer");
        Assert.Equal(HttpStatusCode.OK, await EditAsync(rig, rig.Key, message));
    }
}
