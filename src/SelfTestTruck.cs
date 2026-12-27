using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

namespace HideAndSeekMonster
{
    /// <summary>Self test: closed truck in the item time, no enemies, turn order, menu mouse, Swarm time, volume.
    /// Part of the short run "--hns-selftest rules".</summary>
    public partial class HideAndSeekManager
    {
        private static void StKeys(params Key[] keys) =>
            InputSystem.QueueStateEvent(Keyboard.current, new UnityEngine.InputSystem.LowLevel.KeyboardState(keys));

        /// <summary>Holds W for a moment; returns how far the player got.</summary>
        private IEnumerator StWalk(float seconds, float[] dist, bool press = true)
        {
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            var pc = PlayerController.instance;
            Vector3 a = pc.transform.position;
            float max = 0f;
            for (float t = 0f; t < seconds; t += Time.deltaTime)
            {
                if (press) StKeys(Key.W);
                max = Mathf.Max(max, FlatDistance(a, pc.transform.position));
                yield return null;
            }
            StKeys();
            dist[0] = max;
            yield return new WaitForSeconds(0.3f);
        }

        /// <summary>Outside a round: the rule takes effect at once.</summary>
        private IEnumerator StEnemyRule()
        {
            bool saved = Plugin.DisableEnemies.Value;
            Plugin.DisableEnemies.Value = false;
            yield return null;
            var list = EnemyDirector.instance.enemiesSpawned.Where(e => e != null).ToList();
            foreach (var e in list) e.DespawnedTimer = 0f;
            yield return new WaitForSeconds(1.5f);
            int before = EnemiesActive();
            Plugin.DisableEnemies.Value = true;
            yield return new WaitForSeconds(0.5f);
            int after = EnemiesActive();
            foreach (var e in list) if (e != null) e.DespawnedTimer = 0f;
            yield return new WaitForSeconds(1.5f);
            Check("en-now", before > 0 && after == 0 && EnemiesActive() == 0, $"no round: {before} enemies, rule switched on: {after} after 0.5 s, {EnemiesActive()} when the game wants to spawn them again");
            // rule off: nothing until the hunt starts
            Plugin.DisableEnemies.Value = false;
            yield return StStartRound(null);
            foreach (var e in list) if (e != null) e.DespawnedTimer = 0f;
            yield return new WaitForSeconds(1.5f);
            Check("en-setup", RoundActive && Phase == Phase.Hiding && EnemiesActive() == 0, $"rule off, setup time: {EnemiesActive()} enemies");
            Plugin.DisableEnemies.Value = saved;
        }

        /// <summary>In the item time of a running round.</summary>
        private IEnumerator StTruckGate()
        {
            if (!Check("gate-pick", Picking && _gate != null, $"item time {Picking}, truck door found {_gate != null}")) yield break;
            bool blind = _roundBlind;
            Vector3 startPos = PlayerController.instance.transform.position;
            Quaternion startAim = Quaternion.Euler(0, GameRefs.MainCamera.transform.eulerAngles.y, 0);
            _pickEndAt = Time.time + 60f;
            yield return new WaitForSeconds(1f);
            float shut = _gate.transform.position.y - _gate.startYPosition;
            TeleportLocal(TruckPosition() + Vector3.up * 0.1f);
            yield return new WaitForSeconds(0.5f);
            var d = new float[1];
            _roundBlind = true; // hunter: frozen when blind
            yield return new WaitForSeconds(0.3f);
            yield return StWalk(1f, d, false); // no key: still sliding / pushed after the teleport?
            float drift = d[0];
            yield return StWalk(1f, d);
            float frozen = d[0], free = 0f;
            _roundBlind = false;
            yield return new WaitForSeconds(0.4f);
            for (int i = 0; i < 4; i++) // any direction – the truck is narrow
            {
                CameraAim.Instance.SetPlayerAim(Quaternion.Euler(0, i * 90f, 0), true);
                yield return new WaitForSeconds(0.2f);
                yield return StWalk(1f, d);
                free = Mathf.Max(free, d[0]);
            }
            Check("gate-walk", frozen < 0.2f && free > 0.5f, $"item time: blind hunter moved {frozen:0.00} m (before, without a key: {drift:0.00} m), not blind {free:0.0} m");
            // really walk against the closed door
            Vector3 door = _gate.doorMesh != null ? _gate.doorMesh.position : _gate.transform.position;
            Vector3 to = door - PlayerController.instance.transform.position; to.y = 0;
            CameraAim.Instance.SetPlayerAim(Quaternion.LookRotation(to), true);
            yield return new WaitForSeconds(0.3f);
            yield return StWalk(3f, d);
            Shot("truck_closed");
            yield return null;
            bool held = LocalInTruck();
            // outside: brought back
            var spot = LevelGenerator.Instance.LevelPathPoints.Where(p => p != null).Select(p => p.transform.position).OrderByDescending(p => Vector3.Distance(p, door)).First();
            TeleportLocal(spot + Vector3.up * 0.3f);
            yield return new WaitForSeconds(0.4f);
            bool wasOut = !LocalInTruck();
            yield return new WaitForSeconds(4f);
            Check("gate-shut", Mathf.Abs(shut) < 0.05f && held && wasOut && LocalInTruck(), $"door {shut:0.00} m above closed, still inside after walking at it {held}; put outside {wasOut}, back inside {LocalInTruck()}");
            _pickEndAt = 0f;
            _phaseEndTime = Time.time + 60f;
            yield return new WaitForSeconds(2f);
            float open = _gate.transform.position.y - _gate.startYPosition;
            yield return StWalk(0.7f, d);
            Check("gate-open", open > 2f && Phase == Phase.Hiding && d[0] < 0.2f, $"hiding time: door {open:0.0} m up, hunter frozen ({d[0]:0.00} m)");
            Shot("truck_open");
            _roundBlind = blind;
            // back to where the round started: the next steps need room in front of the player
            TeleportLocal(startPos);
            CameraAim.Instance.SetPlayerAim(startAim, true);
            yield return new WaitForSeconds(0.5f);
        }

