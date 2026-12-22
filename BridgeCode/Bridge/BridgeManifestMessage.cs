// 本文件定义联机兼容桥的内容清单网络消息（BridgeManifestMessage）。
// 联机流程中的角色：每个 peer 握手成功后立刻广播一条清单，携带本机的角色列表、模组列表和扩展存档条目；
// 主机（ShouldBroadcast=true）会把客户端的清单转发给其他客户端，使每个 peer 都掌握全员的安装内容，
// 进而由 BridgeSession 计算交集并过滤不可用的角色/模组。
// 该消息是自定义的 INetMessage 实现，需要手写字节级 Serialize/Deserialize，协议版本变化时必须同步递增版本号。

using System.Collections.Generic;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2CompatBridge;

/// <summary>
/// Sent by every peer right after a successful handshake. ShouldBroadcast = true means
/// the host re-broadcasts a client's manifest to all other clients, so every peer ends up
/// knowing which characters/content every other peer has installed.
/// </summary>
public struct BridgeManifestMessage : INetMessage
{
    /// <summary>Bump whenever the wire layout of this message (or the content-filter protocol) changes.</summary>
    public const int CurrentProtocolVersion = 3;

    public int protocolVersion;       // written first so peers can detect mismatches
    public ulong ownerId;             // original owner peer id (host relays with its own sender id)
    public string playerName;         // display name of this peer (for "who has this mod")
    public List<string> characterIds; // "category.entry"
    public List<string> characterTitles;       // localized display name, parallel to characterIds
    public List<string> characterDescriptions; // localized character select description, parallel
    public List<string> characterModIds;       // owning mod id ("" for base game), parallel
    public List<string> characterModNames;     // owning mod display name, parallel
    public List<string> modIds;       // loaded mod manifest ids (for hint text)
    public List<string> extSaveEntries; // BaseLib extended-save entry ids ("HandlerKey|id")

    // 以下为游戏网络层消息元数据：
    // ShouldBroadcast：允许主机把该清单转发给其他客户端；
    // ShouldBuffer：后加入/重连的 peer 也能收到已缓存的清单；
    // Mode：走可靠传输，清单丢一条会导致内容过滤状态错误。
    public bool ShouldBroadcast => true;
    public bool ShouldBuffer => true;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;

    // 将清单按固定顺序写入字节流：协议版本、ownerId、玩家名，随后是角色列表（及其四条并行元数据列表）、
    // 模组列表、扩展存档条目。字段顺序即线上协议布局，必须与 Deserialize 严格对称。
    public void Serialize(PacketWriter writer)
    {
        writer.WriteInt(protocolVersion);
        writer.WriteULong(ownerId);
        writer.WriteString(playerName ?? string.Empty);
        // 先写角色 id 数量，再写每个 id；并行元数据列表都用同一个数量 c 作为回退长度，
        // 保证即使列表缺失或短于 id 列表，对方仍能按相同下标对齐读取。
        int c = characterIds?.Count ?? 0;
        writer.WriteInt(c);
        for (int i = 0; i < c; i++)
        {
            writer.WriteString(characterIds![i]);
        }
        WriteStringList(writer, characterTitles, c);
        WriteStringList(writer, characterDescriptions, c);
        WriteStringList(writer, characterModIds, c);
        WriteStringList(writer, characterModNames, c);
        int m = modIds?.Count ?? 0;
        writer.WriteInt(m);
        for (int i = 0; i < m; i++)
        {
            writer.WriteString(modIds![i]);
        }
        int e = extSaveEntries?.Count ?? 0;
        writer.WriteInt(e);
        for (int i = 0; i < e; i++)
        {
            writer.WriteString(extSaveEntries![i]);
        }
    }

    // 写入一条字符串列表；当 list 为 null 时用 fallbackCount 填充空串，
    // 避免并行数组长度不一致造成反序列化错位。
    private static void WriteStringList(PacketWriter writer, List<string>? list, int fallbackCount)
    {
        int n = list?.Count ?? fallbackCount;
        writer.WriteInt(n);
        for (int i = 0; i < n; i++)
        {
            writer.WriteString(i < (list?.Count ?? 0) ? (list![i] ?? string.Empty) : string.Empty);
        }
    }

    // 读取一条字符串列表；对声明的元素数量做合理性校验（负数或过大视为异常包），
    // 防止恶意/损坏消息触发超大内存分配。
    private static List<string> ReadStringList(PacketReader reader)
    {
        int n = reader.ReadInt();
        if (n < 0 || n > 100000)
        {
            n = 0;
        }
        List<string> list = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            list.Add(reader.ReadString());
        }
        return list;
    }

    // 按 Serialize 的字段顺序对称读取清单；字段布局必须与写入端保持一致。
    // 版本不匹配的检测由上层根据 protocolVersion 处理，这里只负责完整还原数据。
    public void Deserialize(PacketReader reader)
    {
        protocolVersion = reader.ReadInt();
        ownerId = reader.ReadULong();
        playerName = reader.ReadString();
        int c = reader.ReadInt();
        characterIds = new List<string>(c);
        for (int i = 0; i < c; i++)
        {
            characterIds.Add(reader.ReadString());
        }
        characterTitles = ReadStringList(reader);
        characterDescriptions = ReadStringList(reader);
        characterModIds = ReadStringList(reader);
        characterModNames = ReadStringList(reader);
        int m = reader.ReadInt();
        modIds = new List<string>(m);
        for (int i = 0; i < m; i++)
        {
            modIds.Add(reader.ReadString());
        }
        int e = reader.ReadInt();
        extSaveEntries = new List<string>(e);
        for (int i = 0; i < e; i++)
        {
            extSaveEntries.Add(reader.ReadString());
        }
    }
}
