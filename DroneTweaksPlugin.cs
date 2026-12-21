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
        public const string PluginVersion = "1.0.3";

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

        private static readonly FieldInfo HeloCurrentTargetField =
            typeof(AIHeloCombatState).GetField("currentTarget",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // Vanilla only engages when currentWeaponInfo is set (by AssessHQTargets). Assigning a
        // target without it leaves the drone in NoTarget forever.
        private static readonly FieldInfo CurrentWeaponInfoField =
            typeof(AIPilotCombatModes).GetField("currentWeaponInfo",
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

        // Nearest hostile to each drone, so a redirected NoTarget flies at the enemy instead of home.
        private static readonly Dictionary<Aircraft, GlobalPosition> PatrolPoints = new Dictionary<Aircraft, GlobalPosition>();

        private Harmony _harmony;
        private float _nextScan;
        private bool _loggedSample;

        private void Awake()
        {
            _enabled            = Config.Bind("General", "Enabled",            true,  "Enable drone target-splitting tweaks. Singleplayer only.");
            _maxDronesPerTarget = Config.Bind("General", "MaxDronesPerTarget", 0,     "Maximum friendly Q-4D Hammerhead drones assigned to the same target before excess drones split. 0 = dynamic (evenly split across all detected hostiles: ceil(drones / hostiles)).");
            _scanInterval       = Config.Bind("General", "ScanInterval",       0.5f,  "Seconds between target-distribution passes.");
            _preventRtb         = Config.Bind("General", "PreventRTB",         true,  "Block friendly Q-4D Hammerhead drones from switching to AILandingState (RTB) so they keep patrolling.");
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
            PatrolPoints.Clear();
            _harmony?.UnpatchSelf();
        }

        // The 0.35 drone is the Q-4D Hammerhead (dev name UCAV1). The old filter matched a
        // designation no aircraft carries, which silently disabled every tweak.
        private static bool IsTrackedDrone(Aircraft a)
        {
            if (a == null || a.definition == null) return false;
            string name = a.definition.unitName;
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Hammerhead", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Pilot sits in Aircraft.pilots[], not on the Aircraft root: GetComponent<Pilot>()
        // returns null and silently disabled every pilot-level tweak.
        private static Pilot GetPilot(Aircraft a)
        {
            if (a == null) return null;
            if (a.pilots != null && a.pilots.Length > 0 && a.pilots[0] != null) return a.pilots[0];
            return a.GetComponentInChildren<Pilot>(true);
        }

        private static bool IsValidTarget(Unit u, FactionHQ hq)
        {
            return u != null && !u.disabled && u.NetworkHQ != null && u.NetworkHQ != hq && !(u is Missile);
        }

        private void Update()
        {
            _preventRtbStatic = _enabled.Value && _preventRtb.Value;
            if (!_enabled.Value || CurrentTargetField == null) return;
            if (Time.time < _nextScan) return;
            _nextScan = Time.time + Mathf.Max(0.1f, _scanInterval.Value);

            // Key off the player's HQ, not a possessed airframe: the scan must keep working
            // while dead/spectating/viewing a drone, exactly when RTB suppression matters.
            Aircraft local = null;
            FactionHQ hq = null;
            if (GameManager.GetLocalAircraft(out local) && local != null) hq = local.NetworkHQ;
            else if (!GameManager.GetLocalHQ(out hq) || hq == null) return;

            var drones = new List<(Aircraft aircraft, PilotBaseState state, FieldInfo targetField, Unit target)>();

            _trackedDrones.Clear();
            PatrolPoints.Clear();

            // Target pool is every valid hostile on the map, not just units some drone already
            // picked: with all drones stacked on one unit there was no second candidate to
            // split onto, so the swarm never dispersed.
            var pool = new List<Unit>();
            foreach (var u in FindObjectsOfType<Unit>())
                if (IsValidTarget(u, hq))
                    pool.Add(u);

            foreach (var a in FindObjectsOfType<Aircraft>())
            {
                if (a == null || a == local || a.NetworkHQ != hq || a.definition == null) continue;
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
                foreach (var h in pool)
                {
                    float d = (h.transform.position - pos).sqrMagnitude;
                    if (d < nearestSqr) { nearestSqr = d; nearest = h; }
                }
                if (nearest != null) PatrolPoints[a] = nearest.GlobalPosition();

                var pilot = GetPilot(a);
                if (pilot == null || PilotCurrentStateField == null) continue;
                var state = PilotCurrentStateField.GetValue(pilot);

                if (state is AIPilotCombatModes combat)
                    drones.Add((a, combat, CurrentTargetField, CurrentTargetField.GetValue(combat) as Unit));
                else if (state is AIHeloCombatState helo && HeloCurrentTargetField != null)
                    drones.Add((a, helo, HeloCurrentTargetField, HeloCurrentTargetField.GetValue(helo) as Unit));
            }

            if (drones.Count <= 1 || pool.Count == 0) return;

            int cap = _maxDronesPerTarget.Value > 0
                ? _maxDronesPerTarget.Value
                : Mathf.Max(1, Mathf.CeilToInt((float)drones.Count / pool.Count));

            var counts = new Dictionary<Unit, int>();
            var deferred = new List<(Aircraft aircraft, PilotBaseState state, FieldInfo targetField, Unit target)>();

            // Pass 1: keep each drone on its current target while that target still has room.
            // This stops scan-to-scan thrashing between equally good assignments.
            foreach (var entry in drones)
            {
                var t = entry.target;
                if (t == null || t.disabled || !pool.Contains(t)) { deferred.Add(entry); continue; }
                counts.TryGetValue(t, out int c);
                if (c >= cap) { deferred.Add(entry); continue; }
                counts[t] = c + 1;
            }

            // Pass 2: excess/targetless drones take the nearest hostile still under the cap.
            // If every hostile is at cap, take the nearest anyway rather than leaving the
            // drone targetless (which drops it into NoTarget and RTB).
            foreach (var entry in deferred)
            {
                Vector3 pos = entry.aircraft.transform.position;
                Unit best = null, nearestAny = null;
                float bestDist = float.MaxValue, nearestAnyDist = float.MaxValue;
                foreach (var cand in pool)
                {
                    float dist = (cand.transform.position - pos).sqrMagnitude;
                    if (dist < nearestAnyDist) { nearestAnyDist = dist; nearestAny = cand; }
                    counts.TryGetValue(cand, out int cc);
                    if (cc >= cap) continue;
                    if (dist < bestDist) { bestDist = dist; best = cand; }
                }
                best = best ?? nearestAny;
                if (best == null) continue;

                counts.TryGetValue(best, out int cur);
                counts[best] = cur + 1;
                entry.targetField.SetValue(entry.state, best);
                ArmStation(entry.aircraft, entry.state);
                DestinationField?.SetValue(entry.state, best.GlobalPosition());
                if (entry.state is AIPilotCombatModes combat) TimeWithoutTargetField?.SetValue(combat, 0f);
                else if (entry.state is AIHeloCombatState helo) HeloTimeWithoutTargetField?.SetValue(helo, 0f);
                if (_verbose.Value)
                    Logger.LogInfo($"Reassigned {entry.aircraft.name}: {(entry.target != null ? entry.target.name : "none")} -> {best.name}");
            }
        }

        // Turns the drone back around: NoTarget is where the combat states aim at the airbase once
        // the drone is out of ammo (and where they eventually switch to landing). Blocking only the
        // landing state left this in place - the drone still banked home, just never landed.
        // For tracked drones, skip the state's own NoTarget and keep flying at the nearest hostile.
        // Mirror AssessHQTargets: point the weapon manager at an armed station and (plane) set
        // currentWeaponInfo, otherwise FlyToTarget/NoTarget both refuse to engage.
        private static void ArmStation(Aircraft a, PilotBaseState state)
        {
            if (a == null || a.weaponManager == null || a.weaponStations == null) return;
            WeaponStation armed = null;
            foreach (var ws in a.weaponStations)
                if (ws != null && ws.Ammo > 0) { armed = ws; break; }
            if (armed == null) return;

            var current = a.weaponManager.currentWeaponStation;
            if (current == null || current.Ammo <= 0)
                a.weaponManager.currentWeaponStation = armed;

            if (state is AIPilotCombatModes && CurrentWeaponInfoField != null
                && CurrentWeaponInfoField.GetValue(state) == null)
                CurrentWeaponInfoField.SetValue(state, armed.WeaponInfo);
        }

        [HarmonyPatch(typeof(AIPilotCombatModes), "NoTarget")]
        private static class CombatNoTargetPatch
        {
            private static bool Prefix(AIPilotCombatModes __instance, Aircraft ___aircraft, bool enterMode, bool checkMode)
            {
                if (!_preventRtbStatic || __instance == null || ___aircraft == null) return true;
                if (!IsTrackedDrone(___aircraft)) return true;

                // The FlyingToTarget transition lives inside vanilla NoTarget(checkMode):
                // target valid + currentWeaponInfo set -> SetCombatMode(FlyingToTarget).
                // Always suppressing it trapped drones in NoTarget forever. Delegate when
                // engageable (its fuel/landing switches are blocked by PilotSwitchStatePatch);
                // suppress only the RTB/destination parts when there is nothing to engage.
                var target = CurrentTargetField?.GetValue(__instance) as Unit;
                bool canEngage = target != null && !target.disabled
                    && CurrentWeaponInfoField?.GetValue(__instance) != null;
                if (checkMode && canEngage) return true;

                RedirectToPatrol(___aircraft, __instance, CurrentTargetField, target);
                TimeWithoutTargetField?.SetValue(__instance, 0f);
                return false;
            }
        }

        [HarmonyPatch(typeof(AIHeloCombatState), "NoTarget")]
        private static class HeloNoTargetPatch
        {
            private static bool Prefix(AIHeloCombatState __instance, Aircraft ___aircraft)
            {
                if (!_preventRtbStatic || __instance == null || ___aircraft == null) return true;
                if (!IsTrackedDrone(___aircraft)) return true;
                RedirectToPatrol(___aircraft, __instance, HeloCurrentTargetField, HeloCurrentTargetField?.GetValue(__instance) as Unit);
                HeloTimeWithoutTargetField?.SetValue(__instance, 0f);
                return false;
            }
        }

        private static void RedirectToPatrol(Aircraft a, PilotBaseState state, FieldInfo targetField, Unit target)
        {
            var inputs = a.GetInputs();
            if (inputs != null) inputs.throttle = 1f;
            if (DestinationField == null) return;

            // No usable target: adopt the nearest valid hostile right now. Setting only the
            // destination left currentTarget empty, so the next assess dropped it back into
            // NoTarget/RTB; setting both keeps it engaged.
            if (target == null || target.disabled || target.NetworkHQ == a.NetworkHQ)
            {
                target = null;
                float bestSqr = float.MaxValue;
                foreach (var u in FindObjectsOfType<Unit>())
                {
                    if (!IsValidTarget(u, a.NetworkHQ)) continue;
                    float d = (u.transform.position - a.transform.position).sqrMagnitude;
                    if (d < bestSqr) { bestSqr = d; target = u; }
                }
                if (target != null) targetField?.SetValue(state, target);
            }
            if (target != null) ArmStation(a, state);

            GlobalPosition dest = target != null
                ? target.GlobalPosition()
                : (PatrolPoints.TryGetValue(a, out var p)
                    ? p
                    : a.GlobalPosition() + a.transform.forward * 8000f);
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
                return !IsTrackedDrone(__instance.aircraft);
            }
        }
    }
}
