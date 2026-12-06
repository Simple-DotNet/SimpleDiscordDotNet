namespace SimpleDiscordNet.Entities;

/// <summary>
/// Thrown when a bulk call sent in batches fails after earlier batches already took effect.
/// <see cref="Completed"/> says what was done, and <see cref="NotDone"/> lists the IDs of the batch that failed and the
/// batches after it (nothing was confirmed for them; the failed batch may or may not have taken effect),
/// so a retry can send only those. When the first batch fails nothing was done, and its error is thrown as is.
/// Example: catch (BulkOperationException&lt;BulkBanResult&gt; ex) { await bot.BulkBanAsync(guildId, ex.NotDone); }
/// </summary>
public sealed class BulkOperationException<TResult> : Exception
{
    /// <summary>What the batches sent before the failure did.</summary>
    public TResult Completed { get; }

    /// <summary>IDs in the failed batch and the batches after it. None of them were sent successfully.</summary>
    public IReadOnlyList<ulong> NotDone { get; }

    public BulkOperationException(string message, TResult completed, IReadOnlyList<ulong> notDone, Exception innerException)
        : base(message, innerException)
    {
        Completed = completed;
        NotDone = notDone;
    }
}
