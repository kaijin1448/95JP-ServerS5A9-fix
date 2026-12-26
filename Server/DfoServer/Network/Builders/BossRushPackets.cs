using System.Buffers.Binary;
using System.Collections.Immutable;
using DfoServer.Game.Dungeons;

namespace DfoServer.Network.Builders;

internal static class BossRushPackets
{
    public const byte ResultPlaceholder = 1;

    public static byte[] Data(byte rank, int score, int remainMilliseconds)
    {
        if (rank > 4 || remainMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(rank));
        byte[] body = new byte[9];
        body[0] = rank;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(1), score);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(5), remainMilliseconds);
        return body;
    }

    public static byte[] Timeout(int seconds)
    {
        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        byte[] body = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(body, seconds);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), 1);
        return body;
    }

    public static byte[] DungeonInfo(ImmutableArray<BossRushRoomInfo> rooms)
    {
        if (rooms.IsDefaultOrEmpty) throw new InvalidDataException("BossRush 房间名单为空");
        byte[] body = new byte[4 + 9 * rooms.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, rooms.Length);
        for (int i = 0; i < rooms.Length; i++)
        {
            if (rooms[i].MonsterId < 0 || rooms[i].SoulType > 2) throw new InvalidDataException("BossRush 房间名单非法");
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4 + i * 9), rooms[i].MonsterId);
            body[8 + i * 9] = rooms[i].SoulType;
        }
        return body;
    }

    // 1489 正文：u8 占位1 + u8 rank + i32 score + u8 条数 + 条数×(i32 itemId, i32 count)。
    // 客户端结果页 4 个段位槽按 1..rank（C/B/A/S）位置读取，itemId=-1 为空槽占位。
    public static byte[] Result(byte rank, int score, ImmutableArray<BossRushResultLine> rewards = default)
    {
        if (rank > 4) throw new ArgumentOutOfRangeException(nameof(rank));
        int count = rewards.IsDefault ? 0 : rewards.Length;
        if (count > 4) throw new ArgumentOutOfRangeException(nameof(rewards));
        byte[] body = new byte[7 + 8 * count];
        body[0] = ResultPlaceholder;
        body[1] = rank;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(2), score);
        body[6] = (byte)count;
        for (int index = 0; index < count; index++)
        {
            var line = rewards[index];
            if (line.IsEmpty ? line.Count != 0 : line.ItemId <= 0 || line.Count <= 0)
                throw new ArgumentOutOfRangeException(nameof(rewards));
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(7 + 8 * index), line.ItemId);
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(11 + 8 * index), line.Count);
        }
        return body;
    }
}
