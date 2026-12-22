// 网络反序列化容错补丁（联机兼容桥的安全网）。
// 解决的问题：多人联机时，任一端若收到无法解析、未知类型或版本不匹配的网络包，
// NetMessageBus.TryDeserializeMessage 或 BaseLib 自定义消息 wrapper 的 Deserialize 会抛异常，
// 异常若继续上抛会打断整局游戏。本文件用 Harmony finalizer 吞掉这些异常并丢弃坏包（限频打日志），
// 同时反射给 BaseLib 的 CustomMessageWrapper / CustomTargetedMessageWrapper 补安全补丁（清空半解析的
// Message、跳过对已丢弃消息的处理），并在游戏网络初始化/握手成功等时机做延迟初始化（幂等）。
// Network deserialization fault-tolerance patches (safety net for the online compat bridge).
// Problem solved: in multiplayer, if either side receives an unparseable, unknown-type, or version-mismatched network packet,
// NetMessageBus.TryDeserializeMessage or BaseLib's custom message wrapper Deserialize throws; if the exception propagates it interrupts the whole game.
// This file uses Harmony finalizers to swallow these exceptions and drop bad packets (rate-limited logging),
// and also reflectively patches BaseLib's CustomMessageWrapper / CustomTargetedMessageWrapper (clearing a half-parsed
// Message, skipping processing of dropped messages), with lazy initialization (idempotent) at network init/handshake-succeeded points.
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
// Attach a finalizer to NetMessageBus.TryDeserializeMessage: on deserialization failure, do not throw,
// instead treat the bad packet as "dropped", ensuring a single bad packet cannot interrupt the network message loop.
[HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage))]
internal static class NetMessageBusTryDeserializeSafetyPatch
{
    // 按异常类型计数，只在前 5 次打警告，避免连续坏包刷爆日志。
    // Count by exception type and only warn for the first 5 times, avoiding log flooding from consecutive bad packets.
    private static readonly ConcurrentDictionary<Type, int> SeenExceptions = new();

    // Finalizer 在原方法抛异常时执行；返回 null 表示吞掉异常，返回原异常则继续上抛。
    // The finalizer runs when the original method throws; returning null swallows the exception, returning the original exception rethrows it.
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
            // When a bad packet arrives, also try initializing the BaseLib patches: prevents the first deserialization occurring before hooking.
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
            // Fault-tolerance patches themselves must never throw, or they would in turn interrupt the game.
        }
        // 无论如何都返回 null：异常已记录，包被丢弃。
        // Regardless, always return null: the exception is logged and the packet is dropped.
        return null;
    }
}

// BaseLib 自定义消息 wrapper 的安全补丁集合。
// 用反射而非直接引用，是因为 BaseLib 是可选依赖且加载顺序不确定：
// 只有检测到 BaseLib 程序集已加载时才对其类型打补丁；补丁逻辑针对
// CustomMessageWrapper / CustomTargetedMessageWrapper 的 Deserialize 和 HandleCustomMessage。
// Safety patch set for BaseLib custom message wrappers.
// Reflection is used instead of direct references because BaseLib is an optional dependency with uncertain load order:
// patch its types only when the BaseLib assembly is detected as loaded; patch logic targets
// CustomMessageWrapper / CustomTargetedMessageWrapper's Deserialize and HandleCustomMessage.
internal static class BaseLibCustomMessageSafety
{
    private const string BaseLibAssemblyName = "BaseLib";

    // 一次初始化的互斥锁与完成标记：_completed 仅在两个 wrapper 都处理过后置位。
    // Mutex and completion flag for one-time initialization: _completed is set only after both wrappers are handled.
    private static readonly object Lock = new();
    private static bool _completed;
    private static Harmony? _harmony;
    // 已尝试处理过的 wrapper 全名（包括类型缺失/补丁失败的情况），避免重复补丁或重复告警。
    // Full names of wrappers already attempted (including missing type/patch failure cases), avoiding duplicate patches or warnings.
    private static readonly HashSet<string> HandledWrappers = new(StringComparer.Ordinal);
    // 同一类告警只打一次（按 key 去重）。
    // Warn only once for the same kind of warning (deduplicated by key).
    private static readonly ConcurrentDictionary<string, byte> WarnedOnce = new(StringComparer.Ordinal);
    // 缓存每个 wrapper 类型上的 Message 字段反射结果；缓存 null 表示确实没有该字段。
    // Cache the reflection result for the Message field on each wrapper type; cached null means the field genuinely does not exist.
    private static readonly ConcurrentDictionary<Type, FieldInfo?> MessageFields = new();
    // 每个 wrapper 类型记录已告警过的未知消息 key（HashSet 非线程安全，访问需持锁）。
    // For each wrapper type, record unknown message keys already warned about (HashSet is not thread-safe; accesses must hold the lock).
    private static readonly Dictionary<Type, HashSet<int>> UnknownKeys = new();
    // 非 KeyNotFound 异常按「wrapper 类型 + 异常类型」计数，只打前 5 次。
    // Non-KeyNotFound exceptions are counted by "wrapper type + exception type" and warn only for the first 5 times.
    private static readonly ConcurrentDictionary<string, int> OtherExceptionCounts = new(StringComparer.Ordinal);

