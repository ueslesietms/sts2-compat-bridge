using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2CompatBridge.Patches;

[HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage))]
internal static class NetMessageBusTryDeserializeSafetyPatch
{
    private static readonly ConcurrentDictionary<Type, int> SeenExceptions = new();

    [HarmonyFinalizer]
    private static Exception? Finalizer(Exception? __exception)
    {
        if (__exception == null)
        {
            return null;
        }
        try
        {
            BaseLibCustomMessageSafety.EnsureInitialized();
            Type type = __exception.GetType();
            int count = SeenExceptions.AddOrUpdate(type, 1, (_, v) => v + 1);
            if (count <= 5)
            {
                Log.Warn($"[{BridgeSession.ModId}] NetMessageBus.TryDeserializeMessage failed ({type.Name}: {__exception.Message}); dropping packet (occurrence {count} for this exception type)");
            }
        }
        catch
        {
        }
        return null;
    }
}

internal static class BaseLibCustomMessageSafety
{
    private const string BaseLibAssemblyName = "BaseLib";

    private static readonly object Lock = new();
    private static bool _completed;
    private static Harmony? _harmony;
    private static readonly HashSet<string> HandledWrappers = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> WarnedOnce = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, FieldInfo?> MessageFields = new();
    private static readonly Dictionary<Type, HashSet<int>> UnknownKeys = new();
    private static readonly ConcurrentDictionary<string, int> OtherExceptionCounts = new(StringComparer.Ordinal);

    private static readonly MethodInfo FinalizerMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(DeserializeFinalizer), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static readonly MethodInfo PrefixMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(HandleCustomMessagePrefix), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    public static void EnsureInitialized()
    {
        lock (Lock)
        {
            if (_completed)
            {
                return;
            }
            try
            {
                Assembly? asm = FindBaseLibAssembly();
                if (asm == null)
                {
                    return;
                }
                _harmony ??= new Harmony(BridgeSession.ModId + ".cmw");
                bool ok1 = PatchWrapper(asm, "BaseLib.Abstracts.CustomMessageWrapper");
                bool ok2 = PatchWrapper(asm, "BaseLib.Abstracts.CustomTargetedMessageWrapper");
                if (ok1 && ok2)
                {
                    _completed = true;
                }
            }
            catch (Exception e)
            {
                LogWarnOnce("ensure:" + e.GetType().Name, $"[{BridgeSession.ModId}] NetworkSafety BaseLib patching failed: {e}");
            }
        }
    }

