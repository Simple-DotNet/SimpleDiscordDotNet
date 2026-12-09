using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Gateway;

internal sealed class Identify
{
    public int op { get; set; } = 2; // Identify opcode
    public IdentifyPayload d { get; set; } = new();
}

internal sealed class IdentifyPayload
{
    public string token { get; set; } = string.Empty;
    public IdentifyConnectionProperties properties { get; set; } = new();
    public int intents { get; set; }
    public int[]? shard { get; set; }

    // The presence the session starts with: the last one the bot asked for on this connection, left out when none
    public JsonElement? presence { get; set; }

    // The member chunk codec this client understands, for a host that keeps guild data. Discord ignores it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentifySdn? sdn { get; set; }
}

internal sealed class IdentifySdn
{
    /// <summary>1 = binary columnar member chunks; absent or 0 = JSON chunks only.</summary>
    [JsonPropertyName("memberCodec")]
    public int memberCodec { get; set; }
}

internal sealed class IdentifyConnectionProperties
{
    public string os { get; set; } = Environment.OSVersion.Platform.ToString();
    public string browser { get; set; } = "SimpleDiscordNet";
    public string device { get; set; } = "SimpleDiscordNet";
}

internal sealed class Heartbeat
{
    public int op { get; set; } = 1; // Heartbeat opcode

    // Discord expects d to be present, and null until the first sequence number arrives
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? d { get; set; }
}

internal sealed class Resume
{
    public int op { get; set; } = 6; // Resume opcode
    public ResumePayload d { get; set; } = new();
}

internal sealed class ResumePayload
{
    public string token { get; set; } = string.Empty;
    public string session_id { get; set; } = string.Empty;
    public long seq { get; set; }
}

internal sealed class RequestGuildMembers
{
    public int op { get; set; } = 8; // Request Guild Members opcode
    public RequestGuildMembersPayload d { get; set; } = new();
}

internal sealed class RequestGuildMembersPayload
{
    public string guild_id { get; set; } = string.Empty;
    public string query { get; set; } = string.Empty; // empty string = all members
    public int limit { get; set; } = 0; // 0 = all members
    public string? nonce { get; set; } // echoed in every GUILD_MEMBERS_CHUNK of this request; Discord allows up to 32 bytes
}

internal sealed class GatewayPayload
{
    public int op { get; set; }
    public string? t { get; set; }
    public long? s { get; set; }
    public JsonElement d { get; set; }
}

internal sealed class UpdatePresence
{
    public int op { get; set; } = 3;
    public UpdatePresencePayload d { get; set; } = new();
}

internal sealed class UpdatePresencePayload
{
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? since { get; set; }
    // Listed without "?" in Discord's presence update object, so always written: an empty array when there are none
    public BotActivity[] activities { get; set; } = [];
    public string status { get; set; } = "online";
    public bool afk { get; set; }
}

public sealed class BotActivity
{
    public string name { get; set; } = string.Empty;
    public int type { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? url { get; set; }

    public BotActivity() { }

    public BotActivity(string name, ActivityType type, string? url = null)
    {
        this.name = name;
        this.type = (int)type;
        this.url = url;
    }

    public static BotActivity Game(string name) => new() { name = name, type = (int)ActivityType.Game };
    public static BotActivity Watching(string name) => new() { name = name, type = (int)ActivityType.Watching };
    public static BotActivity Listening(string name) => new() { name = name, type = (int)ActivityType.Listening };
    public static BotActivity Streaming(string name, string url) => new() { name = name, type = (int)ActivityType.Streaming, url = url };
    public static BotActivity Competing(string name) => new() { name = name, type = (int)ActivityType.Competing };
}

public enum PresenceStatus
{
    Online = 0,
    Idle = 1,
    DoNotDisturb = 2,
    Invisible = 3
}

public enum ActivityType
{
    Game = 0,
    Streaming = 1,
    Listening = 2,
    Watching = 3,
    /// <summary>
    /// Activity type 4 (Custom) is not settable by bots; Discord assigns this internally.
    /// </summary>
    Competing = 5
}
