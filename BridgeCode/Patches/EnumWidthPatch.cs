using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// PacketWriter.WriteEnum / PacketReader.ReadEnum size enums with
/// bits = ceil(log2(MaxEnumValueCache.Get<T>()) + 1) computed from DECLARED enum members only.
/// BaseLib CustomEnum values are large hash-generated ints stored in mod static fields, so they get
/// truncated to the vanilla bit width. Pre-fill the cache with int.MaxValue for every int-backed
/// enum type so WriteEnum/ReadEnum always use 32 bits (identical on every bridged peer).
/// </summary>
public static class EnumWidthPatch
{
    // 0/1 幂等标记；用 Interlocked 保证多线程下 Apply 只执行一次。
    // 0/1 idempotency flag; Interlocked ensures Apply runs only once under multithreading.
    private static int _applied;

    // 在 mod 初始化早期调用：扫描游戏本体与所有已加载 mod 程序集中的 int 型枚举，
    // 向 MaxEnumValueCache 预先写入 int.MaxValue，使 PacketWriter/Reader 的枚举读写固定为 32 位。
    // Called early during mod initialization: scans int-backed enums in the base game and all loaded mod assemblies,
    // pre-fills MaxEnumValueCache with int.MaxValue so PacketWriter/Reader enum I/O always uses 32 bits.
    public static void Apply()
    {
        // 原子地 0->1；已是 1 说明已应用过，直接返回。
        // Atomically flips 0->1; if already 1, Apply has run before, return immediately.
        if (System.Threading.Interlocked.Exchange(ref _applied, 1) != 0)
        {
            return;
        }
        try
        {
            // 反射获取私有静态字典：Type -> 该枚举声明成员的最大值。
            // Reflect the private static dictionary: Type -> max value of the enum's declared members.
            var field = typeof(MaxEnumValueCache).GetField("_maxEnumValues", BindingFlags.Static | BindingFlags.NonPublic);
            // 字段不存在或类型变化时只记录日志并跳过，不影响游戏自身枚举宽度计算。
            // If the field is missing or changed type, only log and skip; does not affect the game's own enum width calculation.
            if (field?.GetValue(null) is not Dictionary<Type, int> dict)
            {
                Log.Error($"[{BridgeSession.ModId}] MaxEnumValueCache._maxEnumValues not found; enum width override skipped");
                return;
            }
            int count = 0;
            // 收集待扫描程序集：先是游戏本体，再追加 ModManager 中每个 mod 的程序集。
            // Collect assemblies to scan: base game first, then append each mod's assemblies from ModManager.
            var seenAsms = new HashSet<Assembly>();
            var asms = new List<Assembly>();
            // 用游戏本体 ModelDb 所在程序集代表本体程序集，避免额外引用入口程序集。
            // Use the assembly containing the base game's ModelDb to represent the base assembly, avoiding an extra entry-assembly reference.
            asms.Add(typeof(MegaCrit.Sts2.Core.Models.ModelDb).Assembly);
            try
            {
                foreach (var mod in MegaCrit.Sts2.Core.Modding.ModManager.Mods)
                {
                    // 某些 mod 可能未声明 assemblies 字段（为 null），跳过。
                    // Some mods may not declare the assemblies field (null); skip them.
                    if (mod.assemblies != null)
                    {
                        asms.AddRange(mod.assemblies);
                    }
                }
            }
            catch
            {
                // ModManager 尚未就绪或结构变化时忽略，至少仍会处理游戏本体枚举。
                // Ignore when ModManager is not ready or its structure changed; base-game enums are still processed.
            }
            foreach (var asm in asms)
            {
                // 跳过 null 与重复程序集，避免重复扫描。
                // Skip null and duplicate assemblies to avoid rescanning.
                if (asm == null || !seenAsms.Add(asm))
                {
                    continue;
                }
                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    // 部分依赖缺失时 GetTypes 会抛此异常；从 e.Types 中取成功加载的类型继续扫描。
                    // GetTypes throws this when some dependencies are missing; take successfully loaded types from e.Types and continue scanning.
                    var loaded = new List<Type>();
                    if (e.Types != null)
                    {
                        foreach (var lt in e.Types)
                        {
                            if (lt != null)
                            {
                                loaded.Add(lt);
                            }
                        }
                    }
                    types = loaded.ToArray();
                }
                catch
                {
                    // 动态程序集等无法枚举类型时直接跳过。
                    // Skip directly when types cannot be enumerated (e.g. dynamic assemblies).
                    continue;
                }
                foreach (var t in types)
                {
                    if (t == null || !t.IsEnum)
                    {
                        continue;
                    }
                    try
                    {
                        // 仅处理底层为 int 的枚举（BaseLib CustomEnum 即基于 int）；其他底层类型不涉及此位宽计算。
                        // Only handle enums with underlying type int (BaseLib CustomEnum is int-backed); other underlying types do not use this width calculation.
                        if (Enum.GetUnderlyingType(t) == typeof(int))
                        {
                            // 写 int.MaxValue 让 ceil(log2(max+1)) 位宽计算得到 32 位上限，而非仅按声明成员算出的窄位宽。
                            // Write int.MaxValue so the ceil(log2(max+1)) width calculation yields the 32-bit upper bound instead of the narrow width from declared members only.
                            dict[t] = int.MaxValue;
                            count++;
                        }
                    }
                    catch
                    {
                        // 单个枚举类型处理异常不影响其余类型。
                        // An exception for one enum type does not affect the remaining types.
                    }
                }
            }
            Log.Info($"[{BridgeSession.ModId}] enum bit-width override: {count} int-backed enum types forced to 32 bits");
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] EnumWidthPatch failed: {e}");
        }
    }
}