        /// <summary>The mouse moves the view – but not while a menu is open.</summary>
        private IEnumerator StMenuMouse()
        {
            var aim = CameraAim.Instance;
            var moved = new float[2];
            for (int i = 0; i < 2; i++)
            {
                _menuOpen = i == 1;
                yield return new WaitForSeconds(0.4f);
                float a = aim.aimHorizontal;
                for (int k = 0; k < 15; k++)
                {
                    InputSystem.QueueStateEvent(Mouse.current, new UnityEngine.InputSystem.LowLevel.MouseState { delta = new Vector2(40f, 0f) });
                    yield return null;
                }
                StMouse(false);
                yield return null;
                moved[i] = Mathf.Abs(Mathf.DeltaAngle(a, aim.aimHorizontal));
                if (i == 1) { Shot("menu_simple"); yield return null; yield return null; } // the menu every player sees
            }
            _menuOpen = false;
            Check("menu-mouse", moved[0] > 1f && moved[1] < 0.01f, $"same mouse movement: view turns {moved[0]:0.0}°, with the menu open {moved[1]:0.00}°");
        }

        private IEnumerator StSwarmTime()
        {
            SwitchMonster("Gnome");
            yield return new WaitForSeconds(1f);
            _specialReadyAt = 0f;
            float t0 = Time.time;
            // worst case: the level has no free spawn point for the game (happens now and then in small levels)
            var points = LevelGenerator.Instance.LevelPathPoints;
            LevelGenerator.Instance.LevelPathPoints = new List<LevelPoint>();
            TriggerSpecial();
            yield return new WaitForSeconds(3f);
            LevelGenerator.Instance.LevelPathPoints = points;
            var own = PlayerPos(Seeker);
            float far = _summoned.Where(p => p != null && p.Spawned).Select(p => Vector3.Distance(p.Enemy.transform.position, own)).DefaultIfEmpty(99f).Max();
            yield return new WaitForSeconds(3f);
            int early = _summoned.Count(p => p != null && p.Spawned);
            yield return WaitUntil(() => _summoned.Count(p => p != null) == 0, 25f);
            float life = Time.time - t0;
            Check("swarm-time", early >= 5 && life > 14f && life < 17f && Mathf.Approximately(Abilities.Cooldown(AbilityType.Swarm), 75f),
                $"{early} gnomes after 6 s, gone after {life:0.0} s (15), usable again {Abilities.Cooldown(AbilityType.Swarm):0} s after the press (15 + 60)");
            Check("swarm-near", far < 6f, $"3 s after the press, no level spawn points: farthest gnome {far:0.0} m away");

            // counter-check: the same without our spawn spots must fail, otherwise the test above proves nothing
            OwnSpawnSpotPatch.OffForTest = true;
            LevelGenerator.Instance.LevelPathPoints = new List<LevelPoint>();
            _specialReadyAt = 0f;
            TriggerSpecial();
            yield return new WaitForSeconds(3f);
            int without = _summoned.Count(p => p != null && p.Spawned), made = _summoned.Count(p => p != null);
            LevelGenerator.Instance.LevelPathPoints = points;
            OwnSpawnSpotPatch.OffForTest = false;
            Check("swarm-control", made >= 5 && without == 0, $"without the fix {without} of {made} gnomes appear (expected 0)");
        }

        private IEnumerator StVolume()
        {
            float saved = Plugin.MonsterVolume.Value;
            var vol = new float[2];
            int n = 0, half = 0;
            float loudest = 0f;
            var seed = Random.state;
            for (int k = 0; k < 24; k++)
            {
                for (int i = 0; i < 2; i++)
                {
                    Plugin.MonsterVolume.Value = i == 0 ? 1f : 0.5f;
                    Random.InitState(1000 + k); // the same sound with the same random loudness both times
                    if (k % 2 == 0) _monster.PlayAttack(); else _monster.PlayRoar();
                    vol[i] = _monster.LastVolume;
                }
                loudest = Mathf.Max(loudest, vol[0]);
                if (vol[0] > 0f) { n++; if (Mathf.Abs(vol[1] / vol[0] - 0.5f) < 0.01f) half++; }
                yield return new WaitForSeconds(0.05f);
            }
            Random.state = seed;
            Plugin.MonsterVolume.Value = saved;
            Check("volume", n >= 12 && half == n, $"{half} of {n} attack / roar sounds exactly half as loud at 0.5 as at 1 (loudest at 1: {loudest:0.00}); setting now {saved:0.00}");
        }

        private void StTurnOrder()
        {
            int a = NextInLine(new[] { 3, 1, 5 }, int.MinValue), b = NextInLine(new[] { 3, 1, 5 }, 1), c = NextInLine(new[] { 3, 1, 5 }, 5), left = NextInLine(new[] { 1, 5 }, 3), joined = NextInLine(new[] { 1, 5, 6 }, 5);
            Check("turn-order", a == 1 && b == 3 && c == 1 && left == 5 && joined == 6, $"first {a} (1), after 1: {b} (3), after the last: {c} (1), one left: {left} (5), one joined: {joined} (6)");
        }
    }
}
