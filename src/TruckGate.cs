using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>
    /// Item time: everyone walks around freely, but inside the truck – its door is closed until the hiding time starts
    /// (then it opens like at the start of a level). Also here: no game enemies before / between / during rounds, and
    /// healing + reviving in the time after a round.
    /// </summary>
    public partial class HideAndSeekManager
    {
        private TruckDoor _gate;
        private float _gateOutSince, _gateLookAt;

        /// <summary>The truck door has to be shut right now (every PC moves its own door).</summary>
        internal bool GateClosed => Picking && _gate != null;

        /// <summary>The hunter stands still: the whole hiding time, and during the item time if they are blind (or there is no door).</summary>
        private bool SeekerFrozen => Phase == Phase.Hiding && (!GateClosed || _roundBlind);

        private static bool LocalInTruck()
        {
            var me = GameRefs.LocalAvatar;
            return me != null && me.RoomVolumeCheck != null && me.RoomVolumeCheck.inTruck;
        }

        /// <summary>Per frame in the item time: whoever is outside the truck is brought in.</summary>
        private void GateTick()
        {
            if (_gate == null && Time.time >= _gateLookAt) { _gateLookAt = Time.time + 2f; _gate = FindObjectOfType<TruckDoor>(); }
            var me = GameRefs.LocalAvatar;
            if (_gate == null || me == null || !IsAlive(me) || LocalInTruck()) { _gateOutSince = Time.time + 0.5f; return; }
            if (Time.time < _gateOutSince) return;
            _gateOutSince = Time.time + 3f; // give the teleport time
            int idx = Mathf.Abs(ActorOf(me)) % 8;
            Vector3 pos = TruckPosition() + Quaternion.Euler(0, idx * 45f, 0) * Vector3.forward * (idx == 0 ? 0f : 0.9f) + Vector3.up * 0.2f;
            Plugin.Log.LogInfo("[Pick] outside the truck – brought in");
            StartCoroutine(TeleportOutOfTumble(pos));
        }

        // ---- game enemies ----
        private bool _enemiesWereHalted;

        /// <summary>Host: no game enemies – the whole time while the rule is on, and always until the hunt starts.</summary>
        internal bool EnemiesHalted => IsHost && InLevel() && (Plugin.DisableEnemies.Value || (RoundActive && Phase == Phase.Hiding));

        internal bool MaySpawn(EnemyParent p) => !EnemiesHalted || Time.time < _despawnPauseUntil || IsSummoned(p) || IsDebugSpawned(p);

        private void EnemiesTick()
        {
            bool halted = EnemiesHalted;
            if (halted && !_enemiesWereHalted) _enemyTick = 0f; // just switched on: gone right away
            _enemiesWereHalted = halted;
            if (!halted || Time.time < _despawnPauseUntil) return; // paused: our Swarm / debug enemies are spawning
            _enemyTick -= Time.deltaTime;
            if (_enemyTick > 0f) return;
            _enemyTick = 1f;
            DespawnEnemies();
        }

        // ---- after a round: nobody stays hurt or dead ----
        private bool _afterMatch;
        private float _afterMatchTickAt;
        private readonly Dictionary<int, float> _deadSince = new Dictionary<int, float>();

        private void AfterMatchTick()
        {
            if (!_afterMatch) return;
            if (RoundActive) { _afterMatch = false; _deadSince.Clear(); return; }
            if (Time.time < _afterMatchTickAt || !InLevel() || !LevelLoaded()) return;
            _afterMatchTickAt = Time.time + 1f;
            HealLocalFull();
            if (!IsHost) return; // only the host may revive
            foreach (var p in AllPlayers().ToList())
            {
                int id = p.photonView.ViewID;
                if (IsAlive(p)) { _deadSince.Remove(id); continue; }
                if (!_deadSince.TryGetValue(id, out float since)) { _deadSince[id] = Time.time; continue; }
                if (Time.time - since < 2.5f) continue; // the head has to land first
                _deadSince[id] = Time.time;
                if (Compat.Call(p, "Revive", true)) Plugin.Log.LogInfo($"[AfterRound] {NameOf(p)} died after the round – revived");
            }
        }

        // ---- whose turn is it? ----
        private int _lastSeekerActor = int.MinValue;

        /// <summary>Next in line: players sorted by actor number (order of joining), after the last hunter, then from the front.</summary>
        internal static int NextInLine(IEnumerable<int> actors, int last)
        {
            var sorted = actors.OrderBy(a => a).ToList();
            foreach (int a in sorted) if (a > last) return a;
            return sorted.Count > 0 ? sorted[0] : -1;
        }

        private PlayerAvatar NextSeekerInLine(List<PlayerAvatar> players)
        {
            if (players.Count == 0) return null;
            int next = NextInLine(players.Select(ActorOf), _lastSeekerActor);
            return players.FirstOrDefault(p => ActorOf(p) == next);
        }

        // ---- quieter monsters ----
        internal static float MonsterVolume => Mathf.Clamp01(Plugin.MonsterVolume.Value);
        private static readonly HashSet<int> _quieted = new HashSet<int>();
        internal float SwarmSoundUntil;

        /// <summary>Turns down every game sound of an object once (Swarm enemies, the Clown's laser).</summary>
        internal static void QuietSounds(Component root)
        {
            if (root == null || !_quieted.Add(root.GetInstanceID())) return;
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                foreach (var f in mb.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (f.FieldType != typeof(Sound) || !(f.GetValue(mb) is Sound s)) continue;
                    s.Volume *= MonsterVolume;
                    s.VolumeDefault *= MonsterVolume;
                    s.VolumeRandom *= MonsterVolume;
                    s.VolumeRandomDefault *= MonsterVolume;
                }
            }
        }
    }

    /// <summary>Item time: the door goes down and stays shut; afterwards the game's own opening plays again.</summary>
    [HarmonyPatch(typeof(TruckDoor), "Update")]
    internal static class TruckGatePatch
    {
        private static TruckDoor _shut;

        private static bool Prefix(TruckDoor __instance)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr != null && mgr.GateClosed)
            {
                _shut = __instance;
                var p = __instance.transform.position;
                p.y = Mathf.MoveTowards(p.y, __instance.startYPosition, 6f * Time.deltaTime);
                __instance.transform.position = p;
                return false;
            }
            if (_shut != null && _shut == __instance)
            {
                _shut = null;
                __instance.doorDelay = 0f;
                __instance.doorEval = 0f;
                __instance.doorOpen = false;
                __instance.fullyOpen = false;
            }
            return true;
        }
    }

    /// <summary>"Disable normal enemies": the game may not spawn any (before, they were removed up to a second later).</summary>
    [HarmonyPatch(typeof(EnemyParent), "Spawn")]
    internal static class EnemyHaltPatch
    {
        private static bool Prefix(EnemyParent __instance)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr == null || mgr.MaySpawn(__instance)) return true;
            __instance.DespawnedTimer = 5f;
            return false;
        }
    }

    /// <summary>The game looks for a free level point 18-35 m away for every spawn and removes the enemy again when there is
    /// none. Our own enemies (Swarm, debug menu) appear at a given spot instead.</summary>
    [HarmonyPatch(typeof(SemiFunc), "EnemySpawn")]
    internal static class OwnSpawnSpotPatch
    {
        internal static bool OffForTest; // self test: shows that the swarm really fails without this patch

        private static bool Prefix(Enemy enemy, ref bool __result)
        {
            if (OffForTest || enemy == null || enemy.EnemyParent == null || !HideAndSeekManager.SpawnSpots.TryGetValue(enemy.EnemyParent, out var spot)) return true;
            enemy.EnemyTeleported(spot);
            enemy.EnemyParent.firstSpawnPointUsed = true;
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(EnemyParent), "SpawnRPC")]
    internal static class SwarmVolumePatch
    {
        private static void Postfix(EnemyParent __instance)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr != null && mgr.RoundActive && Time.time < mgr.SwarmSoundUntil) HideAndSeekManager.QuietSounds(__instance);
        }
    }
}
