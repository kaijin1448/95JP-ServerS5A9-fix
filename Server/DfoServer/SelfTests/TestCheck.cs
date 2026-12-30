namespace DfoServer.Testing;

internal static class TestCheck
{
    static int count;
    public static int Count => Volatile.Read(ref count);

    public static void That(bool condition, string message)
    {
        Interlocked.Increment(ref count);
        if (!condition)
            throw new InvalidOperationException("FAIL: " + message);
    }

    // 显式记录未执行子项；保留原控制台与退出行为，不能计作完整覆盖。
    public static void Skip(string code, string reason) => TcpTestReceipts.RecordSkip(code, reason);

    // 字节断言失败时带首个差异位置和两段十六进制，否则只剩一句「body (0,65)」无法定位。
    public static void Bytes(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected, string message)
    {
        if (actual.SequenceEqual(expected)) { That(true, message); return; }
        int shared = Math.Min(actual.Length, expected.Length), at = 0;
        while (at < shared && actual[at] == expected[at]) at++;
        That(false, $"{message} 首个差异偏移 {at}（实长 {actual.Length} / 期望 {expected.Length}）实际 {Hex(actual)} 期望 {Hex(expected)}");
    }

    static string Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(data[..Math.Min(data.Length, 96)]) + (data.Length > 96 ? "…" : "");

    public static void Reject<T>(Action action, string message = "") where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            That(true, message);
            return;
        }
        throw new InvalidOperationException("FAIL: expected " + typeof(T).Name + ": " + message);
    }
}
