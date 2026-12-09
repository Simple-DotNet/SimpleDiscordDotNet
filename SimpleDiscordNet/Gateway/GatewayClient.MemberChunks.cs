using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Gateway;

/// <summary>Reads a host's binary member chunk (see HostPayload.MemberChunk) into the same event a JSON chunk raises.</summary>
internal sealed partial class GatewayClient
{
    // kind, codec, version, flags, seq (u64), guild (u64), chunk index (u32), chunk count (u32), member count (u16), nonce length
    private const int MemberChunkHeaderBytes = 4 + 8 + 8 + 4 + 4 + 2 + 1;

    private void HandleMemberChunk(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < MemberChunkHeaderBytes) return;
        if (frame[0] != ColumnarJson.MemberChunkKind
            || frame[1] is not (ColumnarJson.CodecRaw or ColumnarJson.CodecColumnar)
            || frame[2] != ColumnarJson.Version) return;

        long seq = (long)BinaryPrimitives.ReadUInt64LittleEndian(frame[4..]);
        ulong guildId = BinaryPrimitives.ReadUInt64LittleEndian(frame[12..]);
        int chunkIndex = (int)BinaryPrimitives.ReadUInt32LittleEndian(frame[20..]);
        int chunkCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(frame[24..]);
        int declared = BinaryPrimitives.ReadUInt16LittleEndian(frame[28..]);
        int nonceLength = frame[30];
        int offset = 31;
        if (nonceLength > frame.Length - offset) return;
        string? nonce = nonceLength == 0 ? null : Encoding.UTF8.GetString(frame.Slice(offset, nonceLength));
        offset += nonceLength;
        ReadOnlySpan<byte> block = frame[offset..];

        Interlocked.Exchange(ref _seq, seq);
        MarkSessionReady();

        // Placeholder guild, replaced with the cached guild when the members are stored, as the JSON chunk does
        DiscordGuild guild = new() { Id = guildId, Name = string.Empty };
        DiscordMember[]? members;
        try
        {
            members = MemberChunkCodec.TryDecode(block, guild) ?? MemberChunkCodec.DecodeFallback(block, guild);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            RaiseError(new InvalidDataException($"The host's member chunk for server {guildId} couldn't be read.", ex));
            return;
        }
        if (members is null)
        {
            // A damaged chunk must not stop the receive loop; the load times out and the client asks again
            RaiseError(new InvalidDataException($"The host's member chunk for server {guildId} couldn't be read."));
            return;
        }
        if (declared != 0 && declared != members.Length)
        {
            RaiseError(new InvalidDataException(
                $"The host's member chunk for server {guildId} said {declared} members but held {members.Length}."));
        }

        GuildMembersChunk?.Invoke(this, new GuildMembersChunkEvent
        {
            GuildId = guildId,
            Members = members,
            ChunkIndex = chunkIndex,
            ChunkCount = chunkCount,
            Nonce = nonce,
        });
    }
}
