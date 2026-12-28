using System.Buffers.Binary;

namespace DfoServer.Network.Parsers;

internal static class PvpPeerHandshake
{
    // 95JP CHECK_CONNECT 正文（0x036B0BE0 写、0x036B6F98 读）：席位 u8、模式 u8、线路 u8、角色号 u16 LE。
    const int ModeOffset = 1;
    readonly record struct CheckFields(byte Seat, byte Mode, byte Route, ushort Actor);

    // 调用方已经核验房间、成员令牌和真实席位。只改一个完整的无序 CHECK_CONNECT。
    internal static bool Normalize(Span<byte> wire, byte seat, ushort actor)
    {
        Span<byte> plain = stackalloc byte[5];
        if (!ReadInitial(wire, plain, out ushort uid) || uid != actor || wire[7] != seat) return false;
        plain[ModeOffset] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(wire[12..], GameFrame.Crc(plain));
        NativeGameplayRecords.Transform(plain, true);
        plain.CopyTo(wire[16..]);
        return true;
    }

    internal static ushort InitialActor(ReadOnlySpan<byte> wire) =>
        ReadInitial(wire, stackalloc byte[5], out ushort uid) ? uid : (ushort)0;

    // 同地址、同端口优先级的候选才用席位消歧。纯 ACK 不携带角色号。
    internal static bool TryArenaSource(ReadOnlySpan<byte> payload, out byte seat, out ushort actor)
    {
        if (payload.Length == 21 && payload[0] == 2)
        {
            seat = payload[7];
            actor = InitialActor(payload);
            return actor is not (0 or ushort.MaxValue);
        }
        return TryArenaRecords(payload, out var records, out seat, out actor) &&
            (actor != 0 || records.All(record => record.Kind == 0));
    }

    // 手动房和普通匹配都可能把 ACK、可靠记录和多条初查合在一个数据报内。
    // 先检查整包结构、席位与初查身份，避免只改写前半包。
    static bool TryArenaRecords(ReadOnlySpan<byte> payload, out NativeGameplayRecord[] records,
        out byte seat, out ushort actor)
    {
        records = [];
        seat = byte.MaxValue;
        actor = 0;
        if (payload.Length is < 8 or > NativeGameplayRecords.MaximumLength) return false;
        try { records = NativeGameplayRecords.Read(payload.ToArray()); }
        catch (InvalidDataException) { return false; }
        seat = records[0].SourceSlot;
        Span<byte> plain = stackalloc byte[5];
        foreach (var record in records)
        {
            if (record.SourceSlot != seat) return false;
            var wire = record.Wire.Span;
            if (record.Kind != 2 || wire.Length < 12 ||
                BinaryPrimitives.ReadUInt16LittleEndian(wire[10..]) != (ushort)UdpPacketType.CHECK_CONNECT) continue;
            if (!ReadCheck(wire, plain, out var check)) return false;
            if (check.Mode != 3) continue;
            if (check.Seat != seat || check.Actor is 0 or ushort.MaxValue || actor != 0 && actor != check.Actor) return false;
            actor = check.Actor;
        }
        return true;
    }

    internal static int NormalizeArenaBatch(Span<byte> payload, byte seat, ushort actor)
    {
        if (!TryArenaRecords(payload, out var records, out byte source, out ushort uid) ||
            source != seat || uid != actor) return 0;
        int offset = 0, rewritten = 0;
        foreach (var record in records)
        {
            if (Normalize(payload.Slice(offset, record.Wire.Length), seat, actor)) rewritten++;
            offset += record.Wire.Length;
        }
        return rewritten;
    }

    // 0x036B7062：接收模式 0 后沿同一线路回 1。检查的是转发后的正文，不把初查、ACK 或流量当作应答。
    internal static (byte Requests, byte Replies) RelayChecks(ReadOnlySpan<byte> payload, byte seat, ushort actor)
    {
        byte requests = 0, replies = 0;
        if (payload.Length == 21) Collect(payload);
        else if (payload.Length > 21 && TryArenaRecords(payload, out var records, out byte source, out _) && source == seat)
        {
            foreach (var record in records)
            {
                var wire = record.Wire.Span;
                if (record.Kind == 2 && wire.Length >= 12 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(wire[10..]) == (ushort)UdpPacketType.CHECK_CONNECT &&
                    !Collect(wire)) return default;
            }
        }
        return (requests, replies);

        bool Collect(ReadOnlySpan<byte> wire)
        {
            if (!ReadCheck(wire, stackalloc byte[5], out var check) || wire[7] != seat ||
                check.Seat != seat || check.Actor != actor || check.Route > 2 || check.Mode > 2) return false;
            if (check.Mode == 0) requests |= (byte)(1 << check.Route);
            if (check.Mode == 1) replies |= (byte)(1 << check.Route);
            return true;
        }
    }

    internal static byte? CheckMode(ReadOnlySpan<byte> wire) =>
        ReadCheck(wire, stackalloc byte[5], out var check) ? check.Mode : null;

