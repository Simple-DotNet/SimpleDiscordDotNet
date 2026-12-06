using System.Collections.Generic;
using System.Globalization;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

public sealed partial class InteractionContext
{
    private const int EphemeralFlag = 1 << 6;

    private readonly RestClient _rest;
    private readonly InteractionCreateEvent _evt;
    private volatile bool _deferred;
    private volatile bool _deferredUpdate;
    private volatile bool _deferredEphemeral;
    private int _responded;
    /// <summary>
    /// 1 once the original response holds an answer, so later answers are new followup messages: the "thinking"
    /// message of a deferral (type 5) was edited into the first answer, or deleted for a private first answer after a
    /// public deferral, or the app edited or deleted the original response itself.
    /// </summary>
    private int _originalAnswered;

    // Cached parsed ChannelId for O(1) lookup in Channel property
    private readonly ulong? _channelIdUlong;

    // Cached options dictionary for O(1) lookup
    private Dictionary<string, InteractionOption>? _optionsCache;

    public string InteractionId { get; }
    public string InteractionToken { get; }
    public string ApplicationId { get; }
    public string? GuildId { get; }
    public string? ChannelId { get; }

    /// <summary>
    /// The user who triggered this interaction.
    /// For guild interactions, this is Member.User.
    /// For DM interactions, this is a DiscordUser created from the interaction data.
    /// </summary>
    public Entities.DiscordUser? User { get; }

    public InteractionType Type { get; }

    /// <summary>
    /// The member entity if this interaction occurred in a guild.
    /// Null for DM interactions.
    /// </summary>
    public Entities.DiscordMember? Member => _evt.Member;

    /// <summary>
    /// The guild entity if this is a guild interaction.
    /// Null for DM interactions.
    /// </summary>
    public Entities.DiscordGuild? Guild => _evt.Guild;

    /// <summary>
    /// The channel entity if it is in the cache of the bot that received the interaction (with several bots in one
    /// process, each one's own; outside a bot, the DiscordContext's).
    /// </summary>
    public Entities.DiscordChannel? Channel => _channelIdUlong is not { } id ? null
        : Bot is { } bot ? bot.CachedChannel(id)
        : Context.DiscordContext.GetChannel(id);

    /// <summary>
    /// What the bot's owner shares about the receiving shard for this server, or null. Handlers get it only
    /// through a [ShardContext] parameter.
    /// </summary>
    internal Sharding.ShardInfo? SharedShard => _evt.ShardLookup?.Invoke();

    /// <summary>The bot's named server lists, for [ServerList] checks.</summary>
    internal NamedIdLists? ServerLists => _evt.ServerLists;

    /// <summary>The bot's named user lists, for [RequireUserList] checks.</summary>
    internal NamedIdLists? UserLists => _evt.UserLists;

    /// <summary>The bot that received the interaction, whose handler class instances run it; null outside a bot.</summary>
    internal DiscordBot? Bot => _evt.Bot;

    /// <summary>
    /// The logger of the service that handles this interaction, for checks that have something to tell the app's
    /// developer (a [RequireRole] name that more than one role has); null when the context was made without one.
    /// </summary>
    internal Logging.NativeLogger? Logger { get; init; }

    // Expose the raw event for maximum flexibility
    public InteractionCreateEvent Event => _evt;

    // Convenience accessors for specific interaction shapes
    public ApplicationCommandData? Command => _evt.Data;
    public MessageComponentData? Component => _evt.Component;
    public ModalSubmitData? Modal => _evt.Modal;

    // Common helpers
    public string? CustomId => Type switch
    {
        InteractionType.MessageComponent => _evt.Component?.CustomId,
        InteractionType.ModalSubmit => _evt.Modal?.CustomId,
        _ => null
    };

    public string? MessageId => _evt.Component?.MessageId;
    public IReadOnlyList<string> SelectedValues => _evt.Component?.Values ?? Array.Empty<string>();

    /// <summary>
    /// The permissions the bot has where this interaction happened.
    /// </summary>
    public ulong? BotPermissions => _evt.AppPermissions;

    internal RestClient Rest => _rest;

    /// <summary>
    /// True once the interaction has an answer or one is being sent (a reply, a deferral, an update or a modal), so
    /// anything more has to go as a followup: a second RespondAsync before a deferral sends nothing.
    /// </summary>
    internal bool Acknowledged => _deferred || _deferredUpdate || Volatile.Read(ref _responded) == 1;

    /// <summary>The named parts of a component ID that matched a pattern such as "vote:{pollId}".</summary>
    internal Dictionary<string, string>? IdValues { get; init; }

    /// <summary>
    /// Gets a named part of a component ID, for handlers using a pattern such as "vote:{pollId}".
    /// Declaring a parameter with the same name is usually simpler.
    /// Example: string? pollId = ctx.GetIdValue("pollId");
    /// </summary>
    public string? GetIdValue(string name) => IdValues?.GetValueOrDefault(name);

