using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Photon.Pun;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>
    /// Two-player self test: two game windows on one PC (LocalMultiplayer). Start them with the command line argument
    /// "--hns-selftest host" and "--hns-selftest client" (tools/selftest-mp.ps1 does that). The host window hosts a
    /// lobby, starts real rounds (no test mode) as the monster and drives everything; the client window joins and plays
    /// the hider. The host sends commands over the mod's network messages (type 34), the hider does them and reports
    /// back. Checks: item picker on the second PC, free item into the hider's inventory, hider camera (V, wall,
    /// automatically back after dying), attack on a real hider, revive message + points, no enemies after the round,
    /// used-up / left-behind / weapon items coming back, points kept on a map change and reset with a new lobby.
    /// </summary>
    public partial class HideAndSeekManager
    {
        private const int MsgSelfTest = 34;

        internal static bool SelfTestRealRounds;   // multiplayer test: real rounds even with TestMode on
        private bool _stHoldRound;                  // the only hider may die without ending the round
        private static int _stRevivedSeen;
        private int _stLastOwned = -1;
        private readonly HashSet<string> _stAcks = new HashSet<string>();
        private float _stLastCmdAt;
        private bool _stLevelOk;

        private static string _stRole;
        /// <summary>"host" / "client" from the command line, null without.</summary>
        internal static string SelfTestRole
        {
            get
            {
                if (_stRole != null) return _stRole == "" ? null : _stRole;
                _stRole = "";
                var args = System.Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                    if (args[i] == "--hns-selftest") _stRole = args[i + 1].ToLowerInvariant();
                return _stRole == "" ? null : _stRole;
            }
        }

        // ------------------------------------------------------------------ messages
        private void OnSelfTestMsg(object[] data)
        {
            string kind = (string)data[2], a = (string)data[3], b = data.Length > 4 ? (string)data[4] : "";
            if (kind == "cmd" && SelfTestRole == "client")
            {
                _stLastCmdAt = Time.realtimeSinceStartup;
                StartCoroutine(StClientCmd(a, b));
            }
            else if (kind == "pos" && IsStHost)
            {
                _stPos = StVec(a); _stFwd = StVec(b);
            }
            else if (kind == "rep" && IsStHost)
            {
                if (a == "ack") { _stAcks.Add(b); return; }
                int c = b.IndexOf(": ");
                string id = c > 0 ? b.Substring(0, c) : b, detail = c > 0 ? b.Substring(c + 2) : "";
                if (a == "INFO") Info("[Hider] " + id, detail);
                else Check("[Hider] " + id, a == "OK", detail);
            }
        }

        private void Rep(string kind, string id, string detail)
        {
            StLine(kind, id, detail); // also in the client's own log
            Send(MsgSelfTest, "rep", kind, id + ": " + detail);
        }

        private void RepCheck(string id, bool ok, string detail) => Rep(ok ? "OK" : "FAIL", id, detail);

        /// <summary>Host: send a command to the hider and wait until it is done.</summary>
        private IEnumerator StCmd(string cmd, string arg = "", float timeout = 20f)
        {
            string key = cmd + "|" + arg;
            _stAcks.Remove(key);
            Send(MsgSelfTest, "cmd", cmd, arg);
            yield return WaitUntil(() => _stAcks.Contains(key), timeout);
            if (!_stAcks.Contains(key)) Info("cmd", $"hider did not answer '{cmd} {arg}' in {timeout:0} s");
        }

        // ------------------------------------------------------------------ client (hider)
        private IEnumerator StClientRun()
        {
            SelfTestRunning = true;
            SelfTestRealRounds = true;
            Info("start", $"two-player test, HIDER window, Hide 'n Seek {Plugin.Version}");
            yield return WaitUntil(() => SafeBool(() => SemiFunc.IsMainMenu() && MenuManager.instance != null && MainMenuOpen.instance != null), 240f);
            yield return new WaitForSeconds(6f);
            var page = Object.FindObjectOfType<MenuPageMain>();
            Plugin.Log.LogInfo("[SelfTest] hider: joining the host's lobby");
            if (page != null) Compat.Call(page, "ButtonEventJoinGame");
            else Plugin.Log.LogWarning("[SelfTest] hider: main menu page not found");
            _stLastCmdAt = Time.realtimeSinceStartup;
            // do what the host says; give up after 10 minutes without a command
            while (Time.realtimeSinceStartup - _stLastCmdAt < 600f) yield return new WaitForSeconds(1f);
            Plugin.Log.LogWarning("[SelfTest] hider: no command for 10 minutes – quitting");
            Application.Quit();
        }

        private IEnumerator StClientCmd(string cmd, string arg)
        {
            var me = GameRefs.LocalAvatar;
            switch (cmd)
            {
                case "lists":
                {
                    _freeItemList = null;
                    var own = FreeItemList();
                    var shown = OrHost(own, _hostHider, "hider");
                    RepCheck("it-list", shown.Count > 0, $"picker on the second PC shows {shown.Count} items (own list {own.Count}, host's list {_hostHider.Count})");
                    break;
                }
                case "freeitem":
                {
                    _stLastOwned = -1;
                    Send(MsgFreeItem, arg);
                    _freeItemTaken = true;
                    yield return WaitUntil(() => _stLastOwned >= 0, 6f);
                    yield return new WaitForSeconds(2.5f);
                    var pv = _stLastOwned >= 0 ? PhotonView.Find(_stLastOwned) : null;
                    var eq = pv != null ? EqOf(pv.gameObject) : null;
                    RepCheck("it-inv", eq != null && eq.IsEquipped(), $"'{ItemLabel(arg)}' {(pv == null ? "never arrived" : eq != null && eq.IsEquipped() ? "jumped into the hider's inventory" : "is NOT in the inventory")}");
                    break;
                }
                case "monready": case "attack": case "special": case "tornado": case "pos": case "startweapon": case "fire":
                    yield return StClientCmd2(cmd, arg);
                    break;
                case "hello":
                    break;
                case "pickdone":
                    _freeItemTaken = true;
                    break;
                case "skiphide":
                    if (RoundActive && Phase == Phase.Hiding) { _pickEndAt = 0f; _phaseEndTime = Time.time; }
                    break;
                case "cam":
                {
                    _hiderThirdPerson = true;
                    yield return new WaitForSeconds(1.5f);
                    int parts = _ownBodyModes.Count;
                    bool on = ThirdPersonCamera.Working && parts > 0;
                    _debugOverlay = false;
                    Shot("hider_third_person");
                    yield return null;
                    RepCheck("cam-on", on, $"third person {ThirdPersonCamera.Working}, {parts} robot parts visible");

                    // wall: back to the nearest real level wall, 1 m away – the wall must be inside the camera's normal
                    // distance (else nothing is tested) and the camera must stay in front of it
                    Vector3 chest = GameRefs.MainCamera.transform.position; // eye height: walls can lean
                    float best = 99f; Vector3 normal = Vector3.zero, hitPoint = Vector3.zero;
                    for (int k = 0; k < 32; k++)
                        foreach (var h in Physics.RaycastAll(chest, Quaternion.Euler(0, k * 11.25f, 0) * Vector3.forward, 10f, ~0, QueryTriggerInteraction.Ignore))
                            if (h.distance < best && Mathf.Abs(h.normal.y) < 0.2f && ThirdPersonCamera.IsLevel(h.collider)) { best = h.distance; normal = h.normal; hitPoint = h.point; }
                    if (best > 90f) { Rep("FAIL", "cam-wall", "no wall within 10 m – could not be tested"); }
                    else
                    {
                        normal.y = 0; normal.Normalize();
                        Vector3 stand = hitPoint + normal * 1f; stand.y = PlayerController.instance.transform.position.y + 0.1f;
                        for (int k = 0; k < 10; k++)
                        {
                            if (k == 0) TeleportLocal(stand);
                            Compat.Call(Compat.Static("CameraAim", "Instance"), "SetPlayerAim", Quaternion.LookRotation(normal), true);
                            yield return new WaitForSeconds(0.2f);
                        }
                        var cam = GameRefs.MainCamera;
                        var off = ThirdPersonCamera.LastOffset;
                        float wall = 99f;
                        string wallName = "-";
                        foreach (var h in Physics.RaycastAll(cam.transform.position, -cam.transform.forward, 5f, ~0, QueryTriggerInteraction.Ignore))
                            if (h.distance < wall && ThirdPersonCamera.IsLevel(h.collider)) { wall = h.distance; wallName = h.collider.name; }
                        float back = Vector3.Dot(off, -cam.transform.forward);
                        bool blocked = wall < ThirdPersonCamera.Distance; // otherwise the wall doesn't matter
                        bool inside = Physics.OverlapSphere(cam.transform.position + off, 0.05f, ~0, QueryTriggerInteraction.Ignore).Any(ThirdPersonCamera.IsLevel);
                        // nothing of the level between the head and the camera (the camera sits higher, walls can lean)
                        bool clear = !Physics.RaycastAll(cam.transform.position, off.normalized, off.magnitude, ~0, QueryTriggerInteraction.Ignore).Any(h => ThirdPersonCamera.IsLevel(h.collider));
                        Shot("hider_wall");
                        yield return null;
                        RepCheck("cam-wall", blocked && clear && !inside,
                            $"wall '{wallName}' {wall:0.00} m behind the head, camera wants {ThirdPersonCamera.Distance:0.00} m and is {back:0.00} m back, free line of sight {clear}, inside geometry {inside}");
                    }
                    _debugOverlay = true;

                    _hiderThirdPerson = false;
                    yield return new WaitForSeconds(1f);
                    RepCheck("cam-off", !ThirdPersonCamera.Active && _ownBodyModes.Count == 0, $"first person again, robot parts visible {_ownBodyModes.Count}");
                    _hiderThirdPerson = true; // for the check after dying
                    yield return new WaitForSeconds(0.5f);
                    break;
                }
                case "tp":
                {
                    var p = arg.Split(';').Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                    TeleportLocal(new Vector3(p[0], p[1], p[2]));
                    yield return new WaitForSeconds(0.5f);
                    break;
                }
                case "camauto":
                    RepCheck("cam-auto", !ThirdPersonCamera.Active && _ownBodyModes.Count == 0, $"dead hider: third person {ThirdPersonCamera.Active}, robot parts visible {_ownBodyModes.Count}");
                    break;
                case "revive": // the host has revived us
                    yield return WaitUntil(() => IsAlive(GameRefs.LocalAvatar), 6f);
                    yield return new WaitForSeconds(1.5f);
                    Rep("INFO", "revived", $"alive again {IsAlive(GameRefs.LocalAvatar)}, view after revive: {(ThirdPersonCamera.Active ? "third" : "first")} person");
                    break;
                case "revmsg":
                    RepCheck("rv-msg", _stRevivedSeen > 0, $"\"… was revived!\" seen {_stRevivedSeen}x on the hider's PC");
                    break;
                case "unequip":
                    try { Inventory.instance?.ForceUnequip(); } catch { /* empty */ }
                    yield return new WaitForSeconds(1.5f);
                    break;
                case "equip":
                {
                    var pv = PhotonView.Find(int.Parse(arg));
                    if (pv != null) yield return EquipNow(EqOf(pv.gameObject));
                    yield return new WaitForSeconds(1.5f);
                    Rep("INFO", "equip", $"'{(pv != null ? pv.name : "-")}' in the inventory {(pv != null && EqOf(pv.gameObject) != null && EqOf(pv.gameObject).IsEquipped())}");
                    break;
                }
                case "camend":
                    RepCheck("cam-end", !RoundActive && !ThirdPersonCamera.Active && _ownBodyModes.Count == 0, $"round over: third person {ThirdPersonCamera.Active}, robot parts visible {_ownBodyModes.Count}");
                    break;
                case "vote":
                {
                    var p = arg.Split(';').Select(int.Parse).ToArray();
                    Send(MsgVote, p[0], p[1]);
                    break;
                }
                case "score":
                {
                    string n = NameOf(me);
                    int i = System.Array.IndexOf(_sbNames, n);
                    Rep("INFO", "score", i < 0 ? $"'{n}' not on the scoreboard" : $"hider sees: round +{_sbRound[i]}, total {_sbTotal[i]}");
                    // the F8 menu of a player who isn't host: volume slider wide enough to use
                    _rulesW = 0f;
                    _menuOpen = true;
                    yield return new WaitForSeconds(0.5f);
                    Shot("hider_menu");
                    yield return null; yield return null;
                    _menuOpen = false;
                    RepCheck("menu-volume", !IsHost && _rulesW > 150f, $"menu of a player who isn't host: volume slider {_rulesW:0} px wide (screenshot hider_menu)");
                    break;
                }
                case "done":
                    Send(MsgSelfTest, "rep", "ack", cmd + "|" + arg);
                    yield return new WaitForSeconds(2f);
                    Plugin.Log.LogInfo("[SelfTest] hider: done – quitting");
                    Application.Quit();
                    yield break;
            }
            Send(MsgSelfTest, "rep", "ack", cmd + "|" + arg);
        }

        // ------------------------------------------------------------------ host (monster)
        private PlayerAvatar StOther() => AllPlayers().FirstOrDefault(p => !GameRefs.IsLocal(p));

        private bool OwnedBy(string key, int actor, out int viewId)
        {
            viewId = -1;
            foreach (var kv in _hostItemKey)
                if (kv.Value == key && _itemOwner.TryGetValue(kv.Key, out int a) && a == actor && PhotonView.Find(kv.Key) != null) { viewId = kv.Key; return true; }
            return false;
        }

        private IEnumerator StWaitRound(float timeout)
        {
            yield return WaitUntil(() => RoundActive && Phase == Phase.Hiding, timeout);
            _choiceOpen = false;
        }

        /// <summary>Hiding over for everyone, the hunt runs.</summary>
        private IEnumerator StMpToHunt()
        {
            _freeItemTaken = true;
            yield return StCmd("pickdone");
            yield return WaitUntil(() => !Picking, 30f);
            Send(MsgDebug, DbgSkipHide, Vector3.zero);
            yield return WaitUntil(() => RoundActive && Phase == Phase.Hunting, 5f);
        }

        private IEnumerator StKillHider(PlayerAvatar h, List<string> log)
        {
            var cam = GameRefs.ViewTransform(Seeker);
            Vector3 f = cam != null ? cam.forward : Seeker.transform.forward; f.y = 0; f = f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward;
            Vector3 p = SeekerPosition() + f * 1.4f + Vector3.up * 0.2f;
            yield return StCmd("tp", string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0};{1};{2}", p.x, p.y, p.z));
            yield return new WaitForSeconds(1f);
            var grabber = Compat.Static("PhysGrabber", "instance");
            for (int i = 0; i < 10 && IsAlive(h); i++)
            {
                _attackReadyAt = 0f;
                LookAway(grabber);
                log.Add(TryLocalAttack());
                yield return new WaitForSeconds(0.6f);
            }
            yield return new WaitForSeconds(1f);
        }

        /// <summary>Like the defibrillator: the host revives the hider (only the host may – the game's ReviveRPC is
        /// master-only).</summary>
        private IEnumerator StHostRevive(PlayerAvatar h)
        {
            if (h != null && !IsAlive(h)) Compat.Call(h, "Revive", false);
            yield return WaitUntil(() => IsAlive(h), 8f);
            yield return new WaitForSeconds(2f); // RecordEliminations + the message
            Info("mp-revive", $"hider alive again on the host: {IsAlive(h)}");
        }

        /// <summary>The hider really uses a health pack (hurt first, then the item's own toggle – like pressing E).</summary>
        private IEnumerator StUsePack(PlayerAvatar h, int view, string id)
        {
            var pv = PhotonView.Find(view);
            HostDamage(h, 40, "self test");
            yield return new WaitForSeconds(1.5f);
            int before = GameHealth(h);
            var toggle = pv != null ? pv.GetComponent<ItemToggle>() : null;
            if (toggle != null) toggle.ToggleItem(true, h.photonView.ViewID);
            yield return new WaitForSeconds(2.5f);
            pv = PhotonView.Find(view);
            Check(id, toggle != null && GameHealth(h) > before && (pv == null || IsSpent(pv)),
                $"health pack really used: {before} -> {GameHealth(h)} HP, object afterwards: {(pv == null ? "gone" : IsSpent(pv) ? "empty shell" : "still full")}");
        }

        private int EnemiesActive()
        {
            try { return EnemyDirector.instance.enemiesSpawned.Count(e => e != null && e.Spawned && !IsSummoned(e) && !IsDebugSpawned(e)); }
            catch { return 0; }
        }

        /// <summary>Host: after a round – skip the hiding spots, vote (volunteer + map), count game enemies until the next round.</summary>
        private IEnumerator StMpAfterRound(int mapVote, int[] enemiesMax)
        {
            yield return WaitUntil(() => Inspecting, 10f);
            yield return new WaitForSeconds(3f);
            enemiesMax[0] = Mathf.Max(enemiesMax[0], EnemiesActive());
            if (mapVote == 0)
            {
                // hurt and killed while everyone looks at the hiding spots: healed / revived by itself
                var h = StOther();
                Send(MsgDamage, h.photonView.ViewID, 40, 60);
                yield return WaitUntil(() => GameHealth(h) < 100, 3f);
                int hurt = GameHealth(h);
                yield return WaitUntil(() => GameHealth(h) >= 100, 5f);
                int healed = GameHealth(h);
                Send(MsgKill, h.photonView.ViewID);
                yield return WaitUntil(() => !IsAlive(h), 5f);
                bool died = !IsAlive(h);
                yield return WaitUntil(() => IsAlive(h) && GameHealth(h) >= 100, 15f);
                Check("ar-heal", hurt < 100 && healed >= 100 && died && IsAlive(h) && GameHealth(h) >= 100, $"after the round: {hurt} → {healed} HP; killed {died}, alive again {IsAlive(h)} with {GameHealth(h)} HP; time left {_inspectEndAt - Time.time:0} s");
            }
            Send(MsgVote, VoteSkip, 1);
            yield return StCmd("vote", $"{VoteSkip};1");
            yield return WaitUntil(() => _voteOpen, 20f);
            yield return new WaitForSeconds(3f); // every PC sends its default vote ("stay") when the vote opens – vote after that
            Send(MsgVote, 0, 1);              // the host volunteers as the next monster
            Send(MsgVote, 1, mapVote);
            yield return StCmd("vote", $"1;{mapVote}");
            float end = Time.realtimeSinceStartup + 120f;
            while (!RoundActive && Time.realtimeSinceStartup < end)
            {
                enemiesMax[0] = Mathf.Max(enemiesMax[0], EnemiesActive());
                yield return new WaitForSeconds(1f);
            }
        }

        private IEnumerator StMpHostRun(bool second)
        {
            SelfTestRunning = true;
            SelfTestRealRounds = true;
            Info("start", $"two-player test, MONSTER window (host), Hide 'n Seek {Plugin.Version}, game build {Application.version}");
            var mode = Plugin.Mode.Value;
            Plugin.Mode.Value = GameMode.Monster;
            yield return StStep("mp-lobby", StMpLobby());
            if (_stLevelOk && StOther() != null)
            {
                yield return StStep("mp-rounds", second ? StMpRounds2() : StMpRounds());
            }
            _stHoldRound = false;
            Plugin.Mode.Value = mode;
            if (RoundActive && IsHost) HostEnd(Winner.Aborted, false);
            yield return StCmd("done", "", 5f);

            // a new lobby resets points and item owners
            if (!second) yield return StStep("lb-reset", StMpLobbyReset());
            yield return StFinish();
        }

        private IEnumerator StMpLobby()
        {
            yield return WaitUntil(() => SafeBool(() => SemiFunc.IsMainMenu() && MenuManager.instance != null && MainMenuOpen.instance != null), 240f);
            yield return new WaitForSeconds(4f);
            Plugin.Log.LogInfo("[SelfTest] host: hosting a lobby");
            SemiFunc.MenuActionHostGame();
            _stSave = Compat.Get<string>(StatsManager.instance, "saveFileCurrent");
            yield return WaitUntil(() => SafeBool(SemiFunc.RunIsLobbyMenu), 120f);
            // tools/selftest-mp.ps1 starts the hider window at this line: only when the room really exists, otherwise it
            // tries the lobby of the previous run
            // hosting first asks for a lobby password: confirm it without one
            for (float t = 0f; t < 60f && !PhotonNetwork.InRoom; t += 1f)
            {
                var pw = Object.FindObjectOfType<MenuPagePassword>();
                if (pw != null) { Plugin.Log.LogInfo("[SelfTest] host: no lobby password"); Compat.Call(pw, "ConfirmButton"); }
                yield return new WaitForSeconds(1f);
            }
            if (!PhotonNetwork.InRoom) { Check("mp-online", false, "Steam / Photon did not open a lobby within 60 s – nothing tested, please run again"); yield break; }
            yield return new WaitForSeconds(2f);
            Plugin.Log.LogInfo($"[SelfTest] host: lobby is open ({PhotonNetwork.InRoom}) – waiting for the hider window");
            yield return WaitUntil(() => AllPlayers().Count >= 2, 300f);
            if (!Check("mp-join", AllPlayers().Count >= 2, $"{AllPlayers().Count} players in the lobby")) yield break;
            yield return new WaitForSeconds(5f);
            yield return StCmd("hello", "", 60f); // the hider window has finished joining
            if (!Check("mp-hello", _stAcks.Contains("hello|"), "the hider window answers in the lobby")) yield break;
            yield return new WaitForSeconds(3f);
            // the lobby doesn't take a start while a player is still joining – and must not take one now either
            HostStartRound();
            Check("mp-no-lobby-round", !RoundActive, "no round can be started in the lobby");
            var lobby = Object.FindObjectOfType<MenuPageLobby>();
            Compat.Call(lobby, "ButtonStart");
            // while it loads: a round must not start
            yield return WaitUntil(() => InLevel() && !LevelLoaded(), 60f);
            HostStartRound();
            Check("mp-loading", InLevel() && !RoundActive, $"start refused while the level is loading (loaded {LevelLoaded()})");
            yield return WaitUntil(() => InLevel() && LevelLoaded(), 150f);
            yield return new WaitForSeconds(8f);
            _stLevelOk = Check("mp-level", InLevel() && LevelLoaded() && AllPlayers().Count >= 2, $"loaded {LevelLoaded()}, state '{SafeStr(() => LevelGenerator.Instance.State.ToString())}', level '{SafeStr(() => RunManager.instance.levelCurrent.name)}' with {AllPlayers().Count} players");
            Shot("mp_00_level");
        }

        private IEnumerator StMpRounds()
        {
            var hider = StOther();
            int hiderActor = ActorOf(hider);
            string hiderName = NameOf(hider);
            _freeItemList = null;
            var hiderItems = FreeItemList();
            string hp = hiderItems.FirstOrDefault(k => ItemLabel(k).ToLowerInvariant().Contains("health") && PrefabHasEquip(ItemOf(k)));
            string hp2 = hiderItems.FirstOrDefault(k => k != hp && ItemLabel(k).ToLowerInvariant().Contains("health") && PrefabHasEquip(ItemOf(k)));
            string defib = StatsManager.instance.itemDictionary.Where(kv => Usable(kv.Value) && IsDefibrillator(kv.Value)).Select(kv => kv.Key).FirstOrDefault();
            string tranq = hiderItems.FirstOrDefault(k => ItemLabel(k).ToLowerInvariant().Contains("tranq"));
            Info("mp-items", $"health packs '{hp}' / '{hp2}', tranq '{tranq}', defibrillator '{defib}'");
            if (!Check("mp-items", hp != null && hp2 != null && tranq != null && defib != null, "all test items found")) yield break;
            var enemiesMax = new int[1];

            // ================= round 1: free item, hider camera, attack, revive, points =================
            _selectedViewId = GameRefs.LocalAvatar.photonView.ViewID;
            _selectedMonster = "Robe";
            HostStartRound();
            yield return StWaitRound(10f);
            _stHoldRound = true;
            if (!Check("mp-round1", RoundActive && Seeker != null && GameRefs.IsLocal(Seeker), $"real round (test mode {_roundTest}), monster: host")) yield break;
            yield return StCmd("lists");
            if (hp != null) yield return StCmd("freeitem", hp);
            if (tranq != null) { _hostFreeItemGiven.Clear(); HostGiveFreeItem(hiderActor, tranq); } // a weapon as well
            yield return new WaitForSeconds(3f);
            Check("mp-owner", hp != null && OwnedBy(hp, hiderActor, out _) && (tranq == null || OwnedBy(tranq, hiderActor, out _)),
                $"host knows the hider owns '{hp}' and '{tranq}'");
            yield return StMpToHunt();
            yield return StCmd("skiphide");

            // the hider uses both up: out of the inventory, gone on this map
            yield return StCmd("unequip");
            // tranq in the hider's hand: normal battery (no 2 shot limit any more)
            if (OwnedBy(tranq, hiderActor, out int tqRule))
            {
                var tq = PhotonView.Find(tqRule);
                Compat.Set(tq.GetComponent<PhysGrabObject>(), "lastPlayerGrabbing", hider);
                var bat = tq.GetComponentInChildren<ItemBattery>();
                float e0 = Compat.Get<float>(bat, "batteryLife");
                bat.RemoveFullBar(1);
                float e1 = Compat.Get<float>(bat, "batteryLife");
                Check("ammo-hider", e1 < e0, $"tranq held by the hider uses its battery: {e0:0}→{e1:0}");
            }
            else Check("ammo-hider", false, "the hider's tranq is missing");
            _phaseEndTime = Time.time + 280f; // enough time for all checks (RoundTime may be short)
            if (OwnedBy(hp, hiderActor, out int hpView)) yield return StUsePack(hider, hpView, "it-use");
            if (tranq != null && OwnedBy(tranq, hiderActor, out int tqView)) PhotonNetwork.Destroy(PhotonView.Find(tqView).gameObject);
            yield return new WaitForSeconds(1.5f);

            yield return StCmd("cam", "", 30f);
            var attacks = new List<string>();
            yield return StKillHider(hider, attacks);
            bool dead1 = !IsAlive(hider);
            Check("mo-hider", dead1, $"the monster's attack killed the real hider ({string.Join(",", attacks)})");
            Shot("mp_01_hider_dead");
            if (dead1) yield return StCmd("camauto");
            yield return new WaitForSeconds(1f);
            // the real defibrillator next to the head: it revives by itself
            int deadHits = attacks.Count(a => a == "ok");
            var head = Compat.Get<Component>(hider, "playerDeathHead");
            if (head != null) SpawnPrefabAt(ItemLabel(defib), ItemOf(defib).prefab, head.transform.position + Vector3.up * 0.8f + Seeker.transform.right * 0.6f, true);
            yield return WaitUntil(() => IsAlive(hider), 40f);
            yield return new WaitForSeconds(3f);
            Check("rv-defib", IsAlive(hider), $"the real defibrillator revived the hider ({GameHealth(hider)} HP)");
            if (!IsAlive(hider)) yield return StHostRevive(hider);
            yield return StCmd("revive");
            yield return StCmd("revmsg");
            // second death + revive: the monster still gets only 1 point for this hider
            attacks.Clear();
            int hpRevived = GameHealth(hider);
            yield return StKillHider(hider, attacks);
            bool dead2 = !IsAlive(hider);
            int hits = attacks.Count(a => a == "ok"), wantHits = Mathf.CeilToInt(hpRevived / (float)Plugin.AttackDamage.Value);
            Check("rv-hp", dead2 && hits == wantHits, $"revived hider with {hpRevived} HP died after {hits} hits of {Plugin.AttackDamage.Value} (expected {wantHits}; first death {deadHits})");
            yield return new WaitForSeconds(1f);
            yield return StHostRevive(hider);
            yield return StCmd("revive");
            Info("mp-deaths", $"hider died twice: {dead1}/{dead2}, alive now {IsAlive(hider)}");

            // end of the round – the revived hider survived
            _stHoldRound = false;
            _phaseEndTime = Time.time;
            yield return WaitUntil(() => !RoundActive, 10f);
            yield return new WaitForSeconds(2f);
            yield return StCmd("camend");
            int hi = System.Array.IndexOf(_sbNames, hiderName), si = System.Array.IndexOf(_sbNames, NameOf(GameRefs.LocalAvatar));
            int hPts = hi >= 0 ? _sbRound[hi] : -1, sPts = si >= 0 ? _sbRound[si] : -1;
            Check("rv-score", hPts == 1, $"revived hider survived: +{hPts} (survivor points with 1 hider = 1, dead = 0)");
            Check("rv-hunter", sPts == 1, $"monster: +{sPts} for a hider who died twice (expected 1)");
            yield return StCmd("score");

            // ================= after round 1: stay on the map =================
            yield return StMpAfterRound(0, enemiesMax);
            yield return StWaitRound(30f);
            Check("mp-round2", RoundActive && Seeker != null && GameRefs.IsLocal(Seeker), "next round started by itself, host is the monster again (volunteered)");
            if (!RoundActive) yield break;

            // ================= round 2 (same map) =================
            yield return new WaitForSeconds(2f);
            Check("it-used", hp == null || !OwnedBy(hp, hiderActor, out _), $"used-up '{hp}' did not come back on the same map");
            Check("it-weapon", tranq == null || OwnedBy(tranq, hiderActor, out _), $"used weapon '{tranq}' came back to the hider");
            yield return StCmd("freeitem", hp); // a new health pack – stays unused
            _hostFreeItemGiven.Clear(); HostGiveFreeItem(hiderActor, hp2); // and one that gets used before the map change
            yield return new WaitForSeconds(3f);
            yield return StMpToHunt();
            yield return StCmd("skiphide");
            _phaseEndTime = Time.time + 120f;
            yield return StCmd("unequip"); // dropped and left on this map
            if (OwnedBy(hp2, hiderActor, out int hp2View)) yield return StUsePack(hider, hp2View, "it-use2");
            else Check("it-use2", false, $"'{hp2}' never arrived");
            // the tranq travels in the inventory
            if (OwnedBy(tranq, hiderActor, out int tq2)) yield return StCmd("equip", tq2.ToString());
            _phaseEndTime = Time.time;
            yield return WaitUntil(() => !RoundActive, 10f);
            yield return new WaitForSeconds(2f);
            var totalsBefore = new Dictionary<string, int>(_totals);
            int hpViewBefore = -1;
            if (hp != null) OwnedBy(hp, hiderActor, out hpViewBefore);
            string levelBefore = SafeStr(() => RunManager.instance.levelCurrent.name);
            Info("mp-totals", string.Join(", ", totalsBefore.Select(kv => $"{_totalNames[kv.Key]} {kv.Value}")));

            // ================= after round 2: map change by vote =================
            yield return StMpAfterRound(1, enemiesMax);
            Check("ar-enemies", enemiesMax[0] == 0, $"at most {enemiesMax[0]} game enemies while looking at hiding spots, voting and waiting");
            yield return StWaitRound(60f);
            string levelAfter = SafeStr(() => RunManager.instance.levelCurrent.name);
            if (!Check("mp-round3", RoundActive, $"next round started on '{levelAfter}'")) yield break;
            if (!Check("mp-mapchange", levelAfter != levelBefore, $"map changed by the vote: '{levelBefore}' → '{levelAfter}'")) yield break;

            // ================= round 3 (new map) =================
            yield return new WaitForSeconds(3f);
            int hpViewAfter = -1;
            bool back = hp == null || (OwnedBy(hp, hiderActor, out hpViewAfter) && hpViewAfter != hpViewBefore);
            Check("it-left", back, $"unused '{hp}' left on the old map came back to the hider (item {hpViewBefore} → new item {hpViewAfter})");
            Check("it-used-map", !OwnedBy(hp2, hiderActor, out _), $"'{hp2}' used before the map change did not come back on the new map");
            int tqCount = Object.FindObjectsOfType<ItemAttributes>().Count(a => a.item == ItemOf(tranq));
            Check("it-carry", tqCount == 1 && OwnedBy(tranq, hiderActor, out _), $"tranq carried in the inventory over the map change: {tqCount}x on the new map (expected 1)");
            bool same = totalsBefore.Count > 0 && totalsBefore.All(kv => _totals.TryGetValue(kv.Key, out int v) && v == kv.Value);
            Check("lb-keep", same, $"points after the map change: {string.Join(", ", _totals.Select(kv => $"{_totalNames[kv.Key]} {kv.Value}"))}");
            Shot("mp_02_new_map");

            // F7: revive a dead player / heal everyone
            hider = StOther();
            _stHoldRound = true;
            yield return StMpToHunt();
            yield return StCmd("skiphide");
            _phaseEndTime = Time.time + 120f;
            attacks.Clear();
            yield return StKillHider(hider, attacks);
            bool dead3 = !IsAlive(hider);
            DebugReviveAll();
            yield return new WaitForSeconds(5f);
            Check("dbg-revive", dead3 && IsAlive(hider) && GameHealth(hider) >= 100, $"F7 revive all: was dead {dead3}, alive {IsAlive(hider)}, {GameHealth(hider)} HP");
            attacks.Clear();
            yield return StKillHider(hider, attacks);
            bool dead4 = !IsAlive(hider);
            Send(MsgDebug, DbgTeleport, HostFront(1.5f));
            yield return new WaitForSeconds(5f);
            Check("dbg-teleport", dead4 && IsAlive(hider) && FlatDistance(PlayerPos(hider), SeekerPosition()) < 5f, $"F7 all to me: was dead {dead4}, alive {IsAlive(hider)}, {FlatDistance(PlayerPos(hider), SeekerPosition()):0.0} m away");
            _stHoldRound = false;
            HostEnd(Winner.Aborted, false);
            yield return WaitUntil(() => !RoundActive, 10f);
        }

        private IEnumerator StMpLobbyReset()
        {
            int before = _totals.Count;
            Plugin.Log.LogInfo("[SelfTest] host: leaving to the main menu (new lobby)");
            NetworkManager.instance.LeavePhotonRoom(); // like "quit to menu"
            yield return WaitUntil(() => SafeBool(SemiFunc.IsMainMenu), 60f);
            yield return new WaitForSeconds(3f);
            Check("lb-reset", before > 0 && _totals.Count == 0 && _itemOwner.Count == 0, $"points {before} → {_totals.Count} entries, item owners {_itemOwner.Count}");
        }
    }
}
