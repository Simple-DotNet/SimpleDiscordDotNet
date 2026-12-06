using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding.Models;

namespace SimpleDiscordNet.Sharding;

internal sealed partial class DistributedWorker
{
    /// <summary>
    /// The login permit of this worker's shards: before each fresh login (IDENTIFY) of a shard, after this worker's own
    /// spacing, it asks the coordinator for a permit, which spaces logins of one max_concurrency bucket across the whole
    /// cluster, and reports the login sent. Given to the <see cref="ShardManager"/> this worker runs its shards with.
    /// With no answer from a coordinator (none known, no accepted heartbeat for <see cref="ClusterTimings.SearchAfter"/>,
    /// the call fails or times out, or it doesn't have the route) a login goes ahead on this worker's own spacing alone, and
    /// that is logged once per outage. A coordinator hosted in this process is asked in-process.
    /// </summary>
    internal IIdentifyPermit IdentifyPermit { get; private set; } = null!;

    private sealed class PermitGate(DistributedWorker worker) : IIdentifyPermit
    {
        private readonly ConcurrentDictionary<int, byte> _permitted = new(); // shards holding a permit that wasn't reported sent yet
        private int _local; // 1 while logins go ahead on local spacing because no coordinator answered; logged once per outage

        public async Task WaitAsync(int shardId, CancellationToken ct)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct, worker._cts.Token);
            CancellationToken token = stop.Token;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!worker.CoordinatorIsAnswering())
                {
                    UseLocalSpacing(shardId, "no coordinator has accepted this worker's heartbeat lately");
                    return;
                }

                TimeSpan pause;
                try
                {
                    IdentifyPermitReply? reply = await AskAsync(shardId, token).ConfigureAwait(false);
                    if (reply is null)
                    {
                        UseLocalSpacing(shardId, "the coordinator's answer was empty");
                        return;
                    }
                    Answered();
                    if (reply.Granted)
                    {
                        _permitted[shardId] = 0;
                        return;
                    }
                    pause = TimeSpan.FromMilliseconds(Math.Clamp(reply.WaitMs, 1, 60_000));
                }
                catch (ClusterHttpException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
                {
                    // The coordinator doesn't count this worker or the shard (a grant moved, a restart): the next heartbeat
                    // sets that right or stops the shard, which ends this wait
                    Answered();
                    worker._logger.Log(LogLevel.Debug, $"Worker {worker._processId}: the coordinator refused shard {shardId} a login permit ({ex.Detail ?? ex.Message}); asking again after a heartbeat");
                    pause = worker._timings.HeartbeatInterval;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    UseLocalSpacing(shardId, ex.Message);
                    return;
                }

                await Task.Delay(pause, token).ConfigureAwait(false);
            }
        }

        private async Task<IdentifyPermitReply?> AskAsync(int shardId, CancellationToken ct)
        {
            IdentifyPermitRequest ask = new(worker._processId, worker._instance, shardId, worker._totalShards, worker._maxConcurrency);
            if (worker.HostedCoordinatorHere() is { } hosted)
            {
                (int status, string? error, IdentifyPermitReply? reply) = hosted.RequestIdentifyPermit(ask);
                if (reply is null) throw new ClusterHttpException((HttpStatusCode)status, $"The hosted coordinator refused the permit ({status}){(error is null ? string.Empty : $": {error}")}", error);
                return reply;
            }
            return await worker._client.PostAsync<IdentifyPermitRequest, IdentifyPermitReply>($"{worker._coordinatorUrl}/identify/permit", ask, worker._timings.RequestTimeout, ct).ConfigureAwait(false);
        }

        private void Answered()
        {
            if (Interlocked.Exchange(ref _local, 0) == 1)
                worker._logger.Log(LogLevel.Information, $"Worker {worker._processId}: a coordinator answers login permits again");
        }

        private void UseLocalSpacing(int shardId, string reason)
        {
            if (Interlocked.Exchange(ref _local, 1) == 0)
                worker._logger.Log(LogLevel.Information, $"Worker {worker._processId}: no coordinator gave a login permit ({reason}); shard {shardId} and the shards after it log in on this worker's own spacing until one does");
        }

        public void ReportSent(int shardId)
        {
            if (!_permitted.TryRemove(shardId, out _)) return;
            _ = ReportAsync(shardId);
        }

        private async Task ReportAsync(int shardId)
        {
            try
            {
                IdentifySentRequest sent = new(worker._processId, worker._instance, shardId);
                if (worker.HostedCoordinatorHere() is { } hosted)
                {
                    hosted.NoteIdentifySent(sent);
                    return;
                }
                await worker._client.PostAsync($"{worker._coordinatorUrl}/identify/sent", sent, worker._timings.RequestTimeout, worker._cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                worker._logger.Log(LogLevel.Debug, $"Worker {worker._processId}: couldn't tell the coordinator shard {shardId} logged in: {ex.Message}");
            }
        }
    }

    /// <summary>The temporary coordinator this process hosts, when it is the one this worker reports to; null otherwise.</summary>
    internal ShardCoordinator? HostedCoordinatorHere()
        => _hosted is { IsActive: true } hosted && string.Equals(_coordinatorUrl, _workerUrl, StringComparison.OrdinalIgnoreCase) ? hosted : null;

    /// <summary>True while a coordinator has accepted this worker's heartbeat within <see cref="ClusterTimings.SearchAfter"/>.</summary>
    internal bool CoordinatorIsAnswering()
    {
        long last = Interlocked.Read(ref _lastAccepted);
        return last != 0 && Stopwatch.GetElapsedTime(last) < _timings.SearchAfter;
    }
}