    internal InteractionContext(RestClient rest, InteractionCreateEvent evt)
    {
        _rest = rest;
        _evt = evt;
        InteractionId = evt.Id;
        InteractionToken = evt.Token;
        ApplicationId = evt.ApplicationId;
        GuildId = evt.GuildId;
        ChannelId = evt.ChannelId;

        // Cache parsed ChannelId
        _channelIdUlong = evt.ChannelId is not null && ulong.TryParse(evt.ChannelId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong cid) ? cid : null;

        // For guild interactions, use Member.User; for DM interactions, create DiscordUser from Author
        User = evt.Member?.User ?? (evt.Author != null ? new Entities.DiscordUser
        {
            Id = evt.Author.Id,
            Username = evt.Author.Username,
            Guilds = Array.Empty<Entities.DiscordGuild>()
        } : null);

        Type = evt.Type;
    }

    /// <summary>
    /// Sends the answer using a MessageBuilder. Before anything else answered the interaction, this is the response
    /// itself; a message with files is sent as a deferral and then the message.
    /// After a deferral (type 5), the first answer replaces the "thinking" message, keeping its visibility; a private
    /// (ephemeral) first answer after a public deferral deletes the "thinking" message and is sent as a private followup,
    /// because Discord can't make an existing message private. After the first answer, each answer is a new followup.
    /// Example: await ctx.RespondAsync(new MessageBuilder().WithContent("Hello").WithEmbed(embed));
    /// </summary>
    public Task RespondAsync(MessageBuilder builder, bool ephemeral = false, CancellationToken ct = default)
    {
        MessagePayload payload = builder.Build();
        var files = builder.GetFiles();
        bool hasFiles = files is not null && files.Count > 0;
        int? flags = (ephemeral || _deferredEphemeral) ? EphemeralFlag : null;

        if (_deferred || _deferredUpdate)
        {
            return AnswerAfterAcknowledgeAsync(BuildWebhookRequest(payload, flags), files, ct);
        }

        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        if (hasFiles)
        {
            return AutoDeferAndRespondAsync(BuildWebhookRequest(payload, flags), files!, flags, ct);
        }

        InteractionResponse resp = new() { type = 4, data = BuildInteractionData(payload, flags) };
        return PostResponseAsync(resp, ct);
    }

    /// <summary>
    /// Sends the answer with text and/or embed. Before anything else answered the interaction, this is the response
    /// itself; a message with a file is sent as a deferral and then the message.
    /// After a deferral (type 5), the first answer replaces the "thinking" message, keeping its visibility; a private
    /// (ephemeral) first answer after a public deferral deletes the "thinking" message and is sent as a private followup,
    /// because Discord can't make an existing message private. After the first answer, each answer is a new followup.
    /// For complex responses, use RespondAsync(MessageBuilder) instead.
    /// Example: await ctx.RespondAsync("Hello, world!");
    /// Example: await ctx.RespondAsync(embed: myEmbed); // Embed only, no text
    /// Example: await ctx.RespondAsync("Here's a chart", fileName: "chart.png", fileData: imageBytes);
    /// </summary>
    public Task RespondAsync(string content = "", EmbedBuilder? embed = null, bool ephemeral = false,
        string? fileName = null, ReadOnlyMemory<byte>? fileData = null, CancellationToken ct = default)
    {
        int? flags = (ephemeral || _deferredEphemeral) ? EphemeralFlag : null;
        bool hasFiles = fileName is not null && fileData.HasValue;
        Embed[]? embeds = embed is null ? null : [embed.Build()];

        if (_deferred || _deferredUpdate)
        {
            WebhookMessageRequest req = new()
            {
                content = content,
                embeds = embeds,
                flags = flags
            };
            if (hasFiles)
                req.attachments = [new AttachmentReference(0, fileName!)];
            var filesList = hasFiles ? new List<(string, ReadOnlyMemory<byte>)> { (fileName!, fileData!.Value) } : null;
            return AnswerAfterAcknowledgeAsync(req, filesList, ct);
        }

        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        if (hasFiles)
        {
            WebhookMessageRequest req = new()
            {
                content = content,
                embeds = embeds,
                flags = flags,
                attachments = [new AttachmentReference(0, fileName!)]
            };
            var filesList = new List<(string, ReadOnlyMemory<byte>)> { (fileName!, fileData!.Value) };
            return AutoDeferAndRespondAsync(req, filesList, flags, ct);
        }

        InteractionResponseData data = new()
        {
            content = content,
            embeds = embeds,
            flags = flags
        };
        InteractionResponse resp = new() { type = 4, data = data };
        return PostResponseAsync(resp, ct);
    }

    /// <summary>
    /// Defers the interaction response to allow more processing time (type 5).
    /// Use this for slash commands when you need longer than 3 seconds before sending a message.
    /// The SDK defers a command by itself unless the handler has [NoDefer]; call this in a [NoDefer] handler to choose yourself when and how (ephemeral or not) to defer.
    /// </summary>
    public Task DeferAsync(bool ephemeral = false, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        return DeferCoreAsync(ephemeral, ct);
    }

