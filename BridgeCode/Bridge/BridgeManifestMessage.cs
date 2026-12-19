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
    public const int CurrentProtocolVersion = 2;

    public int protocolVersion;       // written first so peers can detect mismatches
    public ulong ownerId;             // original owner peer id (host relays with its own sender id)
    public List<string> characterIds; // "category.entry"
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
        int c = characterIds?.Count ?? 0;
        writer.WriteInt(c);
        for (int i = 0; i < c; i++)
        {
            writer.WriteString(characterIds![i]);
        }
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

    public void Deserialize(PacketReader reader)
    {
        protocolVersion = reader.ReadInt();
        ownerId = reader.ReadULong();
        int c = reader.ReadInt();
        characterIds = new List<string>(c);
        for (int i = 0; i < c; i++)
        {
            characterIds.Add(reader.ReadString());
        }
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
