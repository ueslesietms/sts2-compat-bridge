namespace Sts2CompatBridge;

/// <summary>
/// Deterministic 32-bit string hashing used for net-id addressing.
/// Must be identical across every peer / process / runtime version.
/// </summary>
public static class StableHash
{
    /// <summary>FNV-1a 32-bit over UTF-8 bytes. `kind` separates id namespaces.</summary>
    public static int Hash(string kind, string name)
    {
        const uint offset = 2166136261u;
        const uint prime = 16777619u;
        uint h = offset;
        foreach (char c in kind)
        {
            h ^= (byte)c;
            h *= prime;
        }
        h ^= (byte)':';
        h *= prime;
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(name))
        {
            h ^= b;
            h *= prime;
        }
        return unchecked((int)h);
    }
}
