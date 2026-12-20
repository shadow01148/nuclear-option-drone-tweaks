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
        public const string PluginVersion = "1.0.2";

        private static readonly FieldInfo PilotCurrentStateField =
            typeof(Pilot).GetField("currentState",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo CurrentTargetField =
            typeof(AIPilotCombatModes).GetField("currentTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo TimeWithoutTargetField =
            typeof(AIPilotCombatModes).GetField("timeWithoutTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo HeloTimeWithoutTargetField =
            typeof(AIHeloCombatState).GetField("timeWithoutTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // PilotBaseState.destination is what the combat states point at the airbase when they RTB.
        private static readonly FieldInfo DestinationField =
            typeof(PilotBaseState).GetField("destination",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private ConfigEntry<bool>  _enabled;
        private ConfigEntry<int>   _maxDronesPerTarget;
        private ConfigEntry<float> _scanInterval;
        private ConfigEntry<bool>  _preventRtb;
        private ConfigEntry<bool>  _verbose;

        private static bool _preventRtbStatic;
        private static readonly HashSet<Aircraft> _trackedDrones = new HashSet<Aircraft>();

        // Live state -> drone maps, rebuilt every scan. The NoTarget patches use them to know
        // which state instance belongs to a tracked drone without walking the scene.
        private static readonly Dictionary<AIPilotCombatModes, Aircraft> CombatAircraft = new Dictionary<AIPilotCombatModes, Aircraft>();
        private static readonly Dictionary<AIHeloCombatState, Aircraft> HeloAircraft = new Dictionary<AIHeloCombatState, Aircraft>();
        // Nearest hostile to each drone, so a redirected NoTarget flies at the enemy instead of home.
        private static readonly Dictionary<Aircraft, GlobalPosition> PatrolPoints = new Dictionary<Aircraft, GlobalPosition>();

        private Harmony _harmony;
        private float _nextScan;
        private bool _loggedSample;

        private void Awake()
        {
            _enabled            = Config.Bind("General", "Enabled",            true,  "Enable drone target-splitting tweaks. Singleplayer only.");
            _maxDronesPerTarget = Config.Bind("General", "MaxDronesPerTarget", 0,     "Maximum friendly Q-FD drones assigned to the same target before excess drones split. 0 = dynamic (evenly split across detected targets: ceil(drones / targets)).");
            _scanInterval       = Config.Bind("General", "ScanInterval",       0.5f,  "Seconds between target-distribution passes.");
            _preventRtb         = Config.Bind("General", "PreventRTB",         true,  "Block friendly Q-FD drones from switching to AILandingState (RTB) so they keep patrolling.");
            _verbose            = Config.Bind("Debug",   "VerboseLogging",     false, "Log target reassignments.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(PilotSwitchStatePatch));
            _harmony.PatchAll(typeof(CombatNoTargetPatch));
            _harmony.PatchAll(typeof(HeloNoTargetPatch));

            if (CurrentTargetField == null)
                Logger.LogWarning("AIPilotCombatModes.currentTarget not found — target splitting disabled.");

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — SINGLEPLAYER ONLY.");
        }

        private void OnDestroy()
        {
            _preventRtbStatic = false;
            _trackedDrones.Clear();
            CombatAircraft.Clear();
            HeloAircraft.Clear();
            PatrolPoints.Clear();
            _harmony?.UnpatchSelf();
        }

        // The 0.35 drone is the Q-4D Hammerhead (dev name UCAV1). "Q-FD" was an old
        // spelling and matched nothing, which silently disabled every tweak.
        private static bool IsTrackedDrone(Aircraft a)
        {
            if (a == null || a.definition == null) return false;
            string name = a.definition.unitName;
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Hammerhead", System.StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Q-FD", System.StringComparison.OrdinalIgnoreCase) >= 0;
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
            CombatAircraft.Clear();
            HeloAircraft.Clear();
            PatrolPoints.Clear();

            var hostiles = new List<Unit>();
            foreach (var u in FindObjectsOfType<Unit>())
                if (u != null && u.NetworkHQ != local.NetworkHQ)
                    hostiles.Add(u);

            foreach (var a in FindObjectsOfType<Aircraft>())
            {
                if (a == null || a == local || a.NetworkHQ != local.NetworkHQ || a.definition == null) continue;
                if (!IsTrackedDrone(a)) continue;

                _trackedDrones.Add(a);
                if (!_loggedSample)
                {
                    _loggedSample = true;
                    Logger.LogInfo($"Tracking drone '{a.definition.unitName}'.");
                }

                Unit nearest = null;
                float nearestSqr = float.MaxValue;
                Vector3 pos = a.transform.position;
                foreach (var h in hostiles)
                {
                    float d = (h.transform.position - pos).sqrMagnitude;
                    if (d < nearestSqr) { nearestSqr = d; nearest = h; }
                }
                if (nearest != null) PatrolPoints[a] = nearest.GlobalPosition();

                var pilot = a.GetComponent<Pilot>();
                if (pilot == null || PilotCurrentStateField == null) continue;
                var state = PilotCurrentStateField.GetValue(pilot);

                if (state is AIPilotCombatModes combat)
                {
                    CombatAircraft[combat] = a;
                    var target = CurrentTargetField.GetValue(combat) as Unit;
                    drones.Add((a, combat, target));

                    if (target != null)
                    {
                        candidateTargets.Add(target);
                        targetCounts[target] = targetCounts.TryGetValue(target, out int c) ? c + 1 : 1;
                    }
                }
                else if (state is AIHeloCombatState helo)
                {
                    HeloAircraft[helo] = a;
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

        // Turns the drone back around: NoTarget is where the combat states aim at the airbase once
        // the drone is out of ammo (and where they eventually switch to landing). Blocking only the
        // landing state left this in place - the drone still banked home, just never landed.
        // For tracked drones, skip the state's own NoTarget and keep flying at the nearest hostile.
        [HarmonyPatch(typeof(AIPilotCombatModes), "NoTarget")]
        private static class CombatNoTargetPatch
        {
            private static bool Prefix(AIPilotCombatModes __instance)
            {
                if (!_preventRtbStatic || __instance == null) return true;
                if (!CombatAircraft.TryGetValue(__instance, out var a) || a == null) return true;
                RedirectToPatrol(a, __instance);
                TimeWithoutTargetField?.SetValue(__instance, 0f);
                return false;
            }
        }

        [HarmonyPatch(typeof(AIHeloCombatState), "NoTarget")]
        private static class HeloNoTargetPatch
        {
            private static bool Prefix(AIHeloCombatState __instance)
            {
                if (!_preventRtbStatic || __instance == null) return true;
                if (!HeloAircraft.TryGetValue(__instance, out var a) || a == null) return true;
                RedirectToPatrol(a, __instance);
                HeloTimeWithoutTargetField?.SetValue(__instance, 0f);
                return false;
            }
        }

        private static void RedirectToPatrol(Aircraft a, PilotBaseState state)
        {
            var inputs = a.GetInputs();
            if (inputs != null) inputs.throttle = 1f;
            if (DestinationField == null) return;
            GlobalPosition dest = PatrolPoints.TryGetValue(a, out var p)
                ? p
                : a.GlobalPosition() + a.transform.forward * 8000f;
            DestinationField.SetValue(state, dest);
        }

        [HarmonyPatch(typeof(Pilot), "SwitchState")]
        private static class PilotSwitchStatePatch
        {
            private static bool Prefix(Pilot __instance, PilotBaseState state)
            {
                if (!_preventRtbStatic || __instance == null || state == null) return true;
                // Both airframe families: fixed-wing drones land through AILandingState, helo
                // drones through AIHeloLandingState. Taxi/parked/transport are the states that
                // follow a return, so block those too or the drone still flies home to despawn.
                if (!ReferenceEquals(state, __instance.AILandingState)
                 && !ReferenceEquals(state, __instance.AIHeloLandingState)
                 && !ReferenceEquals(state, __instance.AITaxiState)
                 && !ReferenceEquals(state, __instance.parkedState)
                 && !ReferenceEquals(state, __instance.AITransportState)
                 && !ReferenceEquals(state, __instance.AIHeloTransportState)) return true;
                var a = __instance.aircraft;
                if (a != null && _trackedDrones.Contains(a))
                    return false;
                return true;
            }
        }
    }
}
