using System.Collections.Generic;
using System.Linq;
using Photon.Pun;
using UnityEngine;

namespace HideAndSeekMonster
{
    internal enum GameMode { Monster = 0, Classic = 1 }

    /// <summary>
    /// Classic mode (How To Play): the hunter stays a normal player and starts with a melee weapon of choice (picked
    /// while the others hide, I key). Melee weapons have infinite uses, guns can't be recharged.
    /// Item ownership (both modes): the host remembers who got which item. Hiders can't grab the hunter's melee
    /// weapons, can't fire the hunter's guns and can't put the hunter's weapons into their inventory. At the start of
    /// the next round every remembered item is brought back to its owner.
    /// </summary>
    public partial class HideAndSeekManager
    {
        private const int MsgOwner = 27;
        private bool _roundClassic;
        internal bool ClassicActive => RoundActive && _roundClassic;

        // item view id -> owner actor number (every PC)
        private static readonly Dictionary<int, int> _itemOwner = new Dictionary<int, int>();

        private void ApplyClassic(bool classic)
        {
            _roundClassic = classic;
            if (!classic) return;
            if (_monster != null) { _monster.Remove(); _monster = null; }
            _monsterName = "";
            _choiceOpen = false;
            SeekerInvincibleThisRound = false;
            _roundSpeed = 1f;
            _roundInfStamina = false;
            Later(1f, () => { if (CanPickStartWeapon) Banner(L.StartWeaponPress, new Color(1f, 0.5f, 0.4f), 5f); });
            Plugin.Log.LogInfo("[Classic] round in classic mode");
        }

        // ---- weapons parked in the truck (every PC) ----
        private const int MsgItemLock = 29;
        private static readonly HashSet<int> _lockedItems = new HashSet<int>();
        private void OnItemLock(int[] ids) { _lockedItems.Clear(); if (ids != null) foreach (var i in ids) _lockedItems.Add(i); }

        /// <summary>Weapons in the sense of the rules: guns (except tranq / pulse), melee, cart cannons, explosive grenades / mines.</summary>
        internal static bool IsWeaponItem(Item it)
        {
            if (it == null) return false;
            if (IsBannedWeapon(it)) return true;
            if (it.itemType == SemiFunc.itemType.grenade || it.itemType == SemiFunc.itemType.mine)
            {
                string n = ((it.itemName ?? "") + " " + it.name).ToLowerInvariant();
                return n.Contains("explosive") || n.Contains("duct") || n.Contains("human");
            }
            return false;
        }