    // 预先取好 MethodInfo，作为 HarmonyMethod 反复用于不同 wrapper 的方法。
    // Pre-fetch MethodInfo to reuse as HarmonyMethod for methods on different wrappers.
    private static readonly MethodInfo FinalizerMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(DeserializeFinalizer), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static readonly MethodInfo PrefixMethod =
        typeof(BaseLibCustomMessageSafety).GetMethod(nameof(HandleCustomMessagePrefix), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    // 幂等初始化：查找已加载的 BaseLib 并给两个 wrapper 打补丁，可在多处时机反复调用。
    // Idempotent initialization: find the loaded BaseLib and patch both wrappers; safe to call repeatedly at multiple points.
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
                    // BaseLib not loaded yet: leave _completed unset and retry at later opportunities.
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
    // Search only loaded assemblies for BaseLib by simple name; GetName on dynamic assemblies etc. may throw, swallow per-assembly.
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
    // Patch one wrapper type: attach a finalizer to Deserialize and a prefix to the static method HandleCustomMessage.
    // Returning true means "handled" (including missing type/method or patch failure), ensuring no infinite retries.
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
            // Locate the Deserialize(PacketReader) overload precisely by parameter type PacketReader, avoiding other overloads.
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
            // HandleCustomMessage is a static method; the prefix intercepts wrappers whose "Message has been cleared".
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
    // Finalizer for BaseLib wrapper.Deserialize: swallow deserialization exceptions and clear half-parsed state.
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
                // Key point: a mid-deserialization failure may leave a partial/stale Message on the wrapper;
                // treating it as a valid message later would fail (or even null-ref), so clear it immediately.
                ClearMessage(__instance);
            }

            // KeyNotFoundException 通常是收到了本地未注册的自定义消息 key（对端装了不同 mod / 版本）。
            // KeyNotFoundException usually means receiving a custom message key not registered locally (peer has different mods / version).
            if (__exception is KeyNotFoundException)
            {
                bool gotKey = false;
                int key = 0;
                // wrapper 的 Deserialize 参数应为 PacketReader，从中回看已读取的 32 位 key 以便日志定位。
                // The wrapper's Deserialize parameter should be a PacketReader; peek back at the already-read 32-bit key for logging identification.
                if (__args != null && __args.Length > 0 && __args[0] is PacketReader reader)
                {
                    try
                    {
                        // 字典查表前刚读过 32 位 key，读取指针已前进 32 位，
                        // 所以往回退 32 位就是 key 在缓冲区中的位偏移；-32 为负时 TryPeekInt32 会返回 false。
                        // The 32-bit key was just read before the dictionary lookup, so the read position has advanced 32 bits;
                        // stepping back 32 bits gives the key's bit offset in the buffer; if -32 is negative, TryPeekInt32 returns false.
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
                // Deduplicate unknown keys per wrapper type; the same unknown key warns only once;
                // when the key can't be read, use int.MinValue as a sentinel so "unreadable" warns only once per wrapper.
                // If the instance is unavailable, fall back to this class's type as key, ensuring a valid key inside the locked dictionary.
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
                // Other exceptions (truncated data, format errors, etc.) are counted by type and warn for the first 5 times.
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
        // Return null to swallow the exception; the bad message is dropped without interrupting network processing.
        return null;
    }

    // BaseLib HandleCustomMessage 的 prefix：__0 是 wrapper 实例。
    // 若 wrapper 为空或 Message 已被清空/未成功反序列化，返回 false 跳过原方法，避免处理空消息；
    // 反射异常时返回 true（放行原方法），不因补丁自身问题破坏正常流程。
    // Prefix for BaseLib HandleCustomMessage: __0 is the wrapper instance.
    // If the wrapper is null or Message has been cleared/failed to deserialize, return false to skip the original method, avoiding handling an empty message;
    // on reflection error return true (allow the original method), so patch issues do not break the normal flow.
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
                // Without a Message field, cannot decide; conservatively allow.
                return true;
            }
            // 仅当 Message 非空时才允许原方法继续处理。
            // Only allow the original method to continue when Message is non-null.
            return field.GetValue(__0) != null;
        }
        catch
        {
            return true;
        }
    }

    // 反射把 wrapper 的 Message 字段置空，清掉反序列化失败留下的残留引用。
    // Reflectively null out the wrapper's Message field, clearing residual references left by deserialization failure.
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
    // Find the Message field on the wrapper (ignoring public/private); result is cached by the caller.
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
    // Read a 32-bit little-endian integer from PacketReader's underlying buffer at an arbitrary bit offset (without moving the read position).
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
            // A 32-bit value at an unaligned bit offset may span 5 bytes; only 4 are needed when aligned.
            int bytesNeeded = startBit == 0 ? 4 : 5;
            // 越界检查：避免读取缓冲区范围外的字节。
            // Bounds check: avoid reading bytes outside the buffer.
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
            // Keys are read/written bitwise in the network protocol; preserve the raw bit pattern and reinterpret as signed int.
            value = unchecked((int)v);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 同 key 只记录一次警告，内部吞掉日志异常以免影响容错流程。
    // Log a warning only once per key; swallow logging exceptions internally so they cannot affect fault tolerance.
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
// Attach a postfix after MessageTypes.Initialize: by then the game message system and related types are initialized,
// try to reflectively find and patch BaseLib custom message wrappers (idempotent; retried later if not found).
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
// Postfix after host handshake succeeds: retry initializing BaseLib safety patches, covering delayed BaseLib loading.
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
// Postfix after client handshake succeeds: also used as a retry point for lazy initialization.
[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
internal static class NetworkSafetyClientHandshakePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        BaseLibCustomMessageSafety.EnsureInitialized();
    }
}
