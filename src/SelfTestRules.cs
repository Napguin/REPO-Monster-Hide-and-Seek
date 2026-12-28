using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>Self test of the rules on the How To Play pages: item gallery, trackers, instant upgrades, the pages and
    /// drawings themselves. Short run: "--hns-selftest rules".</summary>
    public partial class HideAndSeekManager
    {
        private GameObject _stHeld;

        /// <summary>The item gallery, written down independently of RoleOf.</summary>
        private static ItemRole GalleryRole(string key, Item it)
        {
            string k = key.ToLowerInvariant();
            if (k.Contains("cart small") || k.Contains("walkie") || k.Contains("reviveitem") || k.Contains("valuable tracker") || k.Contains("extraction tracker")) return ItemRole.Hiders;
            if (k.Contains("cart ") || k.Contains("scout") || it.itemType == SemiFunc.itemType.power_crystal || it.itemType == SemiFunc.itemType.vehicle) return ItemRole.None;
            if (it.itemType == SemiFunc.itemType.melee) return ItemRole.Hunter;
            if (it.itemType == SemiFunc.itemType.gun) return k.Contains("tranq") || k.Contains("shockwave") ? ItemRole.Both : ItemRole.Hunter;
            if (k.Contains("grenade explosive") || k.Contains("duct taped") || k.Contains("grenade human") || k.Contains("mine explosive")) return ItemRole.Hunter;
            return ItemRole.Both;
        }

        private IEnumerator StRulesOnly()
        {
            SelfTestRunning = true;
            var mode = Plugin.Mode.Value;
            Plugin.Mode.Value = GameMode.Monster;
            yield return StStep("enter-level", StEnterLevel());
            if (InLevel() && GameRefs.LocalAvatar != null)
            {
                yield return StStep("items", StItemChecks());
                StTurnOrder();
                yield return StStep("enemies", StEnemyRule());
                Plugin.Mode.Value = GameMode.Classic;
                yield return StStep("classic", StClassicRound(false));
                Plugin.Mode.Value = GameMode.Monster;
                yield return StStartRound(MonsterCatalog.Entries.Count > 0 ? MonsterCatalog.Entries[0].Name : null);
                yield return StStep("truck", StTruckGate());
                yield return StStep("upgrade", StUpgrade());
                yield return StSkipToHunt();
                _phaseEndTime = Time.time + 200f;
                if (Check("hunt-start", RoundActive && Phase == Phase.Hunting, $"phase {Phase}"))
                {
                    yield return StStep("weapon-ban", StRealBan());
                    yield return StStep("trackers", StTrackers());
                    yield return StStep("pages", StPages());
                    yield return StStep("menu-mouse", StMenuMouse());
                    yield return StStep("volume", StVolume());
                    _phaseEndTime = Time.time + 60f;
                    yield return StStep("swarm", StSwarmTime());
                }
            }
            Plugin.Mode.Value = mode;
            if (RoundActive && IsHost) HostEnd(Winner.Aborted, false);
            yield return StFinish();
        }

        /// <summary>Upgrades from the picker work right away.</summary>
        private IEnumerator StUpgrade()
        {
            string key = MonsterItemList().FirstOrDefault(k => k.ToLowerInvariant().Contains("upgrade player health"));
            if (key == null) { Check("upgrade-now", false, "no health upgrade in the list"); yield break; }
            var hp = GameRefs.LocalAvatar.playerHealth;
            int before = Compat.Get(hp, "maxHealth", 0);
            _hostFreeItemGiven.Clear();
            _hostStartWeaponGiven.Add(LocalActor);
            var go = HostGiveFreeItem(LocalActor, key);
            yield return new WaitForSeconds(3f);
            int after = Compat.Get(hp, "maxHealth", 0);
            Check("upgrade-now", go == null && after > before, $"'{ItemLabel(key)}' picked: max health {before} → {after}, item gone {go == null}");
        }

        /// <summary>Spawns an item in front of the local player and really grabs it (the mouse button stays pressed).</summary>
        private IEnumerator StHold(string key)
        {
            _stHeld = null;
            UnityEngine.InputSystem.InputSystem.settings.backgroundBehavior = UnityEngine.InputSystem.InputSettings.BackgroundBehavior.IgnoreFocus;
            foreach (var dev in UnityEngine.InputSystem.InputSystem.devices) if (!dev.enabled) UnityEngine.InputSystem.InputSystem.EnableDevice(dev);
            var cam = GameRefs.MainCamera;
            Vector3 f = cam.transform.forward; f.y = 0; f = f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward;
            var go = SpawnPrefabAt(ItemLabel(key), ItemOf(key).prefab, cam.transform.position + f * 1.3f, true);
            yield return new WaitForSeconds(1.2f);
            if (go == null) yield break;
            var pgo = go.GetComponentInChildren<PhysGrabObject>();
            for (int attempt = 0; attempt < 8 && _stHeld == null; attempt++)
            {
                var col = go.GetComponentsInChildren<Collider>().Where(c => !c.isTrigger && c.enabled).OrderByDescending(c => c.bounds.size.sqrMagnitude).Skip(attempt % 3).FirstOrDefault();
                Compat.Call(Compat.Static("CameraAim", "Instance"), "SetPlayerAim", Quaternion.LookRotation((col != null ? col.bounds.center : go.transform.position) - cam.transform.position), true);
                yield return new WaitForSeconds(0.4f);
                StMouse(true);
                yield return new WaitForSeconds(0.7f);
                if (PhysGrabber.instance.grabbed && PhysGrabber.instance.grabbedPhysGrabObject == pgo) _stHeld = go;
                else { StMouse(false); yield return new WaitForSeconds(0.3f); }
            }
            if (_stHeld == null) Info("hold", $"'{key}' not grabbed: {Vector3.Distance(go.transform.position, cam.transform.position):0.0} m away, focused {Application.isFocused}, looking at {Compat.Get<Object>(PhysGrabber.instance, "currentlyLookingAtPhysGrabObject")}");
            if (_stHeld == null) { if (SemiFunc.IsMultiplayer()) Photon.Pun.PhotonNetwork.Destroy(go); else Destroy(go); }
        }

        private IEnumerator StTrackers()
        {
            _phaseEndTime = Mathf.Max(_phaseEndTime, Time.time + 90f);
            // which valuables of the game count as harmful?
            BuildSpawnLists();
            PrefabRef harmful = null;
            var names = new List<string>();
            foreach (var (n, pr) in _dbgValuables)
            {
                var pf = pr.Prefab;
                if (pf == null || (pf.GetComponentInChildren<HurtCollider>(true) == null && pf.GetComponentInChildren<ParticleScriptExplosion>(true) == null)) continue;
                names.Add(n);
                if (harmful == null || n.ToLowerInvariant().Contains("barrel")) harmful = pr;
            }
            Check("harmful-list", names.Count > 5 && names.Count < _dbgValuables.Count * 0.6f, $"{names.Count} of {_dbgValuables.Count} valuables are harmful: {string.Join(", ", names)}");
            if (harmful == null) yield break;

            Vector3 home = PlayerController.instance.transform.position;
            var cam = GameRefs.MainCamera;
            // one in a room of the level, with walls in between (outside the rooms the game deletes it)
            var points = LevelGenerator.Instance.LevelPathPoints.Where(p => p != null).Select(p => p.transform.position)
                .Where(p => Vector3.Distance(p, home) > 9f && Physics.Linecast(cam.transform.position, p + Vector3.up, out _, SemiFunc.LayerMaskGetVisionObstruct(), QueryTriggerInteraction.Ignore))
                .OrderBy(p => Vector3.Distance(p, home)).ToList();
            var trap = points.Count > 0 ? SpawnPrefabAt("harmful valuable", harmful, points[0] + Vector3.up * 1f, true) : null;
            yield return StHold("Item Valuable Tracker");
            var tracker = _stHeld;
            if (!Check("tracker-hold", tracker != null, "valuable tracker really grabbed")) { StMouse(false); yield break; }
            var bat = tracker.GetComponent<ItemBattery>();
            Check("tracker-off", _tracked.Count == 0, "switched off: nothing shown");
            tracker.GetComponent<ItemToggle>().ToggleItem(true, SemiFunc.PhotonViewIDPlayerAvatarLocal());
            yield return new WaitForSeconds(3f);
            float b0 = Compat.Get<float>(bat, "batteryLife"), t0 = Time.time;
            int level = Object.FindObjectsOfType<ValuableObject>().Count(IsHarmful);
            bool shown = trap != null && _tracked.Count > 0 && _tracked.Count == level;
            if (trap != null) Compat.Call(Compat.Static("CameraAim", "Instance"), "SetPlayerAim", Quaternion.LookRotation(trap.transform.position + Vector3.up * 0.4f - cam.transform.position), true);
            _thirdPerson = false;
            _debugOverlay = false;
            yield return new WaitForSeconds(0.4f);
            Shot("tracker_valuables");
            yield return new WaitForSeconds(2.6f);
            float rate = (b0 - Compat.Get<float>(bat, "batteryLife")) / Mathf.Max(0.1f, Time.time - t0);
            Check("tracker-traps", shown && _shapeMat != null, $"{_tracked.Count} harmful valuables shown ({level} in the level, own barrel behind a wall {(trap != null ? $"{Vector3.Distance(trap.transform.position, home):0} m" : "missing")}), shapes {_tracked.Sum(x => x.Parts.Count)}, shader {_shapeMat != null}");
            Check("tracker-drain", rate > 2f && rate < 4.5f, $"battery {rate:0.0} % per second (game: 1, expected about 3)");
            _thirdPerson = true;
            _debugOverlay = true;
            StMouse(false);
            yield return new WaitForSeconds(1f);
            Check("tracker-let-go", _tracked.Count == 0, "tracker let go: nothing shown");
            Destroy(tracker); if (trap != null) Destroy(trap);
            TeleportLocal(home);
        }

        /// <summary>All How To Play pages and drawings load; screenshots of a few.</summary>
        private IEnumerator StPages()
        {
            int n = HowToPlayPages, ok = 0;
            for (int i = 1; i <= n; i++) { var t = HowToPlayTexture(i); if (t != null && t.width >= 300) ok++; }
            Check("pages-load", n == 21 && ok == n, $"{ok} of {n} How To Play pages load");
            _menuOpen = true;
            SetMenuPage(MenuPage.HowToPlay);
            foreach (int page in new[] { 7, 16, 20 })
            {
                _htpPage = page;
                yield return new WaitForSeconds(0.4f);
                Shot($"page_{page:00}");
                yield return null;
            }
            var broken = new List<string>();
            int drawings = 0, upscream = 0, spewer = 0;
            foreach (var e in ShowcaseEntries.Where(x => x.Key != null))
            {
                var (loaded, listed) = ShowcaseArt.TestLoad(e.Key);
                drawings++;
                if (e.Key == "upscream") upscream = loaded;
                if (e.Key == "spewer") spewer = loaded;
                if (loaded == 0 || loaded != listed) broken.Add($"{e.Key} {loaded}/{listed}");
                yield return null;
            }
            ShowcaseArt.Unload();
            Check("showcase-load", drawings > 0 && broken.Count == 0 && upscream > 1 && spewer > 1, $"{drawings - broken.Count} of {drawings} drawings load completely, upscream has {upscream} frames, spewer {spewer}{(broken.Count > 0 ? ", broken: " + string.Join(", ", broken) : "")}");
            SetMenuPage(MenuPage.Showcase);
            yield return new WaitForSeconds(0.3f);
            _showcaseSel = System.Array.FindIndex(ShowcaseEntries, e => e.Key == "upscream");
            _showcaseStart = Time.realtimeSinceStartup;
            yield return new WaitForSeconds(2.3f); // the hider flies away at about 2.1 - 2.6 s
            Shot("showcase_upscream");
            yield return null;
            _showcaseSel = System.Array.FindIndex(ShowcaseEntries, e => e.Key == "spewer");
            _showcaseStart = Time.realtimeSinceStartup;
            yield return new WaitForSeconds(2f);
            Shot("showcase_spewer");
            yield return null;
            _showcaseSel = System.Array.FindIndex(ShowcaseEntries, e => e.Key == "gnomes");
            yield return new WaitForSeconds(0.5f);
            Shot("showcase_gnomes");
            yield return null;
            _menuOpen = false;
            SetMenuPage(MenuPage.Main);
        }
    }
}
