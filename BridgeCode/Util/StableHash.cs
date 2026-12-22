namespace Sts2CompatBridge;

/// <summary>
/// Deterministic 32-bit string hashing used for net-id addressing.
/// Must be identical across every peer / process / runtime version.
/// </summary>
public static class StableHash
{
    /// <summary>FNV-1a 32-bit over UTF-8 bytes. `kind` separates id namespaces.</summary>
    // 解决的问题：string.GetHashCode() 在不同 .NET 进程/运行时中随机化或可能变化，
    // 不能用于联机双方必须一致的 net ID。这里手写固定 FNV-1a 32 位算法，保证跨进程/跨版本结果恒定。
    // kind 作为命名空间前缀，name 按 UTF-8 字节哈希；kind 只取字节（char 转 byte，kind 均为 ASCII 短串）。
    public static int Hash(string kind, string name)
    {
        // FNV-1a 32 位常量：offset basis 与素数乘子。
        const uint offset = 2166136261u;
        const uint prime = 16777619u;
        uint h = offset;
        foreach (char c in kind)
        {
            h ^= (byte)c;
            h *= prime;
        }
        // 用 ':' 分隔 kind 与 name，避免 ("ab","c") 与 ("a","bc") 哈希相同。
        h ^= (byte)':';
        h *= prime;
        // name 必须按 UTF-8 字节而非 UTF-16 char 哈希，确保算法定义与平台/编码无关。
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(name))
        {
            h ^= b;
            h *= prime;
        }
        // 无符号 32 位结果按位重解释为 int（网络传输与游戏的 int net ID 字段兼容）。
        return unchecked((int)h);
    }
}
