using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Photon.Pun;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>
    /// Second two-player self test ("--hns-selftest host2" + "client", tools/selftest-mp.ps1 -Test host2): the OTHER
    /// player is the hunter and the host hides. Round 1: the other player as Bowtie (body, camera, tornado, attack on
    /// the host, points). Round 2: Classic – item first, then the start weapon (Prodzap with a gun, infinite), gun limited, a shot that hits, normal shots for the
    /// hider's tranq, hiders can't fire the hunter's gun. Shots go over the network (item toggle, like pressing E).
    /// </summary>
    public partial class HideAndSeekManager
    {
        internal static int StShots; // shots that were really fired on this PC
        private Vector3 _stPos, _stFwd;
        private static bool IsStHost => SelfTestRole == "host" || SelfTestRole == "host2";

        private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        private static string StStr(Vector3 v) => string.Format(Inv, "{0};{1};{2}", v.x, v.y, v.z);
        private static Vector3 StVec(string s)
        {
            var p = s.Split(';').Select(x => float.Parse(x, Inv)).ToArray();
            return new Vector3(p[0], p[1], p[2]);
        }

        // ------------------------------------------------------------------ the other window (hunter)
        private IEnumerator StClientCmd2(string cmd, string arg)
        {
            switch (cmd)
            {
                case "monready":
                {
                    _choiceOpen = false;
                    _thirdPerson = true;
                    yield return new WaitForSeconds(2f);
                    int drawn = 0; Vector3 size = Vector3.zero; float dist = -1f;
                    if (_monster != null) _monster.VisibleStats(out drawn, out size, out dist);
                    int seen = MonsterOnScreen(out string where);
                    Shot("monster_client");
                    yield return null;
                    RepCheck("cl-monster", _monster != null && !_monster.IsFallback && _monster.IsLocalMonster && drawn > 0 && seen > 0 && ThirdPersonCamera.Working && Phase == Phase.Hunting,
                        $"'{_monsterName}', {drawn} parts drawn, {where}, 3rd person {ThirdPersonCamera.Working}, phase {Phase}");
                    break;
                }
                case "pos":
                {
                    var cam = GameRefs.ViewTransform(GameRefs.LocalAvatar);
                    Vector3 f = cam != null ? cam.forward : Vector3.forward; f.y = 0;
                    Send(MsgSelfTest, "pos", StStr(PlayerController.instance.transform.position), StStr(f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward));
                    break;
                }
                case "attack":
                {
                    RepCheck("cl-stands", !LocalTumbling(), $"the monster still stands after its own tornado (knocked over: {LocalTumbling()})");
                    yield return StStandUp();
                    var log = new List<string>();
                    var grabber = Compat.Static("PhysGrabber", "instance");
                    for (int i = 0; i < 10 && IsAlive(StOther()); i++)
                    {
                        _attackReadyAt = 0f;
                        LookAway(grabber);
                        log.Add(TryLocalAttack());
                        yield return new WaitForSeconds(0.7f);
                    }
                    Rep("INFO", "attack", string.Join(",", log));
                    break;
                }
                case "special":
                    _specialReadyAt = 0f;
                    TriggerSpecial();
                    RepCheck("cl-special", _specialReadyAt > Time.time, $"special '{CurrentAbility}' fired");
                    break;
                case "tornado":
                {
                    var t = _tornados.LastOrDefault();
                    var things = t == null ? new List<PhysGrabObject>() : Object.FindObjectsOfType<PhysGrabObject>()
                        .Where(o => !o.isEnemy && !o.isPlayer && !o.isCart && o.GetComponent<Rigidbody>() != null && InsideTornado(o.GetComponent<Rigidbody>(), t)).ToList();
                    var trap = new GameObject("HNS_TestTrap");
                    if (t != null) trap.transform.position = t.Pos + Vector3.up;
                    bool safe = things.Count > 0 && things.All(o => IsOwnTornadoThing(o)), trapSafe = IsOwnTornadoThing(trap.transform);
                    Destroy(trap);
                    RepCheck("cl-tornado", t != null && safe && !trapSafe, $"tornado seen {t != null}, {things.Count} things in it harmless for the monster {safe}, trap harmless {trapSafe} (False)");
                    break;
                }
                case "startweapon":
                {
                    _stLastOwned = -1;
                    Send(MsgFreeItem, arg);
                    _startWeaponTaken = true;
                    yield return WaitUntil(() => _stLastOwned >= 0, 6f);
                    yield return new WaitForSeconds(2f);
                    var pv = _stLastOwned >= 0 ? PhotonView.Find(_stLastOwned) : null;
                    var eq = pv != null ? EqOf(pv.gameObject) : null;
                    RepCheck("cl-startweapon", eq != null && eq.IsEquipped(), $"start weapon '{ItemLabel(arg)}' in the inventory {eq != null && eq.IsEquipped()}");
                    break;
                }
                case "fire": // "view;shots;pause"
                {
                    var p = arg.Split(';');
                    var pv = PhotonView.Find(int.Parse(p[0]));
                    var toggle = pv != null ? pv.GetComponentInChildren<ItemToggle>() : null;
                    for (int i = 0; toggle != null && i < int.Parse(p[1]); i++)
                    {
                        toggle.ToggleItem(!toggle.toggleState, GameRefs.LocalAvatar.photonView.ViewID);
                        yield return new WaitForSeconds(float.Parse(p[2], Inv));
                    }
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ host (hides)
        /// <summary>Host runs the item physics: hold a gun still at a place, pointing somewhere.</summary>
        private static void StPlaceGun(PhotonView pv, Vector3 pos, Vector3 dir)
        {
            var gun = pv.GetComponentInChildren<ItemGun>();
            var rb = pv.GetComponent<Rigidbody>();
            rb.isKinematic = true;
            pv.transform.rotation = Quaternion.FromToRotation(gun.gunMuzzle.forward, dir) * pv.transform.rotation;
            pv.transform.position += pos - gun.gunMuzzle.position;
            rb.position = pv.transform.position; rb.rotation = pv.transform.rotation;
        }

        private IEnumerator StMpRounds2()
        {
            var other = StOther();
            var me = GameRefs.LocalAvatar;
            int otherActor = ActorOf(other);

            // ================= round 1: the other player is the monster =================
            _selectedViewId = other.photonView.ViewID;
            _selectedMonster = "Bowtie";
            HostStartRound();
            yield return StWaitRound(10f);
            _stHoldRound = true;
            if (!Check("mp2-round1", RoundActive && Seeker == other && _monster != null, $"the other player is the monster: '{_monsterName}'")) yield break;
            yield return StMpToHunt();
            yield return StCmd("skiphide");
            _phaseEndTime = Time.time + 200f;
            yield return StCmd("monready");
            int drawn = 0; float dist = -1f;
            if (_monster != null) _monster.VisibleStats(out drawn, out _, out dist);
            Check("mp2-body", _monster != null && !_monster.IsLocalMonster && drawn > 0 && dist >= 0f && dist < 3f, $"the hider sees the monster: {drawn} parts, {dist:0.0} m from the player");

            // own hider camera on the host
            _hiderThirdPerson = true;
            yield return new WaitForSeconds(1.5f);
            Check("mp2-hidercam", ThirdPersonCamera.Working && _ownBodyModes.Count > 0, $"host as hider: 3rd person {ThirdPersonCamera.Working}, {_ownBodyModes.Count} robot parts visible");
            _hiderThirdPerson = false;

            // tornado of the other player
            yield return StCmd("special");
            yield return WaitUntil(() => _tornados.Count > 0, 5f);
            var t = _tornados.LastOrDefault();
            string small = FreeItemList().FirstOrDefault(k => PrefabHasEquip(ItemOf(k)));
            var item = t != null ? SpawnPrefabAt("tornado item", ItemOf(small).prefab, t.Pos + Vector3.up + Vector3.right, true) : null;
            yield return new WaitForSeconds(1.5f);
            Check("mp2-tornado", t != null && item != null && InAnyTornado(item.GetComponent<Rigidbody>()), $"tornado on the host {t != null}, item caught {item != null && InAnyTornado(item.GetComponent<Rigidbody>())}");
            yield return StCmd("tornado");
            yield return WaitUntil(() => _tornados.Count == 0, 12f);
            yield return new WaitForSeconds(1f);
            if (item != null) PhotonNetwork.Destroy(item);
            yield return StStandUp(); // the tornado may have flung us away as a ragdoll
            HealLocalFull();
            yield return new WaitForSeconds(1f);

            // attack on the hiding host
            yield return StCmd("pos");
            TeleportLocal(_stPos + _stFwd * 1.4f + Vector3.up * 0.2f);
            yield return new WaitForSeconds(1.5f);
            int hp0 = GameHealth(me);
            yield return StCmd("attack");
            yield return new WaitForSeconds(1f);
            Check("mp2-attack", !IsAlive(me), $"the other player's monster killed the host ({hp0} HP before)");
            yield return StHostRevive(me);
            _stHoldRound = false;
            _phaseEndTime = Time.time;
            yield return WaitUntil(() => !RoundActive, 10f);
            yield return new WaitForSeconds(2f);
            int oi = System.Array.IndexOf(_sbNames, NameOf(other)), mi = System.Array.IndexOf(_sbNames, NameOf(me));
            Check("mp2-score", oi >= 0 && mi >= 0 && _sbRound[oi] == 1 && _sbRound[mi] == 1, $"monster +{(oi >= 0 ? _sbRound[oi] : -1)} (1), revived hider +{(mi >= 0 ? _sbRound[mi] : -1)} (1)");

            // ================= round 2: Classic, the other player is the hunter =================
            Plugin.Mode.Value = GameMode.Classic;
            _selectedViewId = other.photonView.ViewID;
            HostStartRound();
            yield return WaitUntil(() => RoundActive && Phase == Phase.Hiding, 10f);
            _stHoldRound = true;
            if (!Check("mp2-classic", RoundActive && ClassicActive && Seeker == other && _monster == null, $"classic round, hunter: {NameOf(Seeker)}")) yield break;
            const string shotgun = "Item Gun Shotgun", handgun = "Item Gun Handgun", baton = "Item Melee Stun Baton";
            string tranq = FreeItemList().FirstOrDefault(k => ItemLabel(k).ToLowerInvariant().Contains("tranq"));
            yield return StCmd("freeitem", shotgun);
            _hostFreeItemGiven.Clear();
            yield return StCmd("freeitem", handgun);
            yield return StCmd("startweapon", baton);
            HostGiveFreeItem(LocalActor, tranq);
            yield return new WaitForSeconds(2.5f);
            bool haveShot = OwnedBy(shotgun, otherActor, out int shotView), haveGun = OwnedBy(handgun, otherActor, out int gunView), haveTranq = OwnedBy(tranq, LocalActor, out int tranqView), haveBaton = OwnedBy(baton, otherActor, out int batonView);
            if (!Check("mp2-weapons", haveShot && haveGun && haveTranq && haveBaton, $"hunter: shotgun {haveShot}, gun {haveGun}, start weapon Prodzap {haveBaton}; hider: tranq {haveTranq}")) yield break;
            yield return StMpToHunt();
            yield return StCmd("skiphide");
            _phaseEndTime = Time.time + 250f;
            Check("mp2-hunt", Phase == Phase.Hunting, $"phase {Phase}");
            yield return StCmd("unequip");
            try { Inventory.instance?.ForceUnequip(); } catch { /* empty */ }
            yield return new WaitForSeconds(1.5f);
            HealLocalFull();
            yield return new WaitForSeconds(1f);

            // a real shot at the hider
            var shot = PhotonView.Find(shotView);
            var chest = GameRefs.MainCamera.transform.position + Vector3.down * 0.2f;
            Vector3 fwd = GameRefs.MainCamera.transform.forward; fwd.y = 0; fwd.Normalize();
            Compat.Set(shot.GetComponent<PhysGrabObject>(), "lastPlayerGrabbing", me); // wrestling: the hider holds it too, the hunter pulls the trigger
            StPlaceGun(shot, chest + fwd * 1.5f, -fwd);
            yield return new WaitForSeconds(0.5f);
            int hpBefore = GameHealth(me), s0 = StShots;
            yield return StCmd("fire", $"{shotView};1;2");
            Check("mp2-hit", StShots == s0 + 1 && (GameHealth(me) < hpBefore || !IsAlive(me)), $"hunter's shotgun fired {StShots - s0}x at the hider: {hpBefore} → {GameHealth(me)} HP, alive {IsAlive(me)}");
            if (!IsAlive(me)) yield return StHostRevive(me);

            // start weapon: never wears out
            var batonBat = PhotonView.Find(batonView).GetComponentInChildren<ItemBattery>();
            batonBat.RemoveFullBar(1);
            yield return new WaitForSeconds(0.3f);
            Check("mp2-startweapon", batonBat.batteryLife > 99f, $"start weapon Prodzap keeps its energy: {batonBat.batteryLife:0} %");

            // second gun: limited
            var gun2 = PhotonView.Find(gunView);
            Compat.Set(gun2.GetComponent<PhysGrabObject>(), "lastPlayerGrabbing", other);
            StPlaceGun(gun2, _stPos + Vector3.up * 1.5f + _stFwd * 2f, Vector3.up);
            yield return new WaitForSeconds(0.5f);
            s0 = StShots;
            yield return StCmd("fire", $"{gunView};24;0.7", 40f);
            float left = gun2.GetComponentInChildren<ItemBattery>().batteryLife;
            Check("mp2-secondgun", StShots - s0 >= 5 && StShots - s0 <= 17 && left < 1f, $"second gun: {StShots - s0} shots, then empty ({left:0} %)");

            // the hider with the hunter's shotgun: nothing happens; with the tranq: normal shots
            var tq = PhotonView.Find(tranqView);
            foreach (var (pv, want, id) in new[] { (shot, 0, "mp2-hider-nofire"), (tq, 5, "mp2-hider-tranq") })
            {
                Compat.Set(pv.GetComponent<PhysGrabObject>(), "lastPlayerGrabbing", other); // wrestling the other way round
                StPlaceGun(pv, PlayerPos(me) + Vector3.up * 1.8f + fwd * 1.5f, Vector3.up);
                yield return new WaitForSeconds(0.5f);
                s0 = StShots;
                var toggle = pv.GetComponentInChildren<ItemToggle>();
                for (int i = 0; i < 5; i++) { toggle.ToggleItem(!toggle.toggleState, me.photonView.ViewID); yield return new WaitForSeconds(1.8f); }
                Check(id, StShots - s0 == want, $"hider pulls the trigger of '{pv.name}' 5x: {StShots - s0} shots (expected {want})");
            }
            // Extraction Tracker = hunter radar in the hider's hand
            foreach (var pv in new[] { shot, gun2, tq }) if (pv != null) { pv.GetComponent<Rigidbody>().isKinematic = false; pv.transform.position += Vector3.right * 0.01f; }
            yield return StCmd("pos");
            yield return StStandUp();
            TeleportLocal(TruckPosition() + Vector3.up * 0.1f); // free floor in front, whatever happened before
            yield return new WaitForSeconds(1f);
            yield return StHold("Item Extraction Tracker");
            var held = _stHeld;
            if (held != null) held.GetComponent<ItemToggle>().ToggleItem(true, me.photonView.ViewID);
            yield return new WaitForSeconds(2f);
            bool near = _tracked.Count == 1 && _tracked[0].Parts.Count > 0;
            Compat.Call(Compat.Static("CameraAim", "Instance"), "SetPlayerAim", Quaternion.LookRotation(PlayerPos(Seeker) + Vector3.up - GameRefs.MainCamera.transform.position), true);
            yield return new WaitForSeconds(0.3f);
            Shot("hunter_radar");
            yield return null;
            Check("mp2-radar", held != null && near, $"extraction tracker in the hand {held != null}, hunter shown {near} ({(_tracked.Count > 0 ? _tracked[0].Parts.Count : 0)} parts, {Vector3.Distance(PlayerPos(Seeker), PlayerPos(me)):0} m away)");
            StMouse(false);
            yield return new WaitForSeconds(1f);
            Check("mp2-radar-off", _tracked.Count == 0, "tracker let go: nothing shown");
            if (held != null) PhotonNetwork.Destroy(held);

            // roles swap: the guns of the hunter are taken away while they hide, and come back
            _stHoldRound = false;
            HostEnd(Winner.Aborted, false);
            yield return WaitUntil(() => !RoundActive, 10f);
            for (int round = 3; round <= 4; round++)
            {
                yield return new WaitForSeconds(1.5f);
                bool otherHunts = round == 4;
                _selectedViewId = otherHunts ? other.photonView.ViewID : me.photonView.ViewID;
                HostStartRound();
                yield return WaitUntil(() => RoundActive && Phase == Phase.Hiding, 10f);
                _stHoldRound = true;
                yield return new WaitForSeconds(7f);
                bool shotThere = OwnedBy(shotgun, otherActor, out _), gunThere = OwnedBy(handgun, otherActor, out _), tranqThere = OwnedBy(tranq, LocalActor, out _);
                int inWorld = Object.FindObjectsOfType<ItemAttributes>().Count(a => a.item == ItemOf(shotgun) || a.item == ItemOf(handgun));
                Check(otherHunts ? "mp2-swap-back" : "mp2-swap-away", shotThere == otherHunts && gunThere == otherHunts && tranqThere && inWorld == (otherHunts ? 2 : 0),
                    $"{(otherHunts ? "hunter again" : "now hider")}: shotgun {shotThere}, gun {gunThere}, in the level {inWorld} (expected {(otherHunts ? 2 : 0)}); the host keeps the tranq {tranqThere}; waiting {_stash.Count}");
                _stHoldRound = false;
                HostEnd(Winner.Aborted, false);
                yield return WaitUntil(() => !RoundActive, 10f);
            }
        }
    }
}
