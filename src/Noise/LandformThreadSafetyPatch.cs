using System;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;

namespace RapidsExporter.Noise
{
    /// <summary>
    /// NoiseLandforms.GetParentLandformIndexAt keeps intermediate weights in LandformVariant.WeightTmp, a field
    /// on the shared static landform list, so two threads picking landforms at once corrupt each other's result.
    /// The noise terrain generates map regions on its own threads while the server may generate others (peeks),
    /// so this replaces the method with an identical one that keeps the weights in a thread-local array.
    /// </summary>
    public static class LandformThreadSafetyPatch
    {
        private const string HarmonyId = "rapidsexporter.landformthreadsafety";
        private static Harmony? harmony;

        [ThreadStatic] private static double[]? weights;

        public static void Apply()
        {
            if (harmony != null) return;
            harmony = new Harmony(HarmonyId);
            harmony.Patch(
                AccessTools.Method(typeof(NoiseLandforms), nameof(NoiseLandforms.GetParentLandformIndexAt)),
                prefix: new HarmonyMethod(typeof(LandformThreadSafetyPatch), nameof(Prefix)));
        }

        public static void Remove()
        {
            harmony?.UnpatchAll(HarmonyId);
            harmony = null;
        }

        private static bool Prefix(NoiseLandforms __instance, int xpos, int zpos, int temp, int rain, ref int __result)
        {
            __instance.InitPositionSeed(xpos, zpos);

            var variants = NoiseLandforms.landforms.Variants;
            var w = weights is { } arr && arr.Length >= variants.Length ? arr : weights = new double[variants.Length];

            double weightSum = 0;
            int i;
            for (i = 0; i < variants.Length; i++)
            {
                double weight = variants[i].Weight;
                if (variants[i].UseClimateMap)
                {
                    int distRain = rain - GameMath.Clamp(rain, variants[i].MinRain, variants[i].MaxRain);
                    double distTemp = temp - GameMath.Clamp(temp, variants[i].MinTemp, variants[i].MaxTemp);
                    if (distRain != 0 || distTemp != 0) weight = 0;
                }
                w[i] = weight;
                weightSum += weight;
            }

            double rand = weightSum * __instance.NextInt(10000) / 10000.0;
            for (i = 0; i < variants.Length; i++)
            {
                rand -= w[i];
                if (rand <= 0)
                {
                    __result = variants[i].index;
                    return false;
                }
            }

            __result = variants[i].index;
            return false;
        }
    }
}