    private static Assembly? FindBaseLibAssembly()
    {
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (asm != null && asm.GetName().Name == BaseLibAssemblyName)
                    {
                        return asm;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool PatchWrapper(Assembly asm, string fullName)
    {
        if (HandledWrappers.Contains(fullName))
        {
            return true;
        }
        try
        {
            Type? type = asm.GetType(fullName, throwOnError: false);
            if (type == null)
            {
                LogWarnOnce("type:" + fullName, $"[{BridgeSession.ModId}] BaseLib wrapper type {fullName} not found; skipping");
                HandledWrappers.Add(fullName);
                return true;
            }

            MethodInfo? deserialize = type.GetMethod(
                "Deserialize",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(PacketReader) },
                modifiers: null);
            if (deserialize == null)
            {
                LogWarnOnce("deser:" + fullName, $"[{BridgeSession.ModId}] BaseLib {fullName}.Deserialize(PacketReader) not found; skipping");
                HandledWrappers.Add(fullName);
                return true;
            }

            _harmony!.Patch(deserialize, finalizer: new HarmonyMethod(FinalizerMethod));

            MethodInfo? handle = type.GetMethod("HandleCustomMessage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (handle == null)
            {
                LogWarnOnce("handle:" + fullName, $"[{BridgeSession.ModId}] BaseLib {fullName}.HandleCustomMessage not found; skipping prefix");
            }
            else
            {
                _harmony.Patch(handle, prefix: new HarmonyMethod(PrefixMethod));
            }

            HandledWrappers.Add(fullName);
            return true;
        }
        catch (Exception e)
        {
            LogWarnOnce("patch:" + fullName + ":" + e.GetType().Name, $"[{BridgeSession.ModId}] BaseLib wrapper {fullName} patching failed: {e}");
            HandledWrappers.Add(fullName);
            return true;
        }
    }

    public static Exception? DeserializeFinalizer(Exception? __exception, object? __instance, object[]? __args)
    {
        if (__exception == null)
        {
            return null;
        }
        try
        {
            string wrapperName = "CustomMessageWrapper";
            if (__instance != null)
            {
                try
                {
                    wrapperName = __instance.GetType().Name;
                }
                catch
                {
                }
                ClearMessage(__instance);
            }

            if (__exception is KeyNotFoundException)
            {
                bool gotKey = false;
                int key = 0;
                if (__args != null && __args.Length > 0 && __args[0] is PacketReader reader)
                {
                    try
                    {
                        gotKey = TryPeekInt32(reader, reader.BitPosition - 32, out key);
                    }
                    catch
                    {
                        gotKey = false;
                    }
                }

                bool logNow;
                Type keyType = __instance?.GetType() ?? typeof(BaseLibCustomMessageSafety);
                lock (UnknownKeys)
                {
                    if (!UnknownKeys.TryGetValue(keyType, out HashSet<int>? set))
                    {
                        set = new HashSet<int>();
                        UnknownKeys[keyType] = set;
                    }
                    logNow = set.Add(gotKey ? key : int.MinValue);
                }
                if (logNow)
                {
                    if (gotKey)
                    {
                        Log.Warn($"[{BridgeSession.ModId}] BaseLib {wrapperName}: unknown custom message key {key}; dropping message ({__exception.Message})");
                    }
                    else
                    {
                        Log.Warn($"[{BridgeSession.ModId}] BaseLib {wrapperName}: unknown custom message key (unreadable); dropping message ({__exception.Message})");
                    }
                }
            }
            else
            {
                string id = wrapperName + ":" + __exception.GetType().Name;
                int count = OtherExceptionCounts.AddOrUpdate(id, 1, (_, v) => v + 1);
                if (count <= 5)
                {
                    Log.Warn($"[{BridgeSession.ModId}] BaseLib {wrapperName}.Deserialize failed ({__exception.GetType().Name}: {__exception.Message}); dropping message (occurrence {count})");
                }
            }
        }
        catch
        {
        }
        return null;
    }

    public static bool HandleCustomMessagePrefix(object? __0)
    {
        if (__0 == null)
        {
            return false;
        }
        try
        {
            FieldInfo? field = MessageFields.GetOrAdd(__0.GetType(), FindMessageField);
            if (field == null)
            {
                return true;
            }
            return field.GetValue(__0) != null;
        }
        catch
        {
            return true;
        }
    }

    private static void ClearMessage(object instance)
    {
        try
        {
            FieldInfo? field = MessageFields.GetOrAdd(instance.GetType(), FindMessageField);
            field?.SetValue(instance, null);
        }
        catch (Exception e)
        {
            LogWarnOnce("clear:" + e.GetType().Name, $"[{BridgeSession.ModId}] BaseLib wrapper Message field clear failed: {e}");
        }
    }

    private static FieldInfo? FindMessageField(Type wrapperType)
    {
        try
        {
            return wrapperType.GetField("Message", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch (Exception e)
        {
            LogWarnOnce("field:" + wrapperType.FullName + ":" + e.GetType().Name, $"[{BridgeSession.ModId}] BaseLib wrapper {wrapperType.FullName}.Message field lookup failed: {e}");
            return null;
        }
    }

    private static bool TryPeekInt32(PacketReader reader, int bitPosition, out int value)
    {
        value = 0;
        try
        {
            byte[]? buffer = reader.Buffer;
            if (buffer == null || bitPosition < 0)
            {
                return false;
            }
            int startByte = bitPosition >> 3;
            int startBit = bitPosition & 7;
            int bytesNeeded = startBit == 0 ? 4 : 5;
            if (startByte < 0 || startByte + bytesNeeded > buffer.Length)
            {
                return false;
            }
            ulong raw = 0;
            for (int i = 0; i < bytesNeeded; i++)
            {
                raw |= (ulong)buffer[startByte + i] << (8 * i);
            }
            uint v = (uint)((raw >> startBit) & 0xFFFFFFFFUL);
            value = unchecked((int)v);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void LogWarnOnce(string key, string message)
    {
        if (WarnedOnce.TryAdd(key, 0))
        {
            try
            {
                Log.Warn(message);
            }
            catch
            {
            }
        }
    }
}

[HarmonyPatch(typeof(MessageTypes), nameof(MessageTypes.Initialize))]
internal static class NetworkSafetyMessageTypesInitializePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
internal static class NetworkSafetyHostHandshakePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}

[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
internal static class NetworkSafetyClientHandshakePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}
