using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>
    /// Automatic self test (config Test / SelfTest): starts a solo game from the main menu, runs test rounds with
    /// training dummies and checks everything a program can check – item roles and picker lists, scoring with revives,
    /// handed-out items in the inventory, the attack lock while grabbing, the hider body in third person and that every
    /// monster is built visibly (screenshot each). Every check writes "[SelfTest] OK / FAIL / INFO" into the BepInEx log,
    /// the summary and the screenshots go to BepInEx/HideAndSeekSelfTest/. Then the game quits (SelfTestQuit).
    /// The switch turns itself off at the start, so a crash can't start it again at the next launch.
    /// </summary>
    public partial class HideAndSeekManager
    {
        internal static bool SelfTestRunning { get; private set; }

        private bool _stStarted;
        private int _stOk, _stFail;
        private string _stDir, _stSave;
        private readonly List<string> _stReport = new List<string>();

        private void SelfTestTick()
        {
            if (_stStarted) return;
            string role = SelfTestRole; // two-player test: "--hns-selftest host|client" on the command line
            if (role == null && !Plugin.SelfTest.Value) return;
            _stStarted = true;
            if (role == null) Plugin.SelfTest.Value = false; // one run per switch-on
            StPrepareDir(role == "client" ? "client" : role == "host" ? "host" : null);
            if (role == "host") StartCoroutine(StMpHostRun());
            else if (role == "client") StartCoroutine(StClientRun());
            else StartCoroutine(SelfTestRun());
        }

        private void StPrepareDir(string sub)
        {
            _stOk = _stFail = 0;
            _stReport.Clear();
            _stDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "HideAndSeekSelfTest");
            if (sub != null) _stDir = Path.Combine(_stDir, sub);
            try
            {
                Directory.CreateDirectory(_stDir);
                foreach (var f in Directory.GetFiles(_stDir)) File.Delete(f);
            }
            catch (System.Exception ex) { Plugin.Log.LogWarning("[SelfTest] report folder: " + ex.Message); }
        }

        // ------------------------------------------------------------------ reporting
        private void StLine(string kind, string id, string detail)
        {
            string line = $"{kind,-4} {id}: {detail}";
            _stReport.Add(line);
            if (kind == "FAIL") Plugin.Log.LogWarning("[SelfTest] " + line);
            else Plugin.Log.LogInfo("[SelfTest] " + line);
        }

        private bool Check(string id, bool ok, string detail)
        {
            if (ok) _stOk++; else _stFail++;
            StLine(ok ? "OK" : "FAIL", id, detail);
            return ok;
        }

        private void Info(string id, string detail) => StLine("INFO", id, detail);

        private void Shot(string name)
        {
            try
            {
                string safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
                ScreenCapture.CaptureScreenshot(Path.Combine(_stDir, safe + ".png"));
            }
            catch (System.Exception ex) { Info("screenshot", $"{name} failed: {ex.Message}"); }
        }

        /// <summary>Runs one test step; an exception fails the step instead of stopping the whole self test.</summary>
        private IEnumerator StStep(string name, IEnumerator body)
        {
            Plugin.Log.LogInfo($"[SelfTest] --- {name} ---");
            while (true)
            {
                object cur;
                try
                {
                    if (!body.MoveNext()) break;
                    cur = body.Current;
                }
                catch (System.Exception ex)
                {
                    Check(name, false, "exception: " + ex);
                    yield break;
                }
                yield return cur;
            }
        }

        private static IEnumerator WaitUntil(System.Func<bool> cond, float timeout)
        {
            float end = Time.realtimeSinceStartup + timeout;
            while (!cond() && Time.realtimeSinceStartup < end) yield return null;
        }

        // ------------------------------------------------------------------ main
        private IEnumerator SelfTestRun()
        {
            SelfTestRunning = true;
            var mode = Plugin.Mode.Value;
            Info("start", $"Hide 'n Seek {Plugin.Version}, game build {Application.version}, window {Screen.width}x{Screen.height}");

            yield return StStep("enter-level", StEnterLevel());
            if (InLevel() && GameRefs.LocalAvatar != null)
            {
                yield return StStep("items", StItemChecks());
                yield return StStep("scores", StScoreChecks());
                Plugin.Mode.Value = GameMode.Classic;
                yield return StStep("classic", StClassicRound());
                Plugin.Mode.Value = GameMode.Monster;
                yield return StStep("monster", StMonsterRound());
            }
            Plugin.Mode.Value = mode;
            if (RoundActive && IsHost) HostEnd(Winner.Aborted, false);
            yield return StFinish();
        }

        private IEnumerator StFinish()
        {
            yield return new WaitForSeconds(1f);
            string summary = $"RESULT: {_stOk} OK, {_stFail} FAIL";
            Plugin.Log.LogInfo("[SelfTest] " + summary);
            _stReport.Insert(0, summary);
            try { File.WriteAllLines(Path.Combine(_stDir, "report.txt"), _stReport); } catch { /* log has it all */ }

            if (!string.IsNullOrEmpty(_stSave))
            {
                try { SemiFunc.SaveFileDelete(_stSave); Plugin.Log.LogInfo($"[SelfTest] save '{_stSave}' deleted"); }
                catch (System.Exception ex) { Plugin.Log.LogWarning("[SelfTest] could not delete the test save: " + ex.Message); }
            }
            SelfTestRunning = false;
            SelfTestRealRounds = false;
            if (Plugin.SelfTestQuit.Value || SelfTestRole != null)
            {
                Plugin.Log.LogInfo("[SelfTest] done – quitting the game");
                yield return new WaitForSeconds(1f);
                Application.Quit();
            }
        }

        // ------------------------------------------------------------------ 1. into a level
        private IEnumerator StEnterLevel()
        {
            if (!InLevel())
            {
                yield return WaitUntil(() => SafeBool(() => SemiFunc.IsMainMenu() && MenuManager.instance != null && MainMenuOpen.instance != null), 240f);
                if (!SafeBool(SemiFunc.IsMainMenu)) { Check("enter-level", false, "main menu not reached in 240 s"); yield break; }
                yield return new WaitForSeconds(4f); // menu animations, Steam
                Plugin.Log.LogInfo("[SelfTest] main menu – starting a new singleplayer game");
                SemiFunc.MainMenuSetSingleplayer();
                MenuManager.instance.PageCloseAll();
                SemiFunc.MenuActionSingleplayerGame();
                _stSave = Compat.Get<string>(StatsManager.instance, "saveFileCurrent");
            }
            yield return WaitUntil(() => SafeBool(() => InLevel() && LevelGenerator.Instance != null && LevelGenerator.Instance.Generated
                                                         && GameDirector.instance != null && GameDirector.instance.currentState == GameDirector.gameState.Main
                                                         && GameRefs.LocalAvatar != null && PlayerController.instance != null), 240f);
            bool ok = SafeBool(() => InLevel() && GameRefs.LocalAvatar != null);
            if (ok) yield return new WaitForSeconds(5f); // everything spawned, truck doors open
            string level = SafeStr(() => RunManager.instance.levelCurrent.name);
            Check("enter-level", ok, ok ? $"in level '{level}'" : $"no playable level after 240 s (level '{level}')");
            if (ok) Shot("00_level");
        }

        private static bool SafeBool(System.Func<bool> f) { try { return f(); } catch { return false; } }
        private static string SafeStr(System.Func<string> f) { try { return f(); } catch { return "?"; } }

        // ------------------------------------------------------------------ 2. item roles + lists
        private IEnumerator StItemChecks()
        {
            var sm = StatsManager.instance;
            int n = sm != null && sm.itemDictionary != null ? sm.itemDictionary.Count : 0;
            Check("items-exist", n > 0, $"{n} items in the game");
            if (n == 0) yield break;
            _freeItemList = _monsterItemList = _hunterExtraList = _startWeaponList = null;
            var hider = FreeItemList(); var monster = MonsterItemList(); var hunter = HunterExtraList(); var weapons = StartWeaponList();
            Check("it-list", hider.Count > 0 && monster.Count > 0 && hunter.Count > 0 && weapons.Count > 0,
                $"picker lists: hiders {hider.Count}, monster {monster.Count}, classic hunter {hunter.Count}, start weapons {weapons.Count}");

            var wrong = new List<string>();
            int tranq = 0, pocket = 0, cannons = 0, defib = 0;
            foreach (var kv in sm.itemDictionary)
            {
                var it = kv.Value;
                if (!Usable(it)) continue;
                string nm = ((it.itemName ?? "") + " " + it.name).ToLowerInvariant();
                var role = RoleOf(it);
                ItemRole? want = null;
                if (IsCartCannon(it)) { want = ItemRole.None; cannons++; }
                else if (nm.Contains("staff")) want = ItemRole.Both;
                else if (it.itemType == SemiFunc.itemType.gun) want = nm.Contains("tranq") || nm.Contains("pulse") || nm.Contains("shockwave") ? ItemRole.Hiders : ItemRole.Hunter;
                else if (it.itemType == SemiFunc.itemType.melee) want = ItemRole.Hunter;
                else if (it.itemType == SemiFunc.itemType.cart) want = nm.Contains("small") || nm.Contains("pocket") ? ItemRole.Both : ItemRole.None;
                if (nm.Contains("tranq")) tranq++;
                if (nm.Contains("cart") && (nm.Contains("small") || nm.Contains("pocket")) && role == ItemRole.Both) pocket++;
                if (want.HasValue && role != want.Value) wrong.Add($"{kv.Key}: {role}, expected {want.Value}");

                bool inHider = hider.Contains(kv.Key), inMonster = monster.Contains(kv.Key), inHunter = hunter.Contains(kv.Key), inWeapons = weapons.Contains(kv.Key);
                if (inHider != (role == ItemRole.Hiders || role == ItemRole.Both)) wrong.Add($"{kv.Key}: hider list {inHider} (role {role})");
                if (inMonster && (IsDefibrillator(it) || (IsGunOrMelee(it) && role == ItemRole.Hunter))) wrong.Add($"{kv.Key}: must not be in the monster list");
                if (inHunter && (IsDefibrillator(it) || role == ItemRole.None)) wrong.Add($"{kv.Key}: must not be in the classic hunter list");
                if (inWeapons != (IsGunOrMelee(it) && !IsCartCannon(it))) wrong.Add($"{kv.Key}: start weapon list {inWeapons}");
                bool banned = IsBannedWeapon(it), wantBan = IsCartCannon(it) || (IsGunOrMelee(it) && role == ItemRole.Hunter);
                if (banned != wantBan) wrong.Add($"{kv.Key}: monster-mode ban {banned}, expected {wantBan}");
                if (IsDefibrillator(it)) { defib++; if (!inHider || inMonster || inHunter) wrong.Add($"{kv.Key}: defibrillator only for hiders"); }
            }
            Check("item-roles", wrong.Count == 0, wrong.Count == 0 ? "all roles and lists follow the item gallery" : string.Join("; ", wrong));
            Info("item-gallery", $"tranq {tranq}, pocket cart {pocket}, cart cannons {cannons}, defibrillators {defib} (full table above: [Items] roles)");
            _rolesLogged = false;
            LogItemRoles();
            yield break;
        }

        // ------------------------------------------------------------------ 3. scoring (pure logic, the real functions)
        private IEnumerator StScoreChecks()
        {
            var noIds = new System.Func<int, bool>(_ => true);
            // A: 3 hiders, 1 dies, then 2, 3 survives
            var outT = new Dictionary<int, float>(); var killed = new HashSet<int>(); int[] h = { 1, 2, 3 };
            UpdateEliminations(h, new HashSet<int> { 2, 3 }, outT, killed, 10f, noIds, null);
            UpdateEliminations(h, new HashSet<int> { 3 }, outT, killed, 20f, noIds, null);
            var pts = RoundPoints(h, outT, 9, killed.Count);
            Check("score-order", pts[1] == 0 && pts[2] == 1 && pts[3] == 3 && pts[9] == 2,
                $"1st dead {pts[1]} (0), 2nd {pts[2]} (1), survivor {pts[3]} (3), hunter {pts[9]} (2)");

            // B: hider 1 dies, gets revived and survives
            outT = new Dictionary<int, float>(); killed = new HashSet<int>(); int revived = 0;
            UpdateEliminations(h, new HashSet<int> { 2, 3 }, outT, killed, 10f, noIds, _ => revived++);
            UpdateEliminations(h, new HashSet<int> { 1, 2, 3 }, outT, killed, 15f, noIds, _ => revived++);
            UpdateEliminations(h, new HashSet<int> { 1, 3 }, outT, killed, 20f, noIds, _ => revived++);
            pts = RoundPoints(h, outT, 9, killed.Count);
            Check("rv-score", pts[1] == 3 && pts[2] == 0 && revived == 1,
                $"revived survivor {pts[1]} (3), later dead {pts[2]} (0), revive message {revived}x (1)");

            // C: hider 1 dies twice – the hunter gets 1 point for them
            outT = new Dictionary<int, float>(); killed = new HashSet<int>(); int[] h2 = { 1, 2 };
            UpdateEliminations(h2, new HashSet<int> { 2 }, outT, killed, 10f, noIds, null);
            UpdateEliminations(h2, new HashSet<int> { 1, 2 }, outT, killed, 15f, noIds, null);
            UpdateEliminations(h2, new HashSet<int> { 2 }, outT, killed, 20f, noIds, null);
            pts = RoundPoints(h2, outT, 9, killed.Count);
            Check("rv-hunter", pts[9] == 1 && pts[1] == 0 && pts[2] == 2, $"hunter {pts[9]} (1), twice dead {pts[1]} (0), survivor {pts[2]} (2)");

            // D: two die at the same moment – same points; a player who left gives the hunter nothing
            outT = new Dictionary<int, float>(); killed = new HashSet<int>();
            UpdateEliminations(h, new HashSet<int> { 3 }, outT, killed, 10f, id => id != 2, null);
            pts = RoundPoints(h, outT, 9, killed.Count);
            Check("score-ties", pts[1] == 0 && pts[2] == 0 && pts[3] == 3 && pts[9] == 1, $"same time {pts[1]}/{pts[2]} (0/0), hunter {pts[9]} (1, the one who left doesn't count)");
            yield break;
        }

        // ------------------------------------------------------------------ rounds
        private int LocalActor => ActorOf(GameRefs.LocalAvatar);

        /// <summary>Starts a test round with the local player as hunter; stops in the item time.</summary>
        private IEnumerator StStartRound(string monster)
        {
            if (RoundActive) { HostEnd(Winner.Aborted, false); yield return WaitUntil(() => !RoundActive, 5f); }
            _selectedViewId = GameRefs.LocalAvatar.photonView.ViewID;
            _selectedMonster = monster ?? RandomMonster;
            HostStartRound();
            yield return WaitUntil(() => RoundActive && Phase == Phase.Hiding, 5f);
            _choiceOpen = false;
            if (RoundActive) SeekerInvincibleThisRound = true; // a special must not end the test round
            _selectedViewId = -1;
            _selectedMonster = RandomMonster;
        }

        /// <summary>Item time and hiding time over: straight into the hunt.</summary>
        private IEnumerator StSkipToHunt()
        {
            _freeItemTaken = true; _startWeaponTaken = true; // nothing left to pick -> the item time ends
            yield return WaitUntil(() => !Picking, 25f);
            yield return new WaitForSeconds(0.5f);
            if (RoundActive && Phase == Phase.Hiding) _phaseEndTime = Time.time;
            yield return WaitUntil(() => RoundActive && Phase == Phase.Hunting, 5f);
        }

        private static ItemEquippable EqOf(GameObject go) => go == null ? null : go.GetComponent<ItemEquippable>() ?? go.GetComponentInChildren<ItemEquippable>();

        private static bool PrefabHasEquip(Item it)
        {
            try { return it.prefab.Prefab != null && it.prefab.Prefab.GetComponentInChildren<ItemEquippable>(true) != null; }
            catch { return false; }
        }

        private Item ItemOf(string key) => StatsManager.instance.itemDictionary.TryGetValue(key, out var it) ? it : null;

        private IEnumerator StClassicRound()
        {
            try { Inventory.instance?.ForceUnequip(); } catch { /* empty anyway */ }
            yield return new WaitForSeconds(1f);
            yield return StStartRound(null);
            if (!Check("classic-start", RoundActive && ClassicActive && Seeker != null && GameRefs.IsLocal(Seeker), $"classic round, hunter local: {Seeker != null && GameRefs.IsLocal(Seeker)}")) yield break;
            Check("pick-phase", Picking, $"item time running: {Picking}");

            string key = StartWeaponList().FirstOrDefault(k => ItemOf(k)?.itemType == SemiFunc.itemType.melee && PrefabHasEquip(ItemOf(k)))
                         ?? StartWeaponList().FirstOrDefault(k => PrefabHasEquip(ItemOf(k)));
            if (key == null) { Check("it-classic", false, "no start weapon that fits into the inventory"); yield break; }
            var go = HostGiveFreeItem(LocalActor, key);
            yield return new WaitForSeconds(2.5f);
            var eq = EqOf(go);
            bool equipped = eq != null && eq.IsEquipped();
            Check("it-classic", equipped, $"start weapon '{ItemLabel(key)}' {(equipped ? "is in the inventory" : go == null ? "was not spawned" : "is NOT in the inventory")}");
            Shot("01_classic_start_weapon");
            HostEnd(Winner.Aborted, false);
            yield return WaitUntil(() => !RoundActive, 5f);
        }

        private IEnumerator StMonsterRound()
        {
            try { Inventory.instance?.ForceUnequip(); } catch { /* empty anyway */ }
            yield return new WaitForSeconds(1.5f);
            var catalog = MonsterCatalog.Entries;
            Check("monster-catalog", catalog.Count > 0, $"{catalog.Count} monsters: {string.Join(", ", catalog.Select(e => e.Name))}");
            if (catalog.Count == 0) yield break;
            yield return StStartRound(catalog[0].Name);
            if (!Check("monster-start", RoundActive && !ClassicActive && _monster != null, $"monster round as '{_monsterName}'")) yield break;

            // ---- handed-out items (item time) ----
            var spawned = new List<GameObject>();
            var monsterItems = MonsterItemList();
            var small = monsterItems.Where(k => PrefabHasEquip(ItemOf(k))).ToList();
            string smallKey = small.FirstOrDefault(k => ItemLabel(k).ToLowerInvariant().Contains("health")) ?? small.FirstOrDefault();
            string bigKey = monsterItems.FirstOrDefault(k => ItemOf(k)?.itemType == SemiFunc.itemType.cart)
                            ?? monsterItems.FirstOrDefault(k => !PrefabHasEquip(ItemOf(k)));
            if (smallKey != null)
            {
                _hostFreeItemGiven.Clear();
                var go = HostGiveFreeItem(LocalActor, smallKey);
                spawned.Add(go);
                yield return new WaitForSeconds(2.5f);
                var eq = EqOf(go);
                Check("it-inv", eq != null && eq.IsEquipped(), $"'{ItemLabel(smallKey)}' {(eq != null && eq.IsEquipped() ? "jumped into the inventory" : "is NOT in the inventory")}");
            }
            else Check("it-inv", false, "no item in the monster list fits into the inventory");

            if (bigKey != null)
            {
                _hostFreeItemGiven.Clear();
                var go = HostGiveFreeItem(LocalActor, bigKey);
                spawned.Add(go);
                yield return new WaitForSeconds(2f);
                var eq = EqOf(go);
                float d = go != null ? FlatDistance(go.transform.position, SeekerPosition()) : -1f;
                Check("it-big", go != null && (eq == null || !eq.IsEquipped()) && d < 5f, $"'{ItemLabel(bigKey)}' lies {d:0.0} m in front of you, not in the inventory");
                Shot("02_big_item");
            }
            else Info("it-big", "no big item in the monster list");

            if (smallKey != null)
            {
                var inv = Inventory.instance;
                for (int i = 0; i < 6 && inv != null && inv.GetFirstFreeInventorySpotIndex() >= 0; i++)
                {
                    _hostFreeItemGiven.Clear();
                    spawned.Add(HostGiveFreeItem(LocalActor, small[i % small.Count]));
                    yield return new WaitForSeconds(1.5f);
                }
                bool full = inv != null && inv.GetFirstFreeInventorySpotIndex() < 0;
                _hostFreeItemGiven.Clear();
                _bannerText = "";
                var go = HostGiveFreeItem(LocalActor, smallKey);
                spawned.Add(go);
                yield return new WaitForSeconds(1.5f);
                var eq = EqOf(go);
                bool msg = _bannerText == L.InventoryFull;
                Check("it-full", full && go != null && eq != null && !eq.IsEquipped() && msg,
                    $"inventory full {full}, item lies in front of you {(eq != null && !eq.IsEquipped())}, message shown {msg}");
                Shot("03_inventory_full");
            }
            // clear up: nothing grabbable in front of the monster for the attack checks
            try { Inventory.instance?.ForceUnequip(); } catch { /* ignore */ }
            yield return new WaitForSeconds(1f);
            foreach (var go in spawned) if (go != null) Destroy(go);

            // ---- hunt ----
            yield return StSkipToHunt();
            if (!Check("hunt-start", RoundActive && Phase == Phase.Hunting, $"phase {Phase}")) yield break;
            _thirdPerson = true;
            yield return new WaitForSeconds(3f);
            int enemies = 0;
            try { enemies = EnemyDirector.instance.enemiesSpawned.Count(e => e != null && e.Spawned && !IsSummoned(e) && !IsDebugSpawned(e)); } catch { /* none */ }
            Check("round-enemies", enemies == 0, $"{enemies} normal enemies active during the round");

            yield return StStep("attack", StAttackChecks());
            yield return StStep("real-grab", StRealGrab());
            yield return StStep("hider-camera", StHiderBody());
            yield return StStep("monsters", StMonsterSweep());
        }

        private IEnumerator StAttackChecks()
        {
            // attack a dummy in front of the monster
            ClearDummies();
            var cam = GameRefs.ViewTransform(Seeker);
            Vector3 f = cam != null ? cam.forward : Seeker.transform.forward; f.y = 0; f = f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward;
            SpawnDummyAt(SeekerPosition() + f * 1.5f);
            var dummy = _dummies.LastOrDefault();
            yield return new WaitForSeconds(0.5f);
            var results = new List<string>();
            var grabber = Compat.Static("PhysGrabber", "instance");
            for (int i = 0; i < 6 && dummy != null && !dummy.Dead; i++)
            {
                _attackReadyAt = 0f;
                LookAway(grabber); // the level around the truck is full of grabbable things
                results.Add(TryLocalAttack());
                yield return new WaitForSeconds(0.4f);
            }
            Check("mo-hider", dummy != null && dummy.Dead, $"dummy in front killed by the attack ({string.Join(",", results)}; {_lastAttackInfo})");
            Shot("04_attack");

            // holding something: the click must not attack
            if (grabber == null) { Check("mo-hold", false, "no PhysGrabber"); yield break; }
            int before = _attackCount;
            _attackReadyAt = 0f;
            bool was = Compat.Get<bool>(grabber, "grabbed");
            Compat.Set(grabber, "grabbed", true);
            string r = TryLocalAttack();
            Compat.Set(grabber, "grabbed", was);
            bool msg = _bannerText == L.NoAttackWhileGrabbing;
            Check("mo-hold", r == "grabbing" && _attackCount == before && msg, $"attack while holding: '{r}', attacks sent {_attackCount - before}, message {msg}");
            // looking at something grabbable: the click grabs, no attack
            _attackReadyAt = 0f;
            var look = Object.FindObjectOfType<PhysGrabObject>();
            object lookWas = Compat.Get<Object>(grabber, "currentlyLookingAtPhysGrabObject");
            Compat.Set(grabber, "currentlyLookingAtPhysGrabObject", look);
            string r3 = TryLocalAttack();
            Compat.Set(grabber, "currentlyLookingAtPhysGrabObject", lookWas);
            Check("mo-click", look != null && r3 == "grabbing", $"click while looking at '{(look != null ? look.name : "-")}': '{r3}'");
            // free hands, nothing to grab: the attack goes out
            _attackReadyAt = 0f;
            LookAway(grabber);
            string r2 = TryLocalAttack();
            Check("mo-free", r2 == "ok", $"attack with free hands: '{r2}'");
        }

        private static void LookAway(object grabber)
        {
            if (grabber == null) return;
            Compat.Set(grabber, "currentlyLookingAtPhysGrabObject", null);
            Compat.Set(grabber, "currentlyLookingAtStaticGrabObject", null);
        }

        // ---- real input: mouse / keyboard events through Unity's input system, like a player ----
        private static void StMouse(bool left)
        {
            var m = UnityEngine.InputSystem.Mouse.current;
            if (m == null) return;
            var st = new UnityEngine.InputSystem.LowLevel.MouseState();
            if (left) st = st.WithButton(UnityEngine.InputSystem.LowLevel.MouseButton.Left, true);
            UnityEngine.InputSystem.InputSystem.QueueStateEvent(m, st);
        }

        private static IEnumerator StTapKey(UnityEngine.InputSystem.Key key)
        {
            var kb = UnityEngine.InputSystem.Keyboard.current;
            if (kb == null) yield break;
            UnityEngine.InputSystem.InputSystem.QueueStateEvent(kb, new UnityEngine.InputSystem.LowLevel.KeyboardState(key));
            yield return null; yield return null;
            UnityEngine.InputSystem.InputSystem.QueueStateEvent(kb, new UnityEngine.InputSystem.LowLevel.KeyboardState());
            yield return null;
        }

        /// <summary>A real click on an item: the monster grabs it and doesn't attack; while it holds it, special and scan
        /// still work and an attack is refused.</summary>
        private IEnumerator StRealGrab()
        {
            var grabber = Compat.Static("PhysGrabber", "instance");
            var cam = GameRefs.MainCamera;
            string key = MonsterItemList().FirstOrDefault(k => PrefabHasEquip(ItemOf(k)) && ItemLabel(k).ToLowerInvariant().Contains("health"))
                         ?? MonsterItemList().FirstOrDefault(k => PrefabHasEquip(ItemOf(k)));
            if (grabber == null || cam == null || key == null) { Check("mo-click-real", false, "no grabber / camera / item"); yield break; }
            Info("input", $"window focused {Application.isFocused}, mouse {UnityEngine.InputSystem.Mouse.current != null}, keyboard {UnityEngine.InputSystem.Keyboard.current != null}");
            // the test window may be in the background: let the input system take our events anyway
            var inputSettings = UnityEngine.InputSystem.InputSystem.settings;
            var bgWas = inputSettings.backgroundBehavior;
            inputSettings.backgroundBehavior = UnityEngine.InputSystem.InputSettings.BackgroundBehavior.IgnoreFocus;
            foreach (var dev in UnityEngine.InputSystem.InputSystem.devices) if (!dev.enabled) UnityEngine.InputSystem.InputSystem.EnableDevice(dev);

            Vector3 f = cam.transform.forward; f.y = 0; f = f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward;
            var go = SpawnPrefabAt(ItemLabel(key), ItemOf(key).prefab, SeekerPosition() + f * 1.3f + Vector3.up * 0.6f, true);
            yield return new WaitForSeconds(1.5f); // lands on the floor
            if (go == null) { Check("mo-click-real", false, "item not spawned"); yield break; }
            var target = go.GetComponentInChildren<Renderer>() != null ? go.GetComponentInChildren<Renderer>().bounds.center : go.transform.position;
            Compat.Call(Compat.Static("CameraAim", "Instance"), "SetPlayerAim", Quaternion.LookRotation(target - cam.transform.position), true);
            yield return new WaitForSeconds(0.5f);
            bool looking = Compat.Get<Object>(grabber, "currentlyLookingAtPhysGrabObject") != null;

            int attacksBefore = _stAttacks;
            _attackReadyAt = 0f;
            StMouse(true);
            yield return new WaitForSeconds(0.8f);
            bool grabbed = Compat.Get<bool>(grabber, "grabbed");
            Check("mo-click-real", grabbed && _stAttacks == attacksBefore,
                $"real click on '{ItemLabel(key)}': looking at it {looking}, grabbed {grabbed}, attacks sent {_stAttacks - attacksBefore}");

            // still holding: special (F) and scan (R) work, the attack doesn't
            _specialReadyAt = 0f; _roarReadyAt = 0f;
            float sp = _specialReadyAt, ro = _roarReadyAt;
            yield return StTapKey(UnityEngine.InputSystem.Key.F);
            yield return new WaitForSeconds(0.3f);
            yield return StTapKey(UnityEngine.InputSystem.Key.R);
            yield return new WaitForSeconds(0.3f);
            bool stillHolding = Compat.Get<bool>(grabber, "grabbed");
            Check("mo-special", _specialReadyAt > sp && _roarReadyAt > ro,
                $"while holding ({stillHolding}): special fired {_specialReadyAt > sp}, scan fired {_roarReadyAt > ro}");
            _attackReadyAt = 0f;
            string r = TryLocalAttack();
            Check("mo-hold-real", !stillHolding || r == "grabbing", $"attack while really holding the item: '{r}'");
            StMouse(false);
            yield return new WaitForSeconds(2.5f);
            inputSettings.backgroundBehavior = bgWas;
            ClearAbilities();
            if (go != null) Destroy(go);
        }

        private IEnumerator StHiderBody()
        {
            ShowOwnBody(true);
            int shown = _ownBodyModes.Count;
            bool visible = _ownBodyModes.Keys.Where(k => k != null).All(k => k.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.On);
            ShowOwnBody(false);
            var me = GameRefs.LocalAvatar;
            int shadowOnly = me == null ? 0 : me.GetComponentsInChildren<Renderer>(true).Count(r => r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                                              + (me.playerAvatarVisuals != null ? me.playerAvatarVisuals.GetComponentsInChildren<Renderer>(true).Count(r => r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) : 0);
            Check("cam-body", shown > 0 && visible && _ownBodyModes.Count == 0 && shadowOnly > 0,
                $"third person: {shown} robot parts made visible, first person again: {shadowOnly} parts back to shadow-only");
            yield break;
        }

        private bool LocalTumbling()
        {
            var me = GameRefs.LocalAvatar;
            var tumble = me != null ? Compat.Get<Component>(me, "tumble") : null;
            return me != null && (Compat.Get<bool>(me, "isTumbling") || (tumble != null && Compat.Get<bool>(tumble, "isTumbling")));
        }

        /// <summary>Knocked over (by an own special, an explosion …): stand up again before the next check.</summary>
        private IEnumerator StStandUp()
        {
            if (!LocalTumbling()) yield break;
            var tumble = Compat.Get<Component>(GameRefs.LocalAvatar, "tumble");
            for (float t = 0f; t < 4f && LocalTumbling(); t += 0.25f)
            {
                Compat.Call(tumble, "TumbleOverrideTime", 0f);
                Compat.Call(tumble, "TumbleRequest", false, false);
                yield return new WaitForSeconds(0.25f);
            }
            yield return new WaitForSeconds(0.5f);
        }

        /// <summary>How much of the monster body the third-person camera shows: 2 = all of it, 1 = partly, 0 = nothing.</summary>
        private Vector3 StLastCentre;

        private int MonsterOnScreen(out string where)
        {
            where = "-";
            var cam = GameRefs.MainCamera;
            if (cam == null || _monster == null) return 0;
            Bounds b = default; bool any = false;
            foreach (var r in _monster.GetComponentsInChildren<Renderer>(false))
            {
                if (r == null || !r.enabled || r.forceRenderingOff || r is ParticleSystemRenderer) continue;
                if (any) b.Encapsulate(r.bounds); else { b = r.bounds; any = true; }
            }
            if (!any) return 0;
            // the third-person camera is only moved back while it renders: measure from there
            var camT = cam.transform;
            Vector3 saved = camT.position;
            if (ThirdPersonCamera.Working) camT.position = saved + ThirdPersonCamera.LastOffset;
            int inside = 0, total = 0;
            Vector3 vc;
            try
            {
                vc = cam.WorldToViewportPoint(b.center);
            StLastCentre = vc;
                for (int k = 0; k < 9; k++)
                {
                    Vector3 p = k == 8 ? b.center : b.center + Vector3.Scale(b.extents, new Vector3((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1));
                    var vp = cam.WorldToViewportPoint(p);
                    total++;
                    if (vp.z > 0.2f && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f) inside++;
                }
            }
            finally { camT.position = saved; }
            where = $"centre on screen ({vc.x:0.00}, {vc.y:0.00}) {vc.z:0.0} m from the camera, {inside}/{total} points in the picture";
            return inside == 0 ? 0 : vc.z > 0.5f && vc.x > 0.02f && vc.x < 0.98f && vc.y > 0.02f && vc.y < 0.98f ? 2 : 1;
        }

        private IEnumerator StMonsterSweep()
        {
            var catalog = MonsterCatalog.Entries;
            int good = 0;
            var bad = new List<string>();
            var specialErrors = new List<string>();
            var notFired = new List<string>();
            var knocked = new List<string>();
            var partly = new List<string>();
            var low = new List<string>();
            bool overlay = _debugOverlay;
            Vector3 home = PlayerController.instance != null ? PlayerController.instance.transform.position : SeekerPosition();
            for (int i = 0; i < catalog.Count; i++)
            {
                if (!RoundActive || Seeker == null) { bad.Add("round ended at " + catalog[i].Name); break; }
                _phaseEndTime = Mathf.Max(_phaseEndTime, Time.time + 60f);
                ClearAbilities();
                ClearDummies();
                yield return StStandUp();
                TeleportLocal(home); // specials (charge, launch …) move the monster – every monster gets the same spot
                string name = catalog[i].Name;
                SwitchMonster(name);
                _debugOverlay = false;
                yield return new WaitForSeconds(1.5f);
                if (_monster == null) { bad.Add(name + ": not built"); continue; }
                _monster.VisibleStats(out int drawn, out Vector3 size, out float dist);
                int onScreen = MonsterOnScreen(out string where);
                bool ok = !_monster.IsFallback && drawn > 0 && size.magnitude > 0.3f && size.magnitude < 40f && dist >= 0f && dist < 3f && onScreen > 0;
                if (onScreen == 1) partly.Add(name);
                if (StLastCentre.y < 0.15f) low.Add($"{name} ({StLastCentre.y:0.00})");
                string anim = _monster.Clips != null ? "clips" : _monster.Profile != null && _monster.Profile.Proc.Count > 0 ? "procedural" : "none";
                StLine(ok ? "OK" : "FAIL", "monster " + name,
                    $"{(_monster.IsFallback ? "FALLBACK body, " : "")}{drawn} renderers drawn, size {size.x:0.0}x{size.y:0.0}x{size.z:0.0}, {dist:0.0} m from the player, {where}, animation {anim}, special {_monster.Ability}, 3rd person cam {ThirdPersonCamera.Working}, knocked over {LocalTumbling()}");
                if (ok) good++; else bad.Add(name);
                Shot($"m{i + 1:00}_{name}");
                yield return null;
                _debugOverlay = overlay;

                // special: must fire and run without an error
                string errBefore = _lastError;
                _specialReadyAt = 0f;
                SpawnDummyAt(SeekerPosition() + Vector3.forward * 3f);
                TriggerSpecial();
                if (_specialReadyAt <= 0f) notFired.Add($"{name} ({_monster.Ability})");
                yield return new WaitForSeconds(2.5f);
                if (_lastError != errBefore) specialErrors.Add($"{name} ({_monster?.Ability}): {_lastError}");
                if (LocalTumbling()) knocked.Add($"{name} ({_monster?.Ability})");
                if (Bashing) Send(MsgBashStop);
                _laserEndTime = -1f;
                yield return new WaitForSeconds(0.5f);
            }
            _debugOverlay = overlay;
            ClearAbilities();
            ClearDummies();
            Check("mo-visible", bad.Count == 0, $"{good}/{catalog.Count} monsters built visibly and on screen" + (bad.Count > 0 ? " – problems: " + string.Join(", ", bad) : ""));
            Check("mo-specials", specialErrors.Count == 0 && notFired.Count == 0,
                specialErrors.Count == 0 && notFired.Count == 0 ? $"all {catalog.Count} specials fired without an error"
                    : string.Join("; ", specialErrors.Concat(notFired.Select(n => "did not fire: " + n))));
            Check("mo-framing", low.Count == 0, low.Count == 0 ? "every monster's middle is above the hotbar (lower 15 % of the picture)"
                : "middle of the body in the lower 15 % of the picture (behind the hotbar): " + string.Join(", ", low));
            if (partly.Count > 0) Info("mo-partly", "only partly in the picture (looking straight ahead): " + string.Join(", ", partly));
            Check("mo-knocked", knocked.Count == 0, knocked.Count == 0 ? "no monster knocks itself over with its own special"
                : "monster lay knocked over 2.5 s after its own special: " + string.Join(", ", knocked));
        }
    }
}

