using System.Threading.Channels;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

public sealed partial class InteractionContext
{
    private const int MaxButtonsPerRow = 5;
    private const int MaxChoices = 25;
    private const int SecondaryButton = 2;
    private const int PrimaryButton = 1;
    private const string OriginalMessage = "@original";
    private const string PreviousAction = "prev";
    private const string NextAction = "next";
    private const string PageCountAction = "count";
    private const string NotYourButtons = "Only the person who started this can use these buttons.";

    private static readonly TimeSpan DefaultQuestionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DefaultPagesTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The longest wait a timer takes: about 49 days (uint.MaxValue - 1 milliseconds).</summary>
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1.0);

    /// <summary>Discord's limit for a button's label: "max 80 characters" (components reference, Button).</summary>
    private const int MaxButtonLabel = 80;

    /// <summary>The clock the waits of ConfirmAsync, ChooseAsync and PaginateAsync use; tests replace it.</summary>
    internal static TimeProvider InteractiveTime { get; set; } = TimeProvider.System;

    /// <summary>
    /// The wait to use, checked before anything is sent, so a wrong value fails at once instead of after the message
    /// with buttons is out.
    /// </summary>
    private static TimeSpan CheckTimeout(TimeSpan? timeout, TimeSpan fallback)
    {
        TimeSpan wait = timeout ?? fallback;
        if (wait <= TimeSpan.Zero || wait > MaxTimeout)
            throw new ArgumentOutOfRangeException(nameof(timeout), wait, "The timeout must be more than zero and at most about 49 days.");
        return wait;
    }

    /// <summary>
    /// Asks a yes/no question with buttons and waits for the answer.
    /// Returns false if the user says no or doesn't answer in time.
    /// Example: if (await ctx.ConfirmAsync("Delete this channel?")) await channel.DeleteAsync();
    /// </summary>
    /// <param name="question">The question to show</param>
    /// <param name="timeout">How long to wait. Defaults to 1 minute</param>
    /// <param name="yes">The label of the yes button</param>
    /// <param name="no">The label of the no button</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<bool> ConfirmAsync(string question, TimeSpan? timeout = null, string yes = "Yes", string no = "No", CancellationToken ct = default)
    {
        // The answer is told apart by its label, so the two labels must differ
        if (string.Equals(yes, no, StringComparison.Ordinal))
            throw new ArgumentException("The yes and no labels must differ.", nameof(no));
        return await ChooseAsync(question, [yes, no], timeout, ct).ConfigureAwait(false) == yes;
    }

    /// <summary>
    /// Shows a button for each option and waits for a choice.
    /// Returns the chosen option, or null if the user doesn't answer in time.
    /// Example: string? size = await ctx.ChooseAsync("Pick a size", ["Small", "Large"]);
    /// </summary>
    /// <param name="question">The question to show</param>
    /// <param name="options">Up to 25 button labels</param>
    /// <param name="timeout">How long to wait. Defaults to 1 minute</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<string?> ChooseAsync(string question, IReadOnlyList<string> options, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (options.Count is 0 or > MaxChoices)
            throw new ArgumentException($"Provide between 1 and {MaxChoices} options.", nameof(options));
        foreach (string option in options)
        {
            if (string.IsNullOrEmpty(option) || option.Length > MaxButtonLabel)
                throw new ArgumentException($"Each option is a button label: 1 to {MaxButtonLabel} characters.", nameof(options));
        }
        TimeSpan wait = CheckTimeout(timeout, DefaultQuestionTimeout);

        // The session belongs to this bot (its REST client): only its own interactions reach it
        string session = InteractiveSessions.Open(_rest, out ChannelReader<InteractionContext> clicks);
        try
        {
            Button[] buttons = options
                .Select((label, index) => new Button(label, InteractiveSessions.ButtonId(session, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), index == 0 ? PrimaryButton : SecondaryButton))
                .ToArray();
            IComponent[] rows = buttons.Chunk(MaxButtonsPerRow).Select(static row => (IComponent)new ActionRow(row)).ToArray();

            string messageId = await SendInteractiveAsync(new MessageBuilder().WithContent(question).WithComponents(rows), ct).ConfigureAwait(false);

            using CancellationTokenSource timer = new(wait, InteractiveTime);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            InteractionContext click;
            try
            {
                click = await ReadAskersClickAsync(clicks, deadline.Token, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                await RemoveButtonsAsync(this, messageId, new MessageBuilder().WithContent(question), ct).ConfigureAwait(false);
                return null;
            }

            // The answer to the click is outside the try: only the wait running out is a timeout. A failure to answer
            // the click, even a cancelled HTTP call, is the caller's to see, not a question nobody answered
            string choice = options[int.Parse(InteractiveSessions.ActionOf(click.CustomId!), System.Globalization.CultureInfo.InvariantCulture)];
            await click.ReplaceMessageAsync(new MessageBuilder().WithContent($"{question}\n**{choice}**"), ct).ConfigureAwait(false);
            return choice;
        }
        finally
        {
            await AnswerUnreadAsync(InteractiveSessions.Close(session)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Answers the clicks a session received but didn't read before it ended (a second quick click, for example), so
    /// none is left unanswered. Each gets the private expired message; a failure to send it is ignored.
    /// </summary>
    private static async Task AnswerUnreadAsync(IReadOnlyList<InteractionContext> unread)
    {
        foreach (InteractionContext click in unread)
        {
            try
            {
                await click.RespondAsync(InteractiveSessions.ExpiredMessage, null, true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The click's token may have run out; nothing else can answer it
            }
        }
    }

    /// <summary>
    /// Shows pages of text with next and previous buttons. Returns once the buttons time out,
    /// so call this last in your handler.
    /// Example: await ctx.PaginateAsync(["Page one", "Page two"]);
    /// </summary>
    /// <param name="pages">The pages to show</param>
    /// <param name="timeout">How long the buttons work after the last click of the person who started this (a click of anyone else is refused and doesn't extend it). Defaults to 3 minutes</param>
    /// <param name="ct">Cancellation token</param>
    public Task PaginateAsync(IEnumerable<string> pages, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        string[] all = pages.ToArray();
        return PaginateCoreAsync(all.Length, page => new MessageBuilder().WithContent(all[page]), timeout, ct);
    }

    /// <summary>
    /// Shows pages of embeds with next and previous buttons. Returns once the buttons time out,
    /// so call this last in your handler.
    /// Example: await ctx.PaginateAsync(embeds);
    /// </summary>
    /// <param name="pages">The pages to show</param>
    /// <param name="timeout">How long the buttons work after the last click of the person who started this (a click of anyone else is refused and doesn't extend it). Defaults to 3 minutes</param>
    /// <param name="ct">Cancellation token</param>
    public Task PaginateAsync(IEnumerable<EmbedBuilder> pages, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        EmbedBuilder[] all = pages.ToArray();
        return PaginateCoreAsync(all.Length, page => new MessageBuilder().WithEmbed(all[page]), timeout, ct);
    }

    private async Task PaginateCoreAsync(int count, Func<int, MessageBuilder> render, TimeSpan? timeout, CancellationToken ct)
    {
        if (count == 0) throw new ArgumentException("Provide at least one page.");
        TimeSpan wait = CheckTimeout(timeout, DefaultPagesTimeout);

        if (count == 1)
        {
            await RespondAsync(render(0), ct: ct).ConfigureAwait(false);
            return;
        }

        string session = InteractiveSessions.Open(_rest, out ChannelReader<InteractionContext> clicks);
        try
        {
            int page = 0;
            InteractionContext latest = this;
            string messageId = await SendInteractiveAsync(WithPageButtons(render(page), session, page, count), ct).ConfigureAwait(false);

            while (true)
            {
                // The wait starts over after the asker's click only: a stranger's refused click doesn't extend it
                using CancellationTokenSource timer = new(wait, InteractiveTime);
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);

                InteractionContext click;
                try
                {
                    click = await ReadAskersClickAsync(clicks, deadline.Token, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    await RemoveButtonsAsync(latest, messageId, render(page), ct).ConfigureAwait(false);
                    return;
                }

                // Answering the click is outside the try: only the wait running out ends the pages quietly
                string action = InteractiveSessions.ActionOf(click.CustomId!);
                page = Math.Clamp(action == NextAction ? page + 1 : page - 1, 0, count - 1);

                await click.ReplaceMessageAsync(WithPageButtons(render(page), session, page, count), ct).ConfigureAwait(false);
                latest = click;
                messageId = OriginalMessage;
            }
        }
        finally
        {
            await AnswerUnreadAsync(InteractiveSessions.Close(session)).ConfigureAwait(false);
        }
    }

    private static MessageBuilder WithPageButtons(MessageBuilder message, string session, int page, int count)
    {
        return message.WithComponents(
            new Button("◀", InteractiveSessions.ButtonId(session, PreviousAction), SecondaryButton, disabled: page == 0),
            new Button($"{page + 1} / {count}", InteractiveSessions.ButtonId(session, PageCountAction), SecondaryButton, disabled: true),
            new Button("▶", InteractiveSessions.ButtonId(session, NextAction), SecondaryButton, disabled: page == count - 1));
    }

    /// <summary>
    /// Waits for a click of the person the buttons are for. A click of anyone else is refused and the wait goes on,
    /// against the same <paramref name="wait"/> token, so refusing strangers never moves the deadline.
    /// </summary>
    private async Task<InteractionContext> ReadAskersClickAsync(ChannelReader<InteractionContext> clicks, CancellationToken wait, CancellationToken ct)
    {
        while (true)
        {
            InteractionContext click = await clicks.ReadAsync(wait).ConfigureAwait(false);
            if (!await RejectOthersAsync(click, ct).ConfigureAwait(false)) return click;
        }
    }

    private async ValueTask<bool> RejectOthersAsync(InteractionContext click, CancellationToken ct)
    {
        if (click.User?.Id == User?.Id) return false;

        // The refusal is for someone else's click: if it can't be sent (the click's token ran out, a rate limit, a network
        // error), that must not end the question of the member it is waiting for. Only the caller's own cancel does
        try
        {
            await click.RespondAsync(NotYourButtons, null, true, ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The stranger just gets no answer from Discord's side; the question carries on
        }
        return true;
    }

    /// <summary>
    /// Sends a message with buttons and returns the ID to edit it by later.
    /// </summary>
    private async Task<string> SendInteractiveAsync(MessageBuilder builder, CancellationToken ct)
    {
        MessagePayload payload = builder.Build();
        int? flags = _deferredEphemeral ? EphemeralFlag : null;

        // The first answer after a deferral replaces the "thinking" message, which keeps its visibility: the buttons
        // are on the original response
        if (_deferred && Interlocked.CompareExchange(ref _originalAnswered, 1, 0) == 0)
        {
            try
            {
                await PatchOriginalAsync(BuildWebhookRequest(payload, null), null, ct).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Exchange(ref _originalAnswered, 0);
                throw;
            }
            return OriginalMessage;
        }

        // Once anything else has been acknowledged, this has to be a followup
        if (_deferred || _deferredUpdate || Volatile.Read(ref _responded) == 1)
        {
            DiscordMessage? message = await _rest.PostAsync<DiscordMessage>($"/webhooks/{RestRoute.CheckId(ApplicationId)}/{RestRoute.CheckToken(InteractionToken)}", BuildWebhookRequest(payload, flags), ct).ConfigureAwait(false);
            MarkAnswered();
            return message is null ? OriginalMessage : message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await RespondAsync(builder, ct: ct).ConfigureAwait(false);
        MarkAnswered();
        return OriginalMessage;
    }

    /// <summary>
    /// Records that the interaction has its answer, so anything the handler sends later goes as a new followup: the
    /// original response is marked answered before the webhook route is chosen, so no later answer replaces it.
    /// </summary>
    private void MarkAnswered()
    {
        Interlocked.Exchange(ref _originalAnswered, 1);
        _deferred = true;
    }

    /// <summary>
    /// Answers a button click by replacing its message, including removing buttons the new message doesn't have.
    /// </summary>
    private Task ReplaceMessageAsync(MessageBuilder builder, CancellationToken ct)
    {
        Interlocked.Exchange(ref _responded, 1);

        MessagePayload payload = builder.Build();
        InteractionResponseData data = BuildInteractionData(payload, null);
        data.components = payload.components ?? [];
        return _rest.PostInteractionCallbackAsync(InteractionId, InteractionToken, new InteractionResponse { type = 7, data = data }, ct);
    }

    /// <summary>
    /// Takes the buttons off a message after a timeout. This is cosmetic, so a failure is ignored:
    /// the message may be gone, or the interaction's token may have expired.
    /// </summary>
    private static async Task RemoveButtonsAsync(InteractionContext owner, string messageId, MessageBuilder content, CancellationToken ct)
    {
        WebhookMessageRequest request = BuildWebhookRequest(content.Build(), null);
        request.components = [];
        try
        {
            await owner.EditFollowupCoreAsync(messageId, request, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Any failure of the edit itself (an HTTP error, a call the traffic cap dropped, a timeout) is ignored; only
            // the caller's own cancellation goes on to the caller
        }
    }
}