    /// <summary>
    /// How long a first answer (a deferral, a message, an update or a modal: type 5, 6, 4, 7 or 9) may take once it is on its way. The caller's token can stop it before it is
    /// sent, but not after: a call stopped half way (the reply's body is read with the same token, after Discord has
    /// already said yes) leaves it unknown whether the interaction was answered, and the answer that follows would go
    /// as a second callback, which Discord refuses.
    /// </summary>
    private static readonly TimeSpan DeferralLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Posts a first answer. Stops at once if <paramref name="ct"/> is already cancelled; once it is on its way it ends
    /// with Discord's answer or <see cref="DeferralLimit"/>, so a success is never lost to a cancel.
    /// </summary>
    private async Task PostCallbackAsync(object body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using CancellationTokenSource limit = new(DeferralLimit);
        await _rest.PostInteractionCallbackAsync(InteractionId, InteractionToken, body, limit.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts the deferral and records it once Discord took it, whatever happens to <paramref name="ct"/> afterwards, so
    /// a later answer goes where a deferred interaction's answer has to go. A failed post can be tried again.
    /// </summary>
    private async Task DeferCoreAsync(bool ephemeral, CancellationToken ct)
    {
        InteractionResponseData data = new() { flags = ephemeral ? EphemeralFlag : null };
        InteractionResponse resp = new() { type = 5, data = data };
        try
        {
            await PostCallbackAsync(resp, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }

        // The visibility first: a reader that sees the deferral sees its visibility too
        _deferredEphemeral = ephemeral;
        _deferred = true;
    }

    /// <summary>
    /// Alias for <see cref="DeferAsync(bool, System.Threading.CancellationToken)"/>.
    /// Provided for readability when working with slash commands.
    /// </summary>
    public Task DeferResponseAsync(bool ephemeral = false, CancellationToken ct = default)
        => DeferAsync(ephemeral, ct);

    /// <summary>
    /// Sends a follow-up message for an interaction that was already answered or deferred. Without
    /// <paramref name="ephemeral"/>, it is private when the deferral was. The first answer after a deferral (type 5)
    /// replaces the "thinking" message, as <see cref="RespondAsync(string, EmbedBuilder?, bool, string?, ReadOnlyMemory{byte}?, CancellationToken)"/> does.
    /// Example: await ctx.FollowupAsync("Here's more info");
    /// Example: await ctx.FollowupAsync(embed: myEmbed); // Embed only, no text
    /// </summary>
    public Task FollowupAsync(string content = "", EmbedBuilder? embed = null, bool? ephemeral = null, CancellationToken ct = default)
    {
        bool effectiveEphemeral = ephemeral ?? _deferredEphemeral;
        WebhookMessageRequest payload = new()
        {
            content = content,
            embeds = embed is null ? null : [embed.Build()],
            flags = effectiveEphemeral ? EphemeralFlag : null
        };
        return AnswerAfterAcknowledgeAsync(payload, null, ct);
    }

    /// <summary>
    /// Sends a follow-up message using a MessageBuilder. Supports file attachments. The first answer after a deferral
    /// (type 5) replaces the "thinking" message, as <see cref="RespondAsync(MessageBuilder, bool, CancellationToken)"/> does.
    /// Example: await ctx.FollowupAsync(new MessageBuilder().WithContent("Here's a file").AddFile("doc.pdf", bytes));
    /// </summary>
    public Task FollowupAsync(MessageBuilder builder, bool? ephemeral = null, CancellationToken ct = default)
    {
        bool effectiveEphemeral = ephemeral ?? _deferredEphemeral;
        MessagePayload payload = builder.Build();
        return AnswerAfterAcknowledgeAsync(BuildWebhookRequest(payload, effectiveEphemeral ? EphemeralFlag : null), builder.GetFiles(), ct);
    }

    /// <summary>
    /// Gets the original interaction response message.
    /// Example: var msg = await ctx.GetOriginalResponseAsync();
    /// </summary>
    public Task<Entities.DiscordMessage?> GetOriginalResponseAsync(CancellationToken ct = default)
        => _rest.GetWebhookMessageAsync<Entities.DiscordMessage>(ApplicationId, InteractionToken, "@original", ct);

    /// <summary>
    /// Edits a followup message.
    /// Example: await ctx.EditFollowupAsync(messageId, "Updated content");
    /// </summary>
    public Task<Entities.DiscordMessage?> EditFollowupAsync(string messageId, string content = "", EmbedBuilder? embed = null, CancellationToken ct = default)
    {
        WebhookMessageRequest payload = new()
        {
            content = content,
            embeds = embed is null ? null : [embed.Build()]
        };
        return EditFollowupCoreAsync(messageId, payload, null, ct);
    }

    /// <summary>
    /// Edits a followup message using a MessageBuilder. Supports file attachments.
    /// Example: await ctx.EditFollowupAsync(messageId, new MessageBuilder().WithContent("Updated").AddFile("new.png", bytes));
    /// </summary>
    public Task<Entities.DiscordMessage?> EditFollowupAsync(string messageId, MessageBuilder builder, CancellationToken ct = default)
    {
        MessagePayload payload = builder.Build();
        return EditFollowupCoreAsync(messageId, BuildWebhookRequest(payload, null), builder.GetFiles(), ct);
    }

    /// <summary>
    /// Deletes a followup message.
    /// Example: await ctx.DeleteFollowupAsync(messageId);
    /// </summary>
    public async Task DeleteFollowupAsync(string messageId, CancellationToken ct = default)
    {
        await _rest.DeleteWebhookMessageAsync(ApplicationId, InteractionToken, messageId, ct).ConfigureAwait(false);
        // With the original response gone, a later answer can't replace it: it is a new followup
        if (messageId == OriginalMessage) Interlocked.Exchange(ref _originalAnswered, 1);
    }

    /// <summary>
    /// Edits the original interaction response.
    /// Example: await ctx.EditOriginalResponseAsync("Updated!");
    /// </summary>
    public Task<Entities.DiscordMessage?> EditOriginalResponseAsync(string content = "", EmbedBuilder? embed = null, CancellationToken ct = default)
        => EditFollowupAsync("@original", content, embed, ct);

    /// <summary>
    /// Edits the original interaction response using a MessageBuilder. Supports file attachments.
    /// Example: await ctx.EditOriginalResponseAsync(new MessageBuilder().WithContent("Updated").AddFile("new.png", bytes));
    /// </summary>
    public Task<Entities.DiscordMessage?> EditOriginalResponseAsync(MessageBuilder builder, CancellationToken ct = default)
        => EditFollowupAsync("@original", builder, ct);

    /// <summary>
    /// Deletes the original interaction response.
    /// Example: await ctx.DeleteOriginalResponseAsync();
    /// </summary>
    public Task DeleteOriginalResponseAsync(CancellationToken ct = default)
        => DeleteFollowupAsync("@original", ct);

    /// <summary>
    /// Defers a component interaction update (responds with a loading state on the message).
    /// </summary>
    public Task DeferUpdateAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        return DeferUpdateCoreAsync(ct);
    }

    /// <summary>Posts the deferred update and records it once Discord took it; a failed post can be tried again.</summary>
    private async Task DeferUpdateCoreAsync(CancellationToken ct)
    {
        InteractionResponse resp = new() { type = 6, data = null };
        try
        {
            await PostCallbackAsync(resp, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }
        _deferredUpdate = true;
    }

    /// <summary>
    /// Updates the original message in response to a component interaction.
    /// A file attachment is sent as a deferred update (type 6) and then an edit of the message.
    /// Example: await ctx.UpdateMessageAsync("Updated!", fileData: imageBytes, fileName: "chart.png");
    /// </summary>
    public Task UpdateMessageAsync(string content, IEnumerable<IComponent>? components = null,
        string? fileName = null, ReadOnlyMemory<byte>? fileData = null, CancellationToken ct = default)
    {
        IComponent[]? comps = components is null ? null : new IComponent[] { new ActionRow(components.ToArray()) };
        bool hasFiles = fileName is not null && fileData.HasValue;

        if (_deferredUpdate || _deferred)
        {
            WebhookMessageRequest payload = new() { content = content, components = comps };
            if (hasFiles)
                payload.attachments = [new AttachmentReference(0, fileName!)];
            var filesList = hasFiles ? new List<(string, ReadOnlyMemory<byte>)> { (fileName!, fileData!.Value) } : null;
            return EditFollowupCoreAsync("@original", payload, filesList, ct);
        }

        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        if (hasFiles)
        {
            WebhookMessageRequest request = new()
            {
                content = content,
                components = comps,
                attachments = [new AttachmentReference(0, fileName!)]
            };
            var filesList = new List<(string, ReadOnlyMemory<byte>)> { (fileName!, fileData!.Value) };
            return AutoDeferAndUpdateAsync(request, filesList, ct);
        }

        InteractionResponseData data = new() { content = content, components = comps };
        InteractionResponse resp = new() { type = 7, data = data };
        return PostResponseAsync(resp, ct);
    }

    /// <summary>
    /// Updates the original message in response to a component interaction using a MessageBuilder.
    /// File attachments are sent as a deferred update (type 6) and then an edit of the message.
    /// Example: await ctx.UpdateMessageAsync(new MessageBuilder().WithContent("Updated").WithButton("OK", "ok_btn"));
    /// </summary>
    public Task UpdateMessageAsync(MessageBuilder builder, CancellationToken ct = default)
    {
        MessagePayload payload = builder.Build();
        var files = builder.GetFiles();
        bool hasFiles = files is not null && files.Count > 0;

        if (_deferredUpdate || _deferred)
        {
            return EditFollowupCoreAsync("@original", BuildWebhookRequest(payload, null), files, ct);
        }

        if (Interlocked.Exchange(ref _responded, 1) == 1)
            return Task.CompletedTask;

        if (hasFiles)
        {
            return AutoDeferAndUpdateAsync(BuildWebhookRequest(payload, null), files!, ct);
        }

        InteractionResponse resp = new() { type = 7, data = BuildInteractionData(payload, null) };
        return PostResponseAsync(resp, ct);
    }

    /// <summary>
    /// Alias for <see cref="UpdateMessageAsync(string, IEnumerable{IComponent}?, CancellationToken)"/>.
    /// Updates the original message in response to a component interaction.
    /// Example: await ctx.UpdateAsync("Updated!");
    /// </summary>
    public Task UpdateAsync(string content, IEnumerable<IComponent>? components = null, CancellationToken ct = default)
        => UpdateMessageAsync(content, components, ct: ct);

    /// <summary>
    /// Alias for <see cref="UpdateMessageAsync(MessageBuilder, CancellationToken)"/>.
    /// Updates the original message in response to a component interaction using a MessageBuilder.
    /// Example: await ctx.UpdateAsync(new MessageBuilder().WithContent("Updated").WithEmbed(embed));
    /// </summary>
    public Task UpdateAsync(MessageBuilder builder, CancellationToken ct = default)
        => UpdateMessageAsync(builder, ct);

    /// <summary>
    /// Opens a modal in response to an interaction.
    /// This must be the initial response. Do not defer before opening a modal.
    /// Example: await ctx.OpenModalAsync("modal_id", "Form Title", default, new ActionRow(new TextInput("input_id", "Label")));
    /// </summary>
    public Task OpenModalAsync(string customId, string title, CancellationToken ct = default, params IComponent[] actionRows)
    {
        if (Interlocked.Exchange(ref _responded, 1) == 1)
            throw new InvalidOperationException("Cannot open a modal after the interaction has already been acknowledged. Put [NoDefer] on this handler (commands defer by default) and do not call ctx.DeferResponseAsync or ctx.RespondAsync before opening the modal.");

        OpenModalRequest modal = new()
        {
            type = 9,
            data = new ModalData
            {
                custom_id = customId,
                title = title,
                components = actionRows
            }
        };
        return OpenModalCoreAsync(modal, ct);
    }

    /// <summary>Posts the first response (type 4 or 7); if that fails, the interaction is still unanswered, so another answer can be sent. Once it is on its way the caller's token no longer stops it (see <see cref="PostCallbackAsync"/>).</summary>
    private async Task PostResponseAsync(InteractionResponse resp, CancellationToken ct)
    {
        try
        {
            await PostCallbackAsync(resp, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }
    }

    /// <summary>Posts the modal; if that fails, the interaction is still unanswered, so another answer can be sent. Once it is on its way the caller's token no longer stops it.</summary>
    private async Task OpenModalCoreAsync(OpenModalRequest modal, CancellationToken ct)
    {
        try
        {
            await PostCallbackAsync(modal, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }
    }

    /// <summary>
    /// Opens a modal from a class marked [Modal]. Put [NoDefer] on the handler that calls this,
    /// because Discord only allows a modal as the first response.
    /// Example: await ctx.OpenModalAsync&lt;FeedbackForm&gt;();
    /// </summary>
    /// <param name="initial">Optional values to pre-fill text boxes and checkboxes with</param>
    /// <param name="ct">Cancellation token</param>
    public Task OpenModalAsync<TForm>(TForm? initial = null, CancellationToken ct = default) where TForm : class
    {
        ModalFormDefinition form = ModalFormRegistry.Get(typeof(TForm));
        return OpenModalAsync(form.Id, form.Title, ct, form.BuildComponents(initial));
    }

    /// <summary>
    /// Sends a simple text-only response.
    /// Example: await ctx.ReplyAsync("Done!");
    /// </summary>
    public Task ReplyAsync(string content, bool ephemeral = false, CancellationToken ct = default)
        => RespondAsync(content, null, ephemeral, ct: ct);

    /// <summary>
    /// Sends an ephemeral (only visible to user) response.
    /// Example: await ctx.ReplyEphemeralAsync("This is private!");
    /// Example: await ctx.ReplyEphemeralAsync(embed: myEmbed); // Embed only, no text
    /// </summary>
    public Task ReplyEphemeralAsync(string content = "", EmbedBuilder? embed = null, CancellationToken ct = default)
        => RespondAsync(content, embed, ephemeral: true, ct: ct);

    /// <summary>
    /// Sends a response with an embed.
    /// Example: await ctx.ReplyWithEmbedAsync("Check this out", new EmbedBuilder().WithTitle("Cool Embed"));
    /// Example: await ctx.ReplyWithEmbedAsync(embed: myEmbed); // Embed only, no text
    /// </summary>
    public Task ReplyWithEmbedAsync(string content = "", EmbedBuilder? embed = null, bool ephemeral = false, CancellationToken ct = default)
        => RespondAsync(content, embed, ephemeral, ct: ct);

    /// <summary>
    /// Sends a response with buttons.
    /// Example: await ctx.ReplyWithButtonsAsync("Choose:", new Button ("Yes", "yes_id"), new Button("No", "no_id"));
    /// </summary>
    public Task ReplyWithButtonsAsync(string content, params Button[] buttons)
        => RespondAsync(new MessageBuilder().WithContent(content).WithComponents(buttons));

    /// <summary>
    /// Gets an option value as a string from a slash command.
    /// Returns null if the option doesn't exist.
    /// Example: string? name = ctx.GetOption("name");
    /// </summary>
    public string? GetOption(string optionName)
    {
        return GetOptionsCache().TryGetValue(optionName, out InteractionOption? opt) ? opt.String : null;
    }

    /// <summary>
    /// Gets an option value as an integer from a slash command.
    /// Returns null if the option doesn't exist.
    /// Example: long? count = ctx.GetOptionInt("count");
    /// </summary>
    public long? GetOptionInt(string optionName)
    {
        return GetOptionsCache().TryGetValue(optionName, out InteractionOption? opt) ? opt.Integer : null;
    }

    /// <summary>
    /// Gets an option value as a number from a slash command, including fractional values.
    /// Returns null if the option doesn't exist.
    /// Example: double? price = ctx.GetOptionNumber("price");
    /// </summary>
    public double? GetOptionNumber(string optionName)
    {
        return GetOptionsCache().TryGetValue(optionName, out InteractionOption? opt) ? opt.Number : null;
    }

    /// <summary>
    /// Gets an option value as a boolean from a slash command.
    /// Returns null if the option doesn't exist.
    /// Example: bool? enabled = ctx.GetOptionBool("enabled");
    /// </summary>
    public bool? GetOptionBool(string optionName)
    {
        return GetOptionsCache().TryGetValue(optionName, out InteractionOption? opt) ? opt.Boolean : null;
    }

    /// <summary>
    /// Gets an option value as a string, or returns a default value if not found.
    /// Example: string name = ctx.GetOptionOrDefault("name", "Anonymous");
    /// </summary>
    public string GetOptionOrDefault(string optionName, string defaultValue)
        => GetOption(optionName) ?? defaultValue;

    /// <summary>
    /// Gets the first selected value from a select menu interaction.
    /// Returns null if no values selected.
    /// Example: string? choice = ctx.GetSelectedValue();
    /// </summary>
    public string? GetSelectedValue()
        => Component?.Values?.FirstOrDefault();

    /// <summary>
    /// Gets the value from a modal text input by custom_id.
    /// Returns null if not found.
    /// Example: string? feedback = ctx.GetModalValue("feedback_input");
    /// </summary>
    public string? GetModalValue(string customId)
    {
        TextInputValue? input = FindModalInput(customId);
        return input?.Value ?? input?.Values.FirstOrDefault();
    }

    /// <summary>
    /// Gets every value chosen in a modal field, such as a multi-select or checkbox group.
    /// Example: string[] areas = ctx.GetModalValues("areas");
    /// </summary>
    public string[] GetModalValues(string customId)
        => FindModalInput(customId)?.Values.ToArray() ?? [];

    /// <summary>
    /// Returns true if a modal checkbox was ticked.
    /// Example: bool subscribe = ctx.GetModalBool("subscribe");
    /// </summary>
    public bool GetModalBool(string customId)
        => bool.TryParse(GetModalValue(customId), out bool value) && value;

    /// <summary>
    /// Gets the ID chosen in a modal user, role or channel picker, or null if none was chosen.
    /// </summary>
    public ulong? GetModalId(string customId)
        => ulong.TryParse(GetModalValue(customId), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : null;

    /// <summary>
    /// Gets every ID chosen in a modal user, role or channel picker.
    /// </summary>
    public ulong[] GetModalIds(string customId)
        => GetModalValues(customId).Select(static id => ulong.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();

    /// <summary>
    /// Gets the files uploaded to a modal file field.
    /// Example: Attachment[] files = ctx.GetModalFiles("screenshots");
    /// </summary>
    public Entities.Attachment[] GetModalFiles(string customId)
    {
        return GetModalValues(customId)
            .Select(GetResolvedAttachment)
            .OfType<Entities.Attachment>()
            .ToArray();
    }

    private TextInputValue? FindModalInput(string customId)
        => Modal?.Inputs?.FirstOrDefault(i => i.CustomId.Equals(customId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns true if this interaction is from a guild (server), false if from DMs.
    /// Example: if (ctx.IsInGuild) { ... }
    /// </summary>
    public bool IsInGuild => GuildId is not null;

    /// <summary>
    /// Gets the user's ID who triggered this interaction.
    /// Example: ulong userId = ctx.UserId;
    /// </summary>
    public ulong UserId => User?.Id ?? 0;

    /// <summary>
    /// Gets the username who triggered this interaction.
    /// Example: string username = ctx.Username;
    /// </summary>
    public string Username => User?.Username ?? "Unknown";

    // Select menus carry resolved data on the component, commands and context menus on the command
    private ResolvedData? Resolved => Component?.Resolved ?? Command?.Resolved ?? Modal?.Resolved;

    /// <summary>
    /// The ID of the user or message a context menu command was used on. Null for other interactions.
    /// Example: string? targetId = ctx.TargetId;
    /// </summary>
    public string? TargetId => Command?.TargetId;

    /// <summary>
    /// The user a user context menu command was used on. This is not the person who ran the command, which is <see cref="User"/>.
    /// Example: var target = ctx.TargetUser;
    /// </summary>
    public Entities.DiscordUser? TargetUser => TargetId is { } id ? GetResolvedUser(id) : null;

    /// <summary>
    /// The guild member a user context menu command was used on. Null outside guilds or if the target isn't a member.
    /// This is not the person who ran the command, which is <see cref="Member"/>.
    /// Example: var target = ctx.TargetMember;
    /// </summary>
    public Entities.DiscordMember? TargetMember => TargetId is { } id ? GetResolvedMember(id) : null;

    /// <summary>
    /// The message a message context menu command was used on.
    /// Example: var message = ctx.TargetMessage;
    /// </summary>
    public Entities.DiscordMessage? TargetMessage
        => TargetId is { } id && Resolved?.Messages?.TryGetValue(id, out var message) == true ? message : null;

    /// <summary>
    /// Gets all resolved users from a command option or a user/mentionable select menu interaction.
    /// Returns empty enumerable if no resolved users.
    /// Example: foreach (var user in ctx.GetResolvedUsers()) { }
    /// </summary>
    public IEnumerable<Entities.DiscordUser> GetResolvedUsers()
        => Resolved?.Users?.Values ?? (IEnumerable<Entities.DiscordUser>)Array.Empty<Entities.DiscordUser>();

    /// <summary>
    /// Gets all resolved members from a command option or a user/mentionable select menu interaction.
    /// Returns empty enumerable if no resolved members.
    /// Example: foreach (var member in ctx.GetResolvedMembers()) { }
    /// </summary>
    public IEnumerable<Entities.DiscordMember> GetResolvedMembers()
        => Resolved?.Members?.Values ?? (IEnumerable<Entities.DiscordMember>)Array.Empty<Entities.DiscordMember>();

    /// <summary>
    /// Gets all resolved roles from a command option or a role/mentionable select menu interaction.
    /// Returns empty enumerable if no resolved roles.
    /// Example: foreach (var role in ctx.GetResolvedRoles()) { }
    /// </summary>
    public IEnumerable<Entities.DiscordRole> GetResolvedRoles()
        => Resolved?.Roles?.Values ?? (IEnumerable<Entities.DiscordRole>)Array.Empty<Entities.DiscordRole>();

    /// <summary>
    /// Gets all resolved channels from a command option or a channel select menu interaction.
    /// Returns empty enumerable if no resolved channels.
    /// Example: foreach (var channel in ctx.GetResolvedChannels()) { }
    /// </summary>
    public IEnumerable<Entities.DiscordChannel> GetResolvedChannels()
        => Resolved?.Channels?.Values ?? (IEnumerable<Entities.DiscordChannel>)Array.Empty<Entities.DiscordChannel>();

    /// <summary>
    /// Gets a resolved user by ID from the interaction.
    /// Returns null if user not found in resolved data.
    /// Example: var user = ctx.GetResolvedUser("123456789");
    /// </summary>
    public Entities.DiscordUser? GetResolvedUser(string userId)
        => Resolved?.Users?.GetValueOrDefault(userId);

    /// <summary>
    /// Gets a resolved member by ID from the interaction.
    /// Returns null if member not found in resolved data.
    /// Example: var member = ctx.GetResolvedMember("123456789");
    /// </summary>
    public Entities.DiscordMember? GetResolvedMember(string userId)
        => Resolved?.Members?.GetValueOrDefault(userId);

    /// <summary>
    /// Gets a resolved role by ID from the interaction.
    /// Returns null if role not found in resolved data.
    /// Example: var role = ctx.GetResolvedRole("123456789");
    /// </summary>
    public Entities.DiscordRole? GetResolvedRole(string roleId)
        => Resolved?.Roles?.GetValueOrDefault(roleId);

    /// <summary>
    /// Gets a resolved channel by ID from the interaction.
    /// Returns null if channel not found in resolved data.
    /// Example: var channel = ctx.GetResolvedChannel("123456789");
    /// </summary>
    public Entities.DiscordChannel? GetResolvedChannel(string channelId)
        => Resolved?.Channels?.GetValueOrDefault(channelId);

    /// <summary>
    /// Gets a resolved attachment by ID from a file option.
    /// Returns null if the attachment isn't in resolved data.
    /// Example: var file = ctx.GetResolvedAttachment(attachmentId);
    /// </summary>
    public Entities.Attachment? GetResolvedAttachment(string attachmentId)
        => Resolved?.Attachments?.GetValueOrDefault(attachmentId);

    /// <summary>
    /// Gets the component type of the current interaction.
    /// Returns null if not a component interaction.
    /// Example: int? type = ctx.GetComponentType();
    /// </summary>
    public int? GetComponentType() => Component?.ComponentType;

    /// <summary>
    /// Returns true if this is a select menu interaction.
    /// Example: if (ctx.IsSelectMenu()) { }
    /// </summary>
    public bool IsSelectMenu() => Component?.ComponentType >= 3 && Component?.ComponentType <= 8;

    /// <summary>
    /// Returns true if this is a button interaction.
    /// Example: if (ctx.IsButton()) { }
    /// </summary>
    public bool IsButton() => Component?.ComponentType == 2;

    private static WebhookMessageRequest BuildWebhookRequest(MessagePayload payload, int? flags)
        => new()
        {
            content = payload.content,
            embeds = payload.embeds,
            components = payload.components,
            attachments = payload.attachments,
            allowed_mentions = payload.allowed_mentions,
            poll = payload.poll,
            flags = (flags | payload.flags) ?? flags ?? payload.flags
        };

    private static InteractionResponseData BuildInteractionData(MessagePayload payload, int? flags)
        => new()
        {
            content = payload.content,
            embeds = payload.embeds,
            components = payload.components,
            allowed_mentions = payload.allowed_mentions,
            poll = payload.poll,
            flags = (flags | payload.flags) ?? flags ?? payload.flags
        };

    private Task SendFollowupAsync(WebhookMessageRequest request,
        List<(string, ReadOnlyMemory<byte>)>? files, CancellationToken ct)
    {
        if (files is not null && files.Count > 0)
        {
            return _rest.PostMultipartAsync<Entities.DiscordMessage>(
                $"/webhooks/{RestRoute.CheckId(ApplicationId)}/{RestRoute.CheckToken(InteractionToken)}", request, files, ct);
        }
        return _rest.PostWebhookFollowupAsync(ApplicationId, InteractionToken, request, ct);
    }

    private async Task<Entities.DiscordMessage?> EditFollowupCoreAsync(string messageId,
        WebhookMessageRequest request, List<(string, ReadOnlyMemory<byte>)>? files, CancellationToken ct)
    {
        Entities.DiscordMessage? message = files is not null && files.Count > 0
            ? await _rest.PatchMultipartAsync<Entities.DiscordMessage>(
                $"/webhooks/{RestRoute.CheckId(ApplicationId)}/{RestRoute.CheckToken(InteractionToken)}/messages/{RestRoute.CheckMessageId(messageId)}", request, files, ct).ConfigureAwait(false)
            : await _rest.PatchWebhookMessageAsync<Entities.DiscordMessage>(
                ApplicationId, InteractionToken, messageId, request, ct).ConfigureAwait(false);
        // The original response now holds this answer, so a later answer is a new followup instead of replacing it
        if (messageId == OriginalMessage) Interlocked.Exchange(ref _originalAnswered, 1);
        return message;
    }

    /// <summary>
    /// Sends an answer once the interaction was acknowledged. The first answer after a deferral (type 5) takes the
    /// place of the "thinking" message: an edit of it (PATCH @original), which keeps its visibility; or, when the answer
    /// is private (ephemeral) and the deferral was public, the "thinking" message is deleted and the answer is sent as a
    /// private followup, since Discord can't make an existing message private. Every other answer is a new followup.
    /// </summary>
    private Task AnswerAfterAcknowledgeAsync(WebhookMessageRequest request,
        List<(string, ReadOnlyMemory<byte>)>? files, CancellationToken ct)
    {
        if (_deferred && Interlocked.CompareExchange(ref _originalAnswered, 1, 0) == 0)
            return ReplaceThinkingAsync(request, files, ct);
        return SendFollowupAsync(request, files, ct);
    }

    /// <summary>
    /// Puts the first answer in place of the "thinking" message. If that fails, the "thinking" message is still there,
    /// so the next answer tries again. The private case only counts as done once the deletion went through.
    /// </summary>
    private async Task ReplaceThinkingAsync(WebhookMessageRequest request,
        List<(string, ReadOnlyMemory<byte>)>? files, CancellationToken ct)
    {
        bool privateAnswer = request.flags is { } flags && (flags & EphemeralFlag) != 0;
        if (privateAnswer && !_deferredEphemeral)
        {
            try
            {
                await _rest.DeleteWebhookMessageAsync(ApplicationId, InteractionToken, OriginalMessage, ct).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Exchange(ref _originalAnswered, 0);
                throw;
            }
            await SendFollowupAsync(request, files, ct).ConfigureAwait(false);
            return;
        }

        // An edit can't change whether a message is private: that stays as the deferral made it
        int? kept = request.flags is { } set ? set & ~EphemeralFlag : null;
        request.flags = kept is 0 ? null : kept;
        try
        {
            await PatchOriginalAsync(request, files, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _originalAnswered, 0);
            throw;
        }
    }

    /// <summary>
    /// Edits the original response (PATCH @original) when the edited message itself isn't needed: without files, the
    /// reply isn't read at all.
    /// </summary>
    private Task PatchOriginalAsync(WebhookMessageRequest request, List<(string, ReadOnlyMemory<byte>)>? files, CancellationToken ct)
        => files is not null && files.Count > 0
            ? EditFollowupCoreAsync(OriginalMessage, request, files, ct)
            : _rest.PatchWebhookOriginalAsync(ApplicationId, InteractionToken, request, ct);

    private async Task AutoDeferAndRespondAsync(WebhookMessageRequest request,
        List<(string, ReadOnlyMemory<byte>)> files, int? flags, CancellationToken ct)
    {
        InteractionResponseData deferData = new() { flags = flags };
        InteractionResponse deferResp = new() { type = 5, data = deferData };

        try
        {
            await PostCallbackAsync(deferResp, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }
        // Recorded like any deferral, visibility first, so later answers follow it
        _deferredEphemeral = flags is { } set && (set & EphemeralFlag) != 0;
        _deferred = true;

        await AnswerAfterAcknowledgeAsync(request, files, ct).ConfigureAwait(false);
    }

    private async Task AutoDeferAndUpdateAsync(WebhookMessageRequest request,
        List<(string, ReadOnlyMemory<byte>)> files, CancellationToken ct)
    {
        InteractionResponse deferResp = new() { type = 6, data = null };

        try
        {
            await PostCallbackAsync(deferResp, ct).ConfigureAwait(false);
            _deferredUpdate = true;
        }
        catch
        {
            Interlocked.Exchange(ref _responded, 0);
            throw;
        }

        await EditFollowupCoreAsync(OriginalMessage, request, files, ct).ConfigureAwait(false);
    }

    private Dictionary<string, InteractionOption> GetOptionsCache()
    {
        if (_optionsCache is not null)
            return _optionsCache;

        Dictionary<string, InteractionOption> dict = new(StringComparer.OrdinalIgnoreCase);
        if (Command?.Options is { } options)
        {
            foreach (InteractionOption opt in options)
                dict[opt.Name] = opt;
        }
        _optionsCache = dict;
        return dict;
    }
}