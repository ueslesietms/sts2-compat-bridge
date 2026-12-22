// 网络反序列化容错补丁（联机兼容桥的安全网）。
// 解决的问题：多人联机时，任一端若收到无法解析、未知类型或版本不匹配的网络包，
// NetMessageBus.TryDeserializeMessage 或 BaseLib 自定义消息 wrapper 的 Deserialize 会抛异常，
// 异常若继续上抛会打断整局游戏。本文件用 Harmony finalizer 吞掉这些异常并丢弃坏包（限频打日志），
// 同时反射给 BaseLib 的 CustomMessageWrapper / CustomTargetedMessageWrapper 补安全补丁（清空半解析的
// Message、跳过对已丢弃消息的处理），并在游戏网络初始化/握手成功等时机做延迟初始化（幂等）。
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

// 给 NetMessageBus.TryDeserializeMessage 挂 finalizer：反序列化失败时不抛出异常，
// 而是把坏包当作「丢弃」处理，保证网络消息循环不被单个坏包打断。
[HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage))]
internal static class NetMessageBusTryDeserializeSafetyPatch
{
    // 按异常类型计数，只在前 5 次打警告，避免连续坏包刷爆日志。
    private static readonly ConcurrentDictionary<Type, int> SeenExceptions = new();

    // Finalizer 在原方法抛异常时执行；返回 null 表示吞掉异常，返回原异常则继续上抛。
    [HarmonyFinalizer]
    private static Exception? Finalizer(Exception? __exception)
    {
        if (__exception == null)
        {
            return null;
        }
        try
        {
            // 收到坏包时顺带尝试初始化 BaseLib 补丁：防止首次反序列化早于挂钩时机。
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
            // 容错补丁自身绝不能抛异常，否则会反过来打断游戏。
        }
        // 无论如何都返回 null：异常已记录，包被丢弃。
        return null;
    }
}

// BaseLib 自定义消息 wrapper 的安全补丁集合。
// 用反射而非直接引用，是因为 BaseLib 是可选依赖且加载顺序不确定：
// 只有检测到 BaseLib 程序集已加载时才对其类型打补丁；补丁逻辑针对
// CustomMessageWrapper / CustomTargetedMessageWrapper 的 Deserialize 和 HandleCustomMessage。
internal static class BaseLibCustomMessageSafety
{
    private const string BaseLibAssemblyName = "BaseLib";

    // 一次初始化的互斥锁与完成标记：_completed 仅在两个 wrapper 都处理过后置位。
    private static readonly object Lock = new();
    private static bool _completed;
    private static Harmony? _harmony;
    // 已尝试处理过的 wrapper 全名（包括类型缺失/补丁失败的情况），避免重复补丁或重复告警。
    private static readonly HashSet<string> HandledWrappers = new(StringComparer.Ordinal);
    // 同一类告警只打一次（按 key 去重）。
    private static readonly ConcurrentDictionary<string, byte> WarnedOnce = new(StringComparer.Ordinal);
    // 缓存每个 wrapper 类型上的 Message 字段反射结果；缓存 null 表示确实没有该字段。
    private static readonly ConcurrentDictionary<Type, FieldInfo?> MessageFields = new();
    // 每个 wrapper 类型记录已告警过的未知消息 key（HashSet 非线程安全，访问需持锁）。
    private static readonly Dictionary<Type, HashSet<int>> UnknownKeys = new();
    // 非 KeyNotFound 异常按「wrapper 类型 + 异常类型」计数，只打前 5 次。
    private static readonly ConcurrentDictionary<string, int> OtherExceptionCounts = new(StringComparer.Ordinal);

    // 预先取好 MethodInfo，作为 HarmonyMethod 反复用于不同 wrapper 的方法。
    private static readonly MethodInfo FinalizerMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(DeserializeFinalizer), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static readonly MethodInfo PrefixMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(HandleCustomMessagePrefix), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    // 幂等初始化：查找已加载的 BaseLib 并给两个 wrapper 打补丁，可在多处时机反复调用。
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
                    // BaseLib 尚未加载：不置 _completed，等后续时机重试。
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

    // 只在已加载程序集里按简单名查找 BaseLib；动态程序集等调用 GetName 可能抛异常，逐个吞掉。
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

    // 对一个 wrapper 类型打补丁：Deserialize 挂 finalizer，静态方法 HandleCustomMessage 挂 prefix。
    // 返回 true 表示「已处理」（包括类型/方法缺失或补丁失败），保证不会无限重试。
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

            // 用参数类型 PacketReader 精确定位 Deserialize(PacketReader) 重载，避免匹配到其他重载。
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

            // HandleCustomMessage 是静态方法，prefix 用来拦截「Message 已被清空」的 wrapper。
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

    // BaseLib wrapper.Deserialize 的 finalizer：吞掉反序列化异常，并清理半解析状态。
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
                // 关键：反序列化中途失败可能已在 wrapper 上留下部分/旧 Message，
                // 后续若被当成有效消息处理会出错（甚至空引用），因此立即清空。
                ClearMessage(__instance);
            }

            // KeyNotFoundException 通常是收到了本地未注册的自定义消息 key（对端装了不同 mod / 版本）。
            if (__exception is KeyNotFoundException)
            {
                bool gotKey = false;
                int key = 0;
                // wrapper 的 Deserialize 参数应为 PacketReader，从中回看已读取的 32 位 key 以便日志定位。
                if (__args != null && __args.Length > 0 && __args[0] is PacketReader reader)
                {
                    try
                    {
                        // 字典查表前刚读过 32 位 key，读取指针已前进 32 位，
                        // 所以往回退 32 位就是 key 在缓冲区中的位偏移；-32 为负时 TryPeekInt32 会返回 false。
                        gotKey = TryPeekInt32(reader, reader.BitPosition - 32, out key);
                    }
                    catch
                    {
                        gotKey = false;
                    }
                }

                bool logNow;
                // 按 wrapper 类型分别去重未知 key，同一未知 key 只告警一次；
                // 读不到 key 时用 int.MinValue 作哨兵，同一 wrapper 的「不可读」只告警一次。
                // 无法拿到实例时退化为用本类类型作为键，保证锁内字典仍有有效 key。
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
                // 其他异常（数据截断、格式错误等）按类型计数，前 5 次打警告。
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
        // 返回 null 吞掉异常，坏消息被丢弃而不中断网络处理。
        return null;
    }

    // BaseLib HandleCustomMessage 的 prefix：__0 是 wrapper 实例。
    // 若 wrapper 为空或 Message 已被清空/未成功反序列化，返回 false 跳过原方法，避免处理空消息；
    // 反射异常时返回 true（放行原方法），不因补丁自身问题破坏正常流程。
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
                // 找不到 Message 字段时无法判断，保守放行。
                return true;
            }
            // 仅当 Message 非空时才允许原方法继续处理。
            return field.GetValue(__0) != null;
        }
        catch
        {
            return true;
        }
    }

    // 反射把 wrapper 的 Message 字段置空，清掉反序列化失败留下的残留引用。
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

    // 查找 wrapper 上的 Message 字段（不区分 public/private），结果由调用方缓存。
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

    // 从 PacketReader 底层缓冲区按任意位偏移读取一个 32 位小端整数（不移动读取指针）。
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
            // 32 位数据按位偏移不对齐时可能横跨 5 个字节，对齐时只需 4 个。
            int bytesNeeded = startBit == 0 ? 4 : 5;
            // 越界检查：避免读取缓冲区范围外的字节。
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
            // 网络协议里 key 按位读写，这里保留原始位模式按有符号 int 还原。
            value = unchecked((int)v);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 同 key 只记录一次警告，内部吞掉日志异常以免影响容错流程。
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

// MessageTypes.Initialize 之后挂 postfix：此时游戏消息体系与相关类型已初始化，
// 尝试反射查找并补丁 BaseLib 自定义消息 wrapper（幂等，找不到会在后续时机重试）。
[HarmonyPatch(typeof(MessageTypes), nameof(MessageTypes.Initialize))]
internal static class NetworkSafetyMessageTypesInitializePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}

// 主机握手成功后的 postfix：再次尝试初始化 BaseLib 安全补丁，覆盖 BaseLib 延迟加载的情况。
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
internal static class NetworkSafetyHostHandshakePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}

// 客户端握手成功后的 postfix：同样作为延迟初始化的重试时机。
[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
internal static class NetworkSafetyClientHandshakePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}