    // 仅保留结构和校验结论；角色号、校验值及原始字节均不进入样本。
    internal record struct ManualProbe(int Bytes, byte? FirstKind)
    {
        public int Records;
        public string Stop = "end";
        public string Check = "none";
        public byte? DataKind;
        public ushort? Opcode;
        public byte? Transport;
        public int? CheckBytes;
        public byte? Mode;
    }

    // 复用绑定时的单次解析。截断尾部仍保留已读席位，混席仍按原规则回退。
    internal static bool TryManualHead(ReadOnlySpan<byte> payload, out byte seat, out ushort actor, out ManualProbe probe)
    {
        seat = byte.MaxValue;
        actor = 0;
        probe = new(payload.Length, !payload.IsEmpty && payload[0] is 0 or 1 or 2 or 8 ? payload[0] : null);
        int at = 0;
        Span<byte> plain = stackalloc byte[5];
        while (at < payload.Length)
        {
            int start = at;
            byte kind = payload[at++];
            int length;
            byte slot;
            if (kind == 0)
            {
                if (payload.Length - at < 7) { probe.Stop = "truncated"; break; }
                slot = payload[at];
                length = (payload[at + 5] >> 3) + 7;
            }
            else if (kind is 1 or 2 or 8)
            {
                if (payload.Length - at < 8) { probe.Stop = "truncated"; break; }
                int count = BinaryPrimitives.ReadUInt16LittleEndian(payload[(at + 4)..]);
                slot = payload[at + 6];
                length = 8 + count;
            }
            else { probe.Stop = "unknown-kind"; break; }
            if (slot > 7) { probe.Stop = "invalid-seat"; break; }
            if (payload.Length - at < length) { probe.Stop = "truncated"; break; }
            if (seat == byte.MaxValue) seat = slot;
            else if (seat != slot) { probe.Stop = "mixed-seats"; return false; }
            probe.Records++;
            at = start + 1 + length;
            if (kind == 0) continue;
            var wire = payload[start..at];
            probe.Transport = wire.Length > 9 ? wire[9] : null;
            ushort? opcode = wire.Length >= 12 ? BinaryPrimitives.ReadUInt16LittleEndian(wire[10..]) : null;
            if (opcode != (ushort)UdpPacketType.CHECK_CONNECT)
            {
                if (probe.DataKind is null)
                {
                    probe.Check = "no-check";
                    probe.DataKind = kind;
                    probe.Opcode = opcode < (ushort)UdpPacketType.END ? opcode : null;
                }
                continue;
            }
            // 优先保留决定绑定的初查；没有初查时记录最后一条 CHECK 的实际失败点。
            if (kind == 2 && ReadCheck(wire, plain, out var check))
            {
                if (check.Mode == 3 && check.Seat == slot)
                    actor = check.Actor;
                else if (actor != 0) continue;
                probe.Mode = check.Mode;
                probe.Check = check.Mode != 3 ? "non-initial" : check.Seat != slot ? "seat-mismatch" :
                    actor == 0 ? "zero-actor" : "initial";
            }
            else
            {
                if (actor != 0) continue;
                probe.Mode = null;
                probe.Check = kind != 2 ? "reliable-check" : wire.Length != 21 ? "bad-length" :
                    wire[0] != 2 || BinaryPrimitives.ReadUInt16LittleEndian(wire[5..]) != 12 || wire[7] > 7
                        ? "bad-header" : "bad-crc";
            }
            probe.DataKind = kind;
            probe.Opcode = opcode;
            probe.CheckBytes = wire.Length;
        }
        if (probe.Records != 0 && probe.Check == "none") probe.Check = "ack-only";
        return seat != byte.MaxValue;
    }

    static bool ReadInitial(ReadOnlySpan<byte> wire, Span<byte> plain, out ushort uid)
    {
        uid = 0;
        if (!ReadCheck(wire, plain, out var check) || check.Mode != 3 || check.Seat != wire[7]) return false;
        uid = check.Actor;
        return true;
    }

    static bool ReadCheck(ReadOnlySpan<byte> wire, Span<byte> plain, out CheckFields check)
    {
        check = default;
        // wire[9] 是外层标记，不是 CHECK_CONNECT 正文中的模式或线路。
        if (wire.Length != 21 || wire[0] != 2 || BinaryPrimitives.ReadUInt16LittleEndian(wire[5..]) != 12 ||
            wire[7] > 7 || BinaryPrimitives.ReadUInt16LittleEndian(wire[10..]) != (ushort)UdpPacketType.CHECK_CONNECT)
            return false;
        wire[16..].CopyTo(plain);
        NativeGameplayRecords.Transform(plain, false);
        if (GameFrame.Crc(plain) != BinaryPrimitives.ReadUInt32LittleEndian(wire[12..])) return false;
        check = new(plain[0], plain[ModeOffset], plain[2], BinaryPrimitives.ReadUInt16LittleEndian(plain[3..]));
        return true;
    }
}