namespace HideAndSeekMonster
{
    /// <summary>Self test only: who knocks the monster over? Logs the caller when the local monster starts tumbling.</summary>
    [HarmonyLib.HarmonyPatch]
    internal static class SelfTestTumbleDiag
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "TumbleRequest", "TumbleSet" })
            {
                var m = HarmonyLib.AccessTools.Method(typeof(PlayerTumble), name);
                if (m != null) yield return m;
            }
        }

        private static float _loggedAt;

        private static void Prefix(PlayerTumble __instance, bool _isTumbling)
        {
            if (!_isTumbling || !HideAndSeekManager.SelfTestRunning || UnityEngine.Time.time < _loggedAt) return;
            var mgr = HideAndSeekManager.Instance;
            var seeker = mgr != null ? mgr.Seeker : null;
            if (seeker == null || !GameRefs.IsLocal(seeker) || Compat.Get<PlayerTumble>(seeker, "tumble") != __instance) return;
            _loggedAt = UnityEngine.Time.time + 1f;
            var st = new System.Diagnostics.StackTrace(2, false);
            var frames = new System.Collections.Generic.List<string>();
            for (int i = 0; i < st.FrameCount && frames.Count < 6; i++)
            {
                var m = st.GetFrame(i).GetMethod();
                if (m != null) frames.Add(m.DeclaringType?.Name + "." + m.Name);
            }
            Plugin.Log.LogWarning("[SelfTest] monster knocked over by: " + string.Join(" <- ", frames));
        }
    }

    /// <summary>Self test only: name of the thing that hurts the monster.</summary>
    [HarmonyLib.HarmonyPatch(typeof(HurtCollider), "PlayerHurt")]
    internal static class SelfTestHurtDiag
    {
        private static void Prefix(HurtCollider __instance, PlayerAvatar _player)
        {
            var mgr = HideAndSeekManager.Instance;
            if (!HideAndSeekManager.SelfTestRunning || mgr == null || _player == null || _player != mgr.Seeker || MonsterHurtFilter.IsOurs(__instance)) return;
            var root = __instance.transform.root;
            Plugin.Log.LogWarning($"[SelfTest] monster hit by hurt collider '{__instance.name}' (object '{(root != null ? root.name : "-")}')");
        }
    }
}
