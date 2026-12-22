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

    public bool ShouldBroadcast => true;
    public bool ShouldBuffer => true;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteInt(protocolVersion);
        writer.WriteULong(ownerId);
        writer.WriteString(playerName ?? string.Empty);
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

    private static void WriteStringList(PacketWriter writer, List<string>? list, int fallbackCount)
    {
        int n = list?.Count ?? fallbackCount;
        writer.WriteInt(n);
        for (int i = 0; i < n; i++)
        {
            writer.WriteString(i < (list?.Count ?? 0) ? (list![i] ?? string.Empty) : string.Empty);
        }
    }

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