        /// <summary>Gone items that are given back: weapons and explosives (grenades, mines) – never used-up upgrades,
        /// health packs, orbs, drones etc.</summary>
        private static bool ComesBackWhenGone(Item it)
        {
            if (it == null) return false;
            switch (it.itemType)
            {
                case SemiFunc.itemType.grenade: case SemiFunc.itemType.mine: case SemiFunc.itemType.melee: case SemiFunc.itemType.gun:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Any weapon (gun, melee, cart cannon) during a round: its energy / durability never runs out – for the hunter and the
        /// hiders. The hiders' tranq / pulse pistols are still limited to their shots per round (ItemRules).
        /// </summary>
        internal static bool IsRoundWeapon(Component c)
        {
            var mgr = Instance;
            if (mgr == null || !mgr.RoundActive || c == null) return false;
            var it = ItemOf(c);
            return IsEnergyWeapon(it);
        }

        /// <summary>Guns, melee weapons, cart cannons. Not the staffs ("launcher" since game 0.5.4): they are shared
        /// equipment and use up their battery as usual.</summary>
        private static bool IsEnergyWeapon(Item it) =>
            it != null && (it.itemType == SemiFunc.itemType.gun || it.itemType == SemiFunc.itemType.melee || IsCartCannon(it));

        /// <summary>The hunter's weapons (held by the hunter or handed out to them): unlimited energy during a round.</summary>
        internal static bool IsSeekerWeapon(Component c)
        {
            var mgr = Instance;
            if (mgr == null || !mgr.RoundActive || mgr.Seeker == null || c == null) return false;
            var it = ItemOf(c);
            if (!IsEnergyWeapon(it)) return false;
            if (HolderOf(c) == mgr.Seeker) return true;
            int owner = OwnerOf(c);
            return owner >= 0 && owner == mgr.SeekerActor;
        }

        private int SeekerActor => Seeker != null ? ActorOf(Seeker) : -999;

        /// <summary>The local player is the hunter of a classic round and hasn't taken the start weapon yet.</summary>
        private bool CanPickStartWeapon => ClassicActive && Phase == Phase.Hiding && !_startWeaponTaken && Seeker != null && GameRefs.IsLocal(Seeker);

        internal static bool IsStartWeapon(Item it) =>
            it != null && !it.disabled && it.prefab != null && it.prefab.IsValid()
            && (it.itemType == SemiFunc.itemType.melee || it.itemType == SemiFunc.itemType.gun) && !IsCartCannon(it); // melee or a gun of choice

        // ---- ownership ----
        // host: item view id -> which item it was (to give it back if it's gone)
        private readonly Dictionary<int, string> _hostItemKey = new Dictionary<int, string>();

        private void HostRegisterOwner(GameObject go, int actor, string key)
        {
            if (go == null) return;
            var pv = go.GetComponent<PhotonView>() ?? go.GetComponentInChildren<PhotonView>();
            if (pv == null || pv.ViewID == 0)
            {
                // singleplayer (test mode, self test): no network id – the host is the owner, equip it directly
                var eqLocal = go.GetComponent<ItemEquippable>() ?? go.GetComponentInChildren<ItemEquippable>();
                if (!SemiFunc.IsMultiplayer() && eqLocal != null) StartCoroutine(EquipNow(eqLocal));
                return;
            }
            _hostItemKey[pv.ViewID] = key;
            Send(MsgOwner, pv.ViewID, actor, true); // true: the owner puts it straight into the inventory
        }

        private void OnOwner(int viewId, int actor, bool equip)
        {
            _itemOwner[viewId] = actor;
            var me = GameRefs.LocalAvatar;
            if (me != null && ActorOf(me) == actor) _stLastOwned = viewId;
            if (equip && me != null && ActorOf(me) == actor) StartCoroutine(EquipWhenReady(viewId));
        }

        /// <summary>Owner's PC: put a handed-out item into the first free inventory slot (if it fits in one).</summary>
        private System.Collections.IEnumerator EquipWhenReady(int viewId)
        {
            ItemEquippable eq = null;
            for (float t = 0f; t < 4f; t += 0.2f)
            {
                var pv = PhotonView.Find(viewId);
                eq = pv != null ? pv.GetComponent<ItemEquippable>() ?? pv.GetComponentInChildren<ItemEquippable>() : null;
                if (pv != null) break;
                yield return new WaitForSeconds(0.2f);
            }
            if (eq == null) yield break; // doesn't fit into the inventory (cart, bridge …) – stays in front of the player
            yield return EquipNow(eq);
        }

        private System.Collections.IEnumerator EquipNow(ItemEquippable eq)
        {
            yield return new WaitForSeconds(0.4f); // let it land / sync first
            if (eq == null) yield break;
            var inv = Inventory.instance;
            var grabber = Compat.Static("PhysGrabber", "instance") as PhysGrabber;
            int spot = inv != null ? inv.GetFirstFreeInventorySpotIndex() : -1;
            if (inv == null || grabber == null || spot < 0)
            {
                Banner(L.InventoryFull, new Color(1f, 0.8f, 0.3f), 2f);
                yield break;
            }
            try
            {
                eq.RequestEquip(spot, grabber.photonView.ViewID);
                Plugin.Log.LogInfo($"[Items] '{eq.name}' put into inventory slot {spot + 1}");
            }
            catch (System.Exception ex) { Plugin.Log.LogWarning("[Items] could not put the item into the inventory: " + ex.Message); }
        }

        private static int OwnerOf(Component c)
        {
            if (c == null) return -1;
            var pv = c.GetComponent<PhotonView>() ?? c.GetComponentInParent<PhotonView>();
            return pv != null && _itemOwner.TryGetValue(pv.ViewID, out int a) ? a : -1;
        }

        /// <summary>True if this item belongs to the hunter of the running round and the local player is a hider.</summary>
        internal static bool IsHunterItemForLocalHider(Component c)
        {
            var mgr = Instance;
            if (mgr == null || !mgr.RoundActive || mgr.Seeker == null || GameRefs.IsLocal(mgr.Seeker)) return false;
            int owner = OwnerOf(c);
            return owner >= 0 && owner == mgr.SeekerActor;
        }

        private static Item ItemOf(Component c)
        {
            if (c == null) return null;
            var attr = c.GetComponent<ItemAttributes>() ?? c.GetComponentInParent<ItemAttributes>();
            return attr != null ? attr.item : null;
        }

        /// <summary>Per frame (every PC): hiders let go of the hunter's melee weapon.</summary>
        private void HunterMeleeTick()
        {
            if (!RoundActive) return;
            var grabber = Compat.Static("PhysGrabber", "instance") as PhysGrabber;
            var held = grabber != null ? grabber.grabbedPhysGrabObject : null;
            if (held == null) return;
            var it = ItemOf(held);
            var pv = held.GetComponent<PhotonView>();
            bool locked = pv != null && _lockedItems.Contains(pv.ViewID);           // a hider's weapon parked in the truck
            bool hiderMelee = it != null && it.itemType == SemiFunc.itemType.melee && LocalHider(out _)
                              && (_roundClassic || IsHunterItemForLocalHider(held)); // rules: hiders may not use melee
            if (!locked && !hiderMelee) return;
            Compat.Call(grabber, "ReleaseObject", pv != null ? pv.ViewID : -1, 0.5f);
            Compat.Set(grabber, "grabDisableTimer", 0.3f);
            if (Time.time >= _banMsgAt) { _banMsgAt = Time.time + 2f; Banner(locked ? L.ItemLockedInTruck : L.HunterMeleeNo, new Color(1f, 0.4f, 0.3f), 1.5f); }
        }

        // ---- used up vs. left behind ----
        // The host remembers on which map each owned item was last seen. Missing at round start:
        //   last seen on THIS map  -> used up / broken (health pack eaten, upgrade used) -> stays gone
        //   last seen on an older map -> left behind -> comes back to its owner
        // Weapons and explosives always come back.
        private readonly Dictionary<int, int> _ownedSeenMap = new Dictionary<int, int>();
        private int _mapNumber;           // counts every newly generated map
        private Object _mapLevelGen;
        private bool _mapWasGenerated;
        private float _ownedScanAt;
        internal bool MapChanging;

        private int CurrentMap()
        {
            var lg = LevelGenerator.Instance;
            bool gen = lg != null && Compat.Get(lg, "Generated", false);
            if (lg != _mapLevelGen || (gen && !_mapWasGenerated)) { _mapNumber++; _mapLevelGen = lg; }
            if (gen && !_mapWasGenerated) MapChanging = false; // the new map is there
            _mapWasGenerated = gen;
            return _mapNumber;
        }

        private void HostOwnedItemsTick()
        {
            int map = CurrentMap(); // keep counting on every PC state change
            if (!IsHost || Time.time < _ownedScanAt || !InLevel()) return;
            _ownedScanAt = Time.time + 0.5f;
            foreach (var id in _itemOwner.Keys.ToList())
            {
                var pv = PhotonView.Find(id);
                if (pv != null)
                {
                    _ownedSeenMap[id] = map;
                    _ownedMissing.Remove(id);
                    if (IsSpent(pv)) _ownedUsed.Add(id);
                    continue;
                }
                // vanished while this map is still running: used up. Remembered right away – after a map change it would
                // look like "left behind on the old map". (Two ticks in a row, so a map that unloads doesn't count.)
                if (MapChanging || !UsedUp(id)) continue;
                if (!_ownedMissing.Add(id)) _ownedUsed.Add(id);
            }
        }

        private readonly HashSet<int> _ownedUsed = new HashSet<int>(), _ownedMissing = new HashSet<int>();

        /// <summary>A used health pack doesn't disappear – the game leaves its empty shell lying around.</summary>
        private static bool IsSpent(PhotonView pv)
        {
            var pack = pv.GetComponent<ItemHealthPack>();
            return pack != null && Compat.Get<bool>(pack, "used");
        }

        private void ForgetOwned(int viewId)
        {
            _itemOwner.Remove(viewId);
            _hostItemKey.Remove(viewId);
            _ownedSeenMap.Remove(viewId);
            _ownedUsed.Remove(viewId);
            _ownedMissing.Remove(viewId);
        }

        /// <summary>Gone for good (used up on the current map)?</summary>
        private bool UsedUp(int viewId) => _ownedSeenMap.TryGetValue(viewId, out int m) && m == CurrentMap();

        /// <summary>Host, at round start: every remembered item goes back to its owner (in front of them).</summary>
        private void HostReturnOwnedItems()
        {
            int n = 0, respawned = 0;
            var locked = new List<int>();
            foreach (var kv in _itemOwner.ToList())
            {
                var pv = PhotonView.Find(kv.Key);
                var owner = AvatarOfActor(kv.Value);
                if (owner == null) continue; // owner left – keep it for later
                if (pv != null && IsSpent(pv))
                {
                    Plugin.Log.LogInfo($"[Items] '{pv.name}' was used up – the empty shell stays where it is");
                    ForgetOwned(kv.Key);
                    continue;
                }
                if (pv == null)
                {
                    // gone: used up (upgrade, defibrillator …) stays gone, left behind on the old map comes back
                    bool usedUp = _ownedUsed.Contains(kv.Key) || UsedUp(kv.Key);
                    bool known = _hostItemKey.TryGetValue(kv.Key, out string key);
                    ForgetOwned(kv.Key);
                    if (!known) continue;
                    var sm = StatsManager.instance;
                    if (sm == null || sm.itemDictionary == null || !sm.itemDictionary.TryGetValue(key, out var it) || it?.prefab == null) continue;
                    if (usedUp && !ComesBackWhenGone(it)) { Plugin.Log.LogInfo($"[Items] '{key}' was used up – it doesn't come back"); continue; }
                    Vector3 fw = owner.transform.forward; fw.y = 0; if (fw.sqrMagnitude < 0.01f) fw = Vector3.forward;
                    var go = SpawnPrefabAt(ItemLabel(key), it.prefab, PlayerPos(owner) + fw.normalized * 1.2f + Vector3.up * (1f + 0.3f * n), true);
                    HostRegisterOwner(go, kv.Value, key);
                    n++; respawned++;
                    continue;
                }
                Vector3 f = owner.transform.forward; f.y = 0; if (f.sqrMagnitude < 0.01f) f = Vector3.forward;
                Vector3 pos = PlayerPos(owner) + f.normalized * 1.2f + Vector3.up * (1f + 0.3f * n);
                // rules: weapons owned by hiders stay in the truck this round and can't be used by anyone
                if (owner != Seeker && IsWeaponItem(ItemOf(pv)))
                {
                    pos = TruckPosition() + Quaternion.Euler(0, locked.Count * 40f, 0) * Vector3.forward * 1.2f + Vector3.up * (1f + 0.2f * locked.Count);
                    locked.Add(kv.Key);
                }
                var rb = pv.GetComponent<Rigidbody>();
                if (rb != null) { rb.position = pos; rb.velocity = Vector3.zero; }
                pv.transform.position = pos;
                n++;
            }
            Send(MsgItemLock, locked.ToArray());
            if (n > 0) Plugin.Log.LogInfo($"[Items] {n} item(s) returned to their owners ({respawned} spawned new, {locked.Count} hider weapon(s) parked in the truck)");
        }
    }

    // ---- Classic: melee weapons never lose durability ----
    [HarmonyLib.HarmonyPatch(typeof(ItemMelee), "SwingHitRPC")]
    internal static class ClassicMeleeDurabilityPatch
    {
        private static void Prefix(ref bool _durabilityLoss)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr != null && mgr.ClassicActive) _durabilityLoss = false;
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(ItemBattery), "Drain")]
    internal static class ClassicMeleeDrainPatch
    {
        private static bool Prefix(ItemBattery __instance)
        {
            if (HideAndSeekManager.IsSeekerWeapon(__instance) || HideAndSeekManager.IsRoundWeapon(__instance)) return false; // weapons: unlimited energy in a round
            var mgr = HideAndSeekManager.Instance;
            if (mgr == null || !mgr.ClassicActive) return true;
            var attr = __instance.GetComponent<ItemAttributes>() ?? __instance.GetComponentInParent<ItemAttributes>();
            if (attr == null || attr.item == null) return true;
            return attr.item.itemType != SemiFunc.itemType.melee;
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(ItemBattery), "RemoveFullBar")]
    internal static class ClassicMeleeBarPatch
    {
        private static bool Prefix(ItemBattery __instance) => !HideAndSeekManager.IsSeekerWeapon(__instance) && !HideAndSeekManager.IsRoundWeapon(__instance) && ClassicMeleeDrainPatch_Allow(__instance);
        internal static bool ClassicMeleeDrainPatch_Allow(ItemBattery b)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr == null || !mgr.ClassicActive) return true;
            var attr = b.GetComponent<ItemAttributes>() ?? b.GetComponentInParent<ItemAttributes>();
            return attr == null || attr.item == null || attr.item.itemType != SemiFunc.itemType.melee;
        }
    }

    // ---- hiders can't put the hunter's weapons into their inventory ----
    [HarmonyLib.HarmonyPatch(typeof(ItemEquippable), "RequestEquip")]
    internal static class HunterItemEquipPatch
    {
        private static bool Prefix(ItemEquippable __instance)
        {
            if (!HideAndSeekManager.IsHunterItemForLocalHider(__instance)) return true;
            HideAndSeekManager.Instance?.BannerPublic(L.HunterItemNoInventory);
            return false;
        }
    }
}
