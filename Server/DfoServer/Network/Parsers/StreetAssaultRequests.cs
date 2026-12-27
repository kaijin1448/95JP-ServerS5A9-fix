using System.Buffers.Binary;

namespace DfoServer.Network.Parsers;

internal static class StreetAssaultRequests
{
    // §6.1 统计区不参与身份或资产判定。格式错误由入口丢弃，不抛协议异常。
    public static bool TryDeath(ReadOnlySpan<byte> body, out byte killer)
    {
        killer = body.Length == 17 ? body[0] : (byte)0;
        return body.Length == 17 && killer is 0 or 1 or byte.MaxValue;
    }

    public static bool IsStreet(ReadOnlySpan<byte> body) => body.Length >= 3 && body[2] is 4 or 13;

    // 4.1 只确定长度和模式。暂沿用 peer 头，10 末四字节不参与授权；11 暂按 0 拒绝、回显令牌接受。
    public static (ushort Target, byte Mode, uint Value) Parse(ReadOnlySpan<byte> body, bool response)
    {
        if (!IsStreet(body) || body.Length != (response ? 7 : 11)) throw new InvalidDataException("街头争霸请求格式错误");
        return (BinaryPrimitives.ReadUInt16LittleEndian(body), body[2], BinaryPrimitives.ReadUInt32LittleEndian(body[3..]));
    }
}
