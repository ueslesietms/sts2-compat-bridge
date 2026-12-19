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
    private static int _applied;

    public static void Apply()
    {
        if (System.Threading.Interlocked.Exchange(ref _applied, 1) != 0)
        {
            return;
        }
        try
        {
            var field = typeof(MaxEnumValueCache).GetField("_maxEnumValues", BindingFlags.Static | BindingFlags.NonPublic);
            if (field?.GetValue(null) is not Dictionary<Type, int> dict)
            {
                Log.Error($"[{BridgeSession.ModId}] MaxEnumValueCache._maxEnumValues not found; enum width override skipped");
                return;
            }
            int count = 0;
            var seenAsms = new HashSet<Assembly>();
            var asms = new List<Assembly>();
            asms.Add(typeof(MegaCrit.Sts2.Core.Models.ModelDb).Assembly);
            try
            {
                foreach (var mod in MegaCrit.Sts2.Core.Modding.ModManager.Mods)
                {
                    if (mod.assemblies != null)
                    {
                        asms.AddRange(mod.assemblies);
                    }
                }
            }
            catch
            {
            }
            foreach (var asm in asms)
            {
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
                        if (Enum.GetUnderlyingType(t) == typeof(int))
                        {
                            dict[t] = int.MaxValue;
                            count++;
                        }
                    }
                    catch
                    {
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
