using SimpleDiscordNet.Core;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the round-4 review of the sharding code.</summary>
public class Stage4LoadBalancerTests
{
    private static PeerNode Worker(string id, double cpu, int[] shards, int? maxShards = null)
    {
        PeerNode peer = new(id, $"http://{id}");
        lock (peer.ShardsLock) peer.AssignedShards.AddRange(shards);
        peer.RecordHeartbeat(shards, 6, new WorkerMetrics(cpu, 0, []));
        peer.MaxShards = maxShards;
        return peer;
    }

    [Fact]
    public void Two_busy_workers_one_target_with_one_free_slot_move_only_one_shard()
    {
        PeerNode busy1 = Worker("busy1", 0.9, [0, 1]);
        PeerNode busy2 = Worker("busy2", 0.9, [2, 3]);
        PeerNode idle = Worker("idle", 0.1, [4], maxShards: 2); // one free slot

        List<ShardMigrationRequest> moves = LoadBalancer.FindMoves([busy1, busy2, idle], 6, TimeSpan.FromMinutes(1));

        Assert.True(1 + moves.Count(m => m.ToNode == "idle") <= idle.MaxShards, "the target was pushed past its shard limit");
        Assert.Single(moves);
        Assert.Equal("idle", moves[0].ToNode);
    }

    [Fact]
    public void A_target_is_not_pushed_past_the_even_share_cap_either()
    {
        // 6 shards on 3 workers: the cap is 3 (2 rounded up, plus one). The idle worker has 2 shards and room for one more.
        PeerNode busy1 = Worker("busy1", 0.9, [0, 1]);
        PeerNode busy2 = Worker("busy2", 0.9, [2, 3]);
        PeerNode idle = Worker("idle", 0.1, [4, 5]);

        List<ShardMigrationRequest> moves = LoadBalancer.FindMoves([busy1, busy2, idle], 6, TimeSpan.FromMinutes(1));

        Assert.Equal(3, LoadBalancer.MaxShardsPerWorker(6, 3));
        Assert.Single(moves);
        Assert.True(2 + moves.Count(m => m.ToNode == "idle") <= LoadBalancer.MaxShardsPerWorker(6, 3));
    }

    [Fact]
    public void Targets_with_room_are_all_used_and_none_is_filled_twice()
    {
        PeerNode busy1 = Worker("busy1", 0.9, [0, 1, 2]);
        PeerNode busy2 = Worker("busy2", 0.9, [3, 4, 5]);
        PeerNode idle1 = Worker("idle1", 0.1, [6], maxShards: 2);
        PeerNode idle2 = Worker("idle2", 0.2, [7], maxShards: 2);

        List<ShardMigrationRequest> moves = LoadBalancer.FindMoves([busy1, busy2, idle1, idle2], 8, TimeSpan.FromMinutes(1));

        Assert.Equal(2, moves.Count);
        Assert.Equal(["idle1", "idle2"], moves.Select(m => m.ToNode).Order());
    }
}

/// <summary>A shard start stopped on purpose is not a connection fault.</summary>
public class Stage4ShardStartTests
{
    [Fact]
    public async Task A_cancelled_start_is_not_logged_as_a_connection_failure_and_leaves_the_shard_disconnected()
    {
        TcpListener silent = new(IPAddress.Loopback, 0);
        silent.Start(); // open and silent: the connect hangs until it is cancelled
        try
        {
            int port = ((IPEndPoint)silent.LocalEndpoint).Port;
            NativeLogger logger = new(LogLevel.Debug);
            List<(LogLevel Level, string Message)> lines = [];
            logger.Logged += (_, m) => { lock (lines) lines.Add((m.Level, m.Message)); };
            DiscordAddresses addresses = DiscordAddresses.Resolve(null, $"ws://127.0.0.1:{port}/", useProxy: false);
            using Shard shard = new(0, 1, new ProtectedToken("token"), DiscordIntents.Guilds, Json.Options, logger, addresses: addresses);
            using CancellationTokenSource cts = new();
            Task connecting = shard.ConnectAsync(cts.Token);

            // Cancelled once the shard has begun connecting: the line is logged just before the connect starts (Shard.cs), so
            // the cancel may come before the connect itself; every order ends in the same cancelled catch
            await Cluster.WaitUntilAsync(() => { lock (lines) return lines.Any(l => l.Message.Contains("Connecting to Discord gateway", StringComparison.Ordinal)); },
                TimeSpan.FromSeconds(10), () => "the shard never started connecting");
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(ShardStatus.Disconnected, shard.Status);
            lock (lines)
            {
                Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Warning);
                Assert.DoesNotContain(lines, l => l.Message.Contains("Connection failed", StringComparison.Ordinal));
            }
        }
        finally
        {
            silent.Stop();
        }
    }
}
