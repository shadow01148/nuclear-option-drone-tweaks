using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DroneTweaks
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class DroneTweaksPlugin : BaseUnityPlugin
    {
        public const string PluginGuid    = "com.shadow01148.dronetweaks";
        public const string PluginName    = "Drone Tweaks";
        public const string PluginVersion = "1.0.0";

        private static readonly FieldInfo PilotCurrentStateField =
            typeof(Pilot).GetField("currentState",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo CurrentTargetField =
            typeof(AIPilotCombatModes).GetField("currentTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo TimeWithoutTargetField =
            typeof(AIPilotCombatModes).GetField("timeWithoutTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private ConfigEntry<bool>  _enabled;
        private ConfigEntry<int>   _maxDronesPerTarget;
        private ConfigEntry<float> _scanInterval;
        private ConfigEntry<bool>  _preventRtb;
        private ConfigEntry<bool>  _verbose;

        private static bool _preventRtbStatic;
        private static readonly HashSet<Aircraft> _trackedDrones = new HashSet<Aircraft>();

        private Harmony _harmony;
        private float _nextScan;

        private void Awake()
        {
            _enabled            = Config.Bind("General", "Enabled",            true,  "Enable drone target-splitting tweaks. Singleplayer only.");
            _maxDronesPerTarget = Config.Bind("General", "MaxDronesPerTarget", 0,     "Maximum friendly Q-FD drones assigned to the same target before excess drones split. 0 = dynamic (evenly split across detected targets: ceil(drones / targets)).");
            _scanInterval       = Config.Bind("General", "ScanInterval",       0.5f,  "Seconds between target-distribution passes.");
            _preventRtb         = Config.Bind("General", "PreventRTB",         true,  "Block friendly Q-FD drones from switching to AILandingState (RTB) so they keep patrolling.");
            _verbose            = Config.Bind("Debug",   "VerboseLogging",     false, "Log target reassignments.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(PilotSwitchStatePatch));

            if (CurrentTargetField == null)
                Logger.LogWarning("AIPilotCombatModes.currentTarget not found — target splitting disabled.");

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — SINGLEPLAYER ONLY.");
        }

        private void OnDestroy()
        {
            _preventRtbStatic = false;
            _trackedDrones.Clear();
            _harmony?.UnpatchSelf();
        }

        private void Update()
        {
            _preventRtbStatic = _enabled.Value && _preventRtb.Value;
            if (!_enabled.Value || CurrentTargetField == null) return;
            if (!GameManager.GetLocalAircraft(out Aircraft local) || local == null) return;
            if (Time.time < _nextScan) return;
            _nextScan = Time.time + Mathf.Max(0.1f, _scanInterval.Value);

            var drones = new List<(Aircraft aircraft, AIPilotCombatModes combat, Unit target)>();
            var candidateTargets = new HashSet<Unit>();
            var targetCounts = new Dictionary<Unit, int>();

            _trackedDrones.Clear();
            foreach (var a in FindObjectsOfType<Aircraft>())
            {
                if (a == null || a == local || a.NetworkHQ != local.NetworkHQ || a.definition == null) continue;
                string name = a.definition.unitName;
                if (string.IsNullOrEmpty(name) || name.IndexOf("Q-FD", System.StringComparison.OrdinalIgnoreCase) < 0) continue;

                _trackedDrones.Add(a);
                var pilot = a.GetComponent<Pilot>();
                if (pilot == null || PilotCurrentStateField == null) continue;
                if (!(PilotCurrentStateField.GetValue(pilot) is AIPilotCombatModes combat)) continue;

                var target = CurrentTargetField.GetValue(combat) as Unit;
                drones.Add((a, combat, target));

                if (target != null)
                {
                    candidateTargets.Add(target);
                    targetCounts[target] = targetCounts.TryGetValue(target, out int c) ? c + 1 : 1;
                }
            }

            if (candidateTargets.Count <= 1 || drones.Count <= 1)
                return;

            int cap = _maxDronesPerTarget.Value > 0
                ? _maxDronesPerTarget.Value
                : Mathf.Max(1, Mathf.CeilToInt((float)drones.Count / candidateTargets.Count));
            if (drones.Count <= cap)
                return;
            foreach (var entry in drones)
            {
                if (entry.target == null) continue;
                if (!targetCounts.TryGetValue(entry.target, out int count) || count <= cap) continue;

                Unit best = null;
                float bestDist = float.MaxValue;
                Vector3 pos = entry.aircraft.transform.position;

                foreach (var cand in candidateTargets)
                {
                    if (cand == null || cand == entry.target) continue;
                    int candCount = targetCounts.TryGetValue(cand, out int cc) ? cc : 0;
                    if (candCount >= cap) continue;

                    float dist = (cand.transform.position - pos).sqrMagnitude;
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = cand;
                    }
                }

                if (best != null)
                {
                    targetCounts[entry.target] = count - 1;
                    targetCounts[best] = (targetCounts.TryGetValue(best, out int bc) ? bc : 0) + 1;
                    CurrentTargetField.SetValue(entry.combat, best);
                    TimeWithoutTargetField?.SetValue(entry.combat, 0f);
                    if (_verbose.Value)
                        Logger.LogInfo($"Reassigned {entry.aircraft.name}: {entry.target.name} -> {best.name}");
                }
            }
        }

        [HarmonyPatch(typeof(Pilot), "SwitchState")]
        private static class PilotSwitchStatePatch
        {
            private static bool Prefix(Pilot __instance, PilotBaseState newState)
            {
                if (!_preventRtbStatic || __instance == null || newState == null) return true;
                if (!ReferenceEquals(newState, __instance.AILandingState)) return true;
                var a = __instance.aircraft;
                if (a != null && _trackedDrones.Contains(a))
                    return false;
                return true;
            }
        }
    }
}
