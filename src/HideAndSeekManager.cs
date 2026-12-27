using System.Collections.Generic;
using System.Linq;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using UnityEngine.InputSystem;

namespace HideAndSeekMonster
{
    internal enum Phase
    {
        None,
        Hiding,
        Hunting
    }

    internal enum Winner
    {
        Seeker = 0,
        Hiders = 1,
        Aborted = 2,
        MonsterDied = 3
    }

    /// <summary>
    /// Host-authoritative round logic + networking (Photon RaiseEvent) + IMGUI.
    /// Every player needs the mod installed.
    /// </summary>
    public partial class HideAndSeekManager : MonoBehaviour, IOnEventCallback
    {
        public static HideAndSeekManager Instance { get; private set; }

        private const byte EventCode = 147;
        private const string Magic = "HNSM";
        private const int MsgRevived = 33;
        private const int MsgStart = 1, MsgKill = 2, MsgEnd = 3, MsgAttack = 4, MsgRoar = 5, MsgLaser = 6, MsgAim = 7, MsgChoose = 8, MsgScore = 9, MsgMonsterSet = 24;
        private const string RandomMonster = "<random>";

        // ---- round state (all clients) ----
        internal Phase Phase { get; private set; } = Phase.None;
        internal bool RoundActive => Phase != Phase.None;
        internal PlayerAvatar Seeker { get; private set; }
        internal bool SeekerInvincibleThisRound { get; private set; }

        private float _phaseEndTime;
        private float _roundHuntTime;
        private float _roundSpeed = 1f;
        private bool _roundInfStamina;
        private bool _roundBlind;
        private float _roundAttackRange = 2.8f;
        private MonsterVisual _monster;
        private string _monsterName;
        private readonly HashSet<int> _hiderViewIds = new HashSet<int>();

        // ---- local seeker ----
        private bool _thirdPerson = true;
        private float _attackReadyAt, _roarReadyAt, _lungeUntil;
        private InputAction _attackAction, _roarAction, _viewAction, _specialAction;
        private float _specialReadyAt;

        // ---- seeker picks own monster ----
        private bool _roundSeekerChooses;
        private bool _choiceOpen;
        private float _roundScale = 1f;
        private Vector2 _choiceScroll;
        private float _hideDuration = 30f;
        private readonly Dictionary<Color, Texture2D> _texCache = new Dictionary<Color, Texture2D>();
        private GUIStyle _cardStyle, _cardSelStyle, _chTitle, _chBody, _chBtn, _chBtnMain;

        // ---- laser (all clients) ----
        private float _laserChargeUntil = -1f, _laserEndTime = -1f;
        private Vector3 _laserAim = Vector3.forward;
        private float _aimSendTimer;
        private const float LaserCharge = 0.6f;

        // ---- test mode (host-local) ----
        private bool _roundTest;
        private readonly List<TestDummy> _dummies = new List<TestDummy>();
        private int _dummyCounter;
        private bool _debugOverlay = true;
        private int _rawAttackPresses, _rawRoarPresses;
        private string _lastError = "none";
        private string _lastAttackInfo = "-";
        private int _attackCount, _killCount;
        private GUIStyle _debugStyle;

        // ---- scoring ----
        // host: elimination order of this round + seeker kills; totals over the whole session
        private readonly Dictionary<int, float> _hiderOutTime = new Dictionary<int, float>();
        private readonly Dictionary<int, string> _roundNames = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _roundKeys = new Dictionary<int, string>();
        private readonly HashSet<int> _seekerKilled = new HashSet<int>();
        private int _roundSeekerId = -1;
        private readonly Dictionary<string, int> _totals = new Dictionary<string, int>();
        private readonly Dictionary<string, string> _totalNames = new Dictionary<string, string>();
        // all clients: last scoreboard received
        private string[] _sbNames = new string[0];
        private int[] _sbRound = new int[0], _sbTotal = new int[0];
        private bool[] _sbSeeker = new bool[0];
        private float _resultsUntil;
        private GUIStyle _scoreStyle;

        // ---- host only ----
        private readonly Dictionary<int, float> _killCooldown = new Dictionary<int, float>();
        private float _enemyTick;
        private float _despawnPauseUntil;

        // ---- UI ----
        private bool _menuOpen;

        private int _selectedViewId = -1; // -1 = random
        private string _selectedMonster = RandomMonster;
        private string _bannerText;
        private Color _bannerColor = Color.white;
        private float _bannerUntil;
        private float _flashUntil;
        private Texture2D _white;
        private GUIStyle _bigStyle, _hudStyle, _smallStyle;

        private static bool IsHost => !SemiFunc.IsMultiplayer() || PhotonNetwork.IsMasterClient;

        private void Awake()
        {
            Instance = this;
            _white = Texture2D.whiteTexture;
            ThirdPersonCamera.Hook();
            _attackAction = MakeAction(Plugin.AttackBinding.Value, "<Mouse>/leftButton");
            _roarAction = MakeAction(Plugin.RoarBinding.Value, "<Mouse>/rightButton");
            try { _roarAction.Disable(); _roarAction.AddBinding("<Keyboard>/r"); _roarAction.Enable(); } catch { /* optional */ }
            _viewAction = MakeAction(Plugin.ToggleViewBinding.Value, "<Keyboard>/v");
            _specialAction = MakeAction(Plugin.SpecialBinding.Value, "<Mouse>/middleButton");
            try { _specialAction.Disable(); _specialAction.AddBinding("<Keyboard>/f"); _specialAction.Enable(); } catch { /* optional */ }
        }

        // ------------------------------------------------------------------
        // Robust key reading: something (the game or another mod) can switch every InputAction off. Then the action is
        // switched on again and the keys are also read straight from the mouse / keyboard.
        // ------------------------------------------------------------------
        private readonly Dictionary<InputAction, List<UnityEngine.InputSystem.Controls.ButtonControl>> _actionControls =
            new Dictionary<InputAction, List<UnityEngine.InputSystem.Controls.ButtonControl>>();
        private bool _actionsOffLogged;

        private bool Pressed(InputAction a)
        {
            if (a == null) return false;
            if (!a.enabled)
            {
                if (!_actionsOffLogged) { _actionsOffLogged = true; Plugin.Log.LogWarning($"[Input] '{a}' was switched off by something – switched on again, reading the keys directly"); }
                try { a.Enable(); } catch { /* ignore */ }
            }
            bool viaAction = false;
            try { viaAction = a.WasPressedThisFrame(); } catch { /* ignore */ }
            if (viaAction) return true;
            if (!_actionControls.TryGetValue(a, out var list))
            {
                list = new List<UnityEngine.InputSystem.Controls.ButtonControl>();
                foreach (var b in a.bindings)
                {
                    try
                    {
                        foreach (var c in InputSystem.FindControls(b.effectivePath))
                            if (c is UnityEngine.InputSystem.Controls.ButtonControl bc) list.Add(bc);
                    }
                    catch { /* bad path */ }
                }
                if (list.Count > 0) _actionControls[a] = list; // no mouse / keyboard yet: look again next time
            }
            foreach (var bc in list)
                if (bc != null && bc.wasPressedThisFrame) return true;
            return false;
        }

        private static InputAction MakeAction(string binding, string fallback)
        {
            InputAction a;
            try { a = new InputAction(binding: string.IsNullOrWhiteSpace(binding) ? fallback : binding); }
            catch { a = new InputAction(binding: fallback); }
            a.Enable();
            return a;
        }

        private void OnEnable() => PhotonNetwork.AddCallbackTarget(this);
        private void OnDisable() => PhotonNetwork.RemoveCallbackTarget(this);

        // =====================================================================
        // Update
        // =====================================================================
        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb[Plugin.MenuKey.Value].wasPressedThisFrame)
            {
                _menuOpen = !_menuOpen;
                if (!_menuOpen) SetMenuPage(MenuPage.Main);
                if (_menuOpen && IsHost) ResolveNextSeeker();
            }
            DebugMenuKey();
            Safe("weapon ban", WeaponBanTick);
            Safe("free item", FreeItemKeys);
            Safe("hunter melee", HunterMeleeTick);
            Safe("next round", NextRoundTick);
            Safe("inspect keys", InspectKeys);
            Safe("pick", PickTick);
            Safe("session", SessionTick);
            Safe("owned items", HostOwnedItemsTick);
            Safe("enemies", EnemiesTick);
            Safe("after match", AfterMatchTick);
            Safe("trackers", TrackerTick);
            Safe("self test", SelfTestTick);

            if (CursorWanted)
            {
                ShowCursor();
                Compat.Call(Compat.Static("CursorManager", "instance"), "Unlock", 0.2f);
                Compat.Call(PlayerController.instance, "InputDisable", 0.2f);
                if (CameraAim.Instance != null) CameraAim.Instance.OverrideAimStop(); // the mouse belongs to the menu, not to the view
            }

            if (!RoundActive)
            {
                ThirdPersonCamera.Active = false;
                return;
            }

            // Seeker gone (left the game / level changed) -> stop the round locally.
            if (Seeker == null || !InLevel())
            {
                EndRoundLocal(Winner.Aborted, false);
                return;
            }

            if (Phase == Phase.Hiding && Time.time >= _phaseEndTime)
            {
                Phase = Phase.Hunting;
                if (IsHost && Seeker != null) Send(MsgMonsterSet, _monsterName); // everyone hunts with the host's monster
                _phaseEndTime = Time.time + _roundHuntTime;
                Banner(L.HuntStarted, new Color(1f, 0.2f, 0.2f), 3f);
                if (IsHost) HostEnsureStartWeapon();
                if (_monster != null) _monster.PlayRoar();
            }

            Safe("input", () =>
            {
                if (Pressed(_attackAction)) _rawAttackPresses++;
                if (Pressed(_roarAction)) _rawRoarPresses++;
                if (Plugin.TestMode.Value) InputDiag(); // key diagnostics only in test mode
            });
            if (_roundTest && !_menuOpen && !_debugOpen && !_animTunerOpen) Safe("test keys", TestKeys);
            Safe("choice keys", ChoiceKeys);
            Safe("seeker", LocalSeekerTick);
            Safe("laser", LaserTick);
            Safe("abilities", AbilityTick);
            if (IsHost) Safe("host", HostTick);
        }

        /// <summary>
        /// The monster is knocked over (tranq dart, pulse / stun grenade, a hit that makes it tumble …): no attack,
        /// roar or special until it stands again. Its own Tumble-Bash (Tick) doesn't count.
        /// </summary>
        private bool SeekerStunned()
        {
            var me = Seeker;
            if (me == null || Bashing) return false;
            // Only a real knock-over counts: the tumble body is tumbling AND physically simulated (not kinematic).
            // (PlayerAvatar.isTumbling alone was true for monsters that weren't knocked over at all.)
            var tumble = Compat.Get<Component>(me, "tumble");
            if (tumble == null || !Compat.Get<bool>(tumble, "isTumbling")) return false;
            var rb = Compat.Get<Rigidbody>(tumble, "rb");
            return rb != null && !rb.isKinematic && rb.gameObject.activeInHierarchy;
        }

        private float _stunnedMsgAt, _diagAt;

        /// <summary>The monster holds something with its grab beam (item, door, player …): no main attack meanwhile.</summary>
        private static bool SeekerGrabbing()
        {
            var grabber = Compat.Static("PhysGrabber", "instance");
            if (grabber == null) return false;
            if (Compat.Get<bool>(grabber, "grabbed") || Compat.Get<bool>(grabber, "physGrabBeamActive")
                || Compat.Get<Object>(grabber, "grabbedPhysGrabObject") != null) return true;
            // the same click starts a grab when the monster looks at something grabbable (item, door, cart …)
            return Plugin.MonsterCanGrab.Value && (Compat.Get<Object>(grabber, "currentlyLookingAtPhysGrabObject") != null
                                                   || Compat.Get<Object>(grabber, "currentlyLookingAtStaticGrabObject") != null);
        }

        /// <summary>Diagnostics: a monster key was pressed – log what could stop it (once per second).</summary>
        private void InputDiag()
        {
            bool any = Pressed(_attackAction) || Pressed(_roarAction)
                       || Pressed(_specialAction) || Pressed(_viewAction);
            if (!any || Time.time < _diagAt) return;
            _diagAt = Time.time + 1f;
            bool localSeeker = Seeker != null && GameRefs.IsLocal(Seeker);
            var tumble = Seeker != null ? Compat.Get<Component>(Seeker, "tumble") : null;
            var trb = tumble != null ? Compat.Get<Rigidbody>(tumble, "rb") : null;
            Plugin.Log.LogInfo($"[Diag] key: seeker={localSeeker} phase={Phase} classic={_roundClassic} menu={_menuOpen} debug={_debugOpen} " +
                $"tuner={_animTunerOpen} pick={_freePickOpen} typing={GameRefs.IsTyping} cursor={CursorWanted} " +
                $"tumbling={(tumble != null && Compat.Get<bool>(tumble, "isTumbling"))} kinematic={(trb != null ? trb.isKinematic.ToString() : "-")} " +
                $"actionsOn={_attackAction.enabled}/{_specialAction.enabled} cdAttack={Mathf.Max(0f, _attackReadyAt - Time.time):0.0} cdSpecial={Mathf.Max(0f, _specialReadyAt - Time.time):0.0} blocked={AttackBlocked}");
        }
        private bool StunnedBlocks()
        {
            if (!SeekerStunned()) return false;
            if (Time.time >= _stunnedMsgAt) Plugin.Log.LogInfo("[Monster] ability blocked: knocked over");
            if (Time.time >= _stunnedMsgAt) { _stunnedMsgAt = Time.time + 1.5f; Banner(L.StunnedNoAbilities, new Color(1f, 0.8f, 0.3f), 1.2f); }
            return true;
        }

        /// <summary>Third-person camera height (relative to the player's eyes) for a monster of height h. Small monsters
        /// (under 1.2 m) get a camera at "monster height + 0.6 m" above the floor, medium ones a slightly lower one – they sat at
        /// the bottom edge of the picture, half behind the hotbar.</summary>
        private float CameraHeightFor(float h)
        {
            if (h >= 2.1f) return Mathf.Clamp(h - 1.3f, 0.6f, 3f);
            if (h >= 1.2f) return Mathf.Lerp(0.3f, 0.8f, (h - 1.9f) / 0.2f); // Animal, Headman, Chef, Birthday Boy …
            var cam = GameRefs.MainCamera;
            float eye = cam != null && Seeker != null ? Mathf.Clamp(cam.transform.position.y - SeekerPosition().y, 0.5f, 2.5f) : 1.5f;
            return Mathf.Min(0.3f, h + 0.6f - eye);
        }

        private void LocalSeekerTick()
        {
            bool localSeeker = Seeker != null && GameRefs.IsLocal(Seeker);
            if (!localSeeker && HiderCameraTick()) return; // hiders: own third-person view (V)
            ThirdPersonCamera.Active = localSeeker && Phase == Phase.Hunting && _thirdPerson && !_roundClassic;
            if (_roundClassic)
            {
                // Classic: the hunter is a normal player with a weapon – frozen while the others hide, nothing else
                if (localSeeker && SeekerFrozen) Safe("freeze", () => Compat.Call(PlayerController.instance, "InputDisable", 0.2f));
                return;
            }
            float h = _monster != null ? _monster.BodyHeight : 2f;
            ThirdPersonCamera.Distance = Mathf.Max(Plugin.CameraDistance.Value, h * 1.1f + 1.5f);
            ThirdPersonCamera.Height = CameraHeightFor(h);
            if (!localSeeker) return;

            // Own monster body only when the third-person camera really works – otherwise it would block the view.
            if (_monster != null) _monster.SetBodyVisible(ThirdPersonCamera.Working);

            // Each part separately, so a changed game method can't take the others down.
            // Doors, buttons, carts ... are all "grabbed" in R.E.P.O., so grabbing stays on unless disabled in the config.
            if (!Plugin.MonsterCanGrab.Value)
                Safe("grab", () => Compat.Set(Compat.Static("PhysGrabber", "instance"), "grabDisableTimer", 0.25f));

            var pc = PlayerController.instance;
            if (Phase == Phase.Hiding)
            {
                if (SeekerFrozen) Safe("freeze", () => Compat.Call(pc, "InputDisable", 0.2f)); // frozen while the others hide
                return;
            }

            Safe("speed", () =>
            {
                // Clown: rooted to the spot while the laser charges and fires.
                if (LaserActive())
                {
                    Compat.Call(pc, "OverrideSpeed", 0f, 0.2f);
                    var rb = Compat.Get<Rigidbody>(pc, "rb");
                    if (rb != null) rb.velocity = new Vector3(0f, rb.velocity.y, 0f);
                    return;
                }
                if (Time.time < _dashEnd || Bashing) return; // Charge / Lunge / Tumble-Bash control the movement
                float speed = _roundSpeed * (Time.time < _lungeUntil ? 1.8f : 1f) * (Charging ? Abilities.ChargeSpeed(_chargeType) : 1f) * (LassoHolding ? Abilities.LassoMonsterSpeed : 1f);
                if (!Mathf.Approximately(speed, 1f)) Compat.Call(pc, "OverrideSpeed", speed, 0.2f);
            });
            if (_roundInfStamina)
                Safe("stamina", () => Compat.Set(pc, "EnergyCurrent", Compat.Get(pc, "EnergyStart", 100f)));

            if (_menuOpen || _debugOpen || _animTunerOpen || _freePickOpen || GameRefs.IsTyping) return;

            Safe("view key", () =>
            {
                if (!Pressed(_viewAction)) return;
                _thirdPerson = !_thirdPerson;
                Plugin.Log.LogInfo($"[Monster] view -> {(_thirdPerson ? "third" : "first")} person (camera: {ThirdPersonCamera.MainCameraName})");
            });

            Safe("attack key", () =>
            {
                if (Pressed(_attackAction)) TryLocalAttack();
            });

            Safe("roar key", () =>
            {
                if (!Pressed(_roarAction) || Time.time < _roarReadyAt) return;
                if (StunnedBlocks()) return;
                _roarReadyAt = Time.time + Cd(Plugin.RoarCooldown.Value);
                Plugin.Log.LogInfo("[Monster] roar pressed");
                Send(MsgRoar, SeekerPosition());
            });

            Safe("special key", () =>
            {
                if (!Pressed(_specialAction)) return;
                TriggerSpecial();
            });

            // Keep everybody updated where the laser points while it fires.
            if (LaserActive())
            {
                _laserAim = LocalAimDirection();
                _aimSendTimer -= Time.deltaTime;
                if (_aimSendTimer <= 0f)
                {
                    _aimSendTimer = 0.1f;
                    Safe("aim", () => SendUnreliable(MsgAim, _laserAim));
                }
            }
        }

        /// <summary>The local monster attacks (attack key, also called by the self test). Returns why it didn't.</summary>
        private int _stAttacks; // attacks sent (self test)
        internal string TryLocalAttack()
        {
            if (Seeker == null || !GameRefs.IsLocal(Seeker)) return "not the monster";
            if (Time.time < _attackReadyAt) return "cooldown";
            if (StunnedBlocks()) return "stunned";
            if (SeekerGrabbing())
            {
                if (Time.time >= _stunnedMsgAt) { _stunnedMsgAt = Time.time + 1.5f; Banner(L.NoAttackWhileGrabbing, new Color(1f, 0.8f, 0.3f), 1.2f); }
                return "grabbing";
            }
            if (AttackBlocked) { Banner(L.NoAttackWhileCharging, Abilities.UnityColor(Charging ? _chargeType : _grabType), 1f); return "blocked"; }
            _attackReadyAt = Time.time + Cd(Plugin.AttackCooldown.Value);
            _lungeUntil = Time.time + 0.35f;
            var cam = GameRefs.ViewTransform(Seeker);
            Plugin.Log.LogInfo("[Monster] attack pressed");
            _stAttacks++;
            Send(MsgAttack, SeekerPosition(), cam != null ? cam.forward : Seeker.transform.forward);
            return "ok";
        }

        // =====================================================================
        // Laser
        // =====================================================================
        /// <summary>Test mode: no cooldowns (only a tiny delay against double presses).</summary>
        private float Cd(float seconds) => _roundTest ? 0.15f : seconds;

        private bool LaserActive() => Time.time < _laserEndTime;

        /// <summary>Direction from the monster's muzzle to what the player's camera looks at.</summary>
        private Vector3 LocalAimDirection()
        {
            var view = GameRefs.ViewTransform(Seeker);
            if (view == null) return Seeker != null ? Seeker.transform.forward : Vector3.forward;
            Vector3 muzzle = _monster != null ? _monster.MuzzlePosition : view.position;
            Vector3 target = view.position + view.forward * 40f;
            if (Physics.Raycast(view.position, view.forward, out var hit, 40f, ~0, QueryTriggerInteraction.Ignore)
                && !IsPlayerCollider(hit.collider))
                target = hit.point;
            var dir = target - muzzle;
            return dir.sqrMagnitude > 0.01f ? dir.normalized : view.forward;
        }

        private static bool IsPlayerCollider(Collider c) =>
            c != null && (c.GetComponentInParent<PlayerAvatar>() != null || c.GetComponentInParent<PlayerController>() != null
                          || c.GetComponentInParent<MonsterVisual>() != null);

        private void LaserTick()
        {
            if (_monster == null) return;
            if (!LaserActive())
            {
                if (_laserEndTime > 0f) { _monster.LaserStop(); _laserEndTime = -1f; }
                return;
            }
            if (Time.time < _laserChargeUntil) return; // charging

            Vector3 start = _monster.MuzzlePosition;
            Vector3 dir = _laserAim.sqrMagnitude > 0.01f ? _laserAim.normalized : _monster.transform.forward;
            float range = 30f;
            Vector3 end = start + dir * range;
            bool hitting = false;
            var hits = Physics.RaycastAll(start, dir, range, ~0, QueryTriggerInteraction.Ignore);
            float best = range;
            foreach (var h in hits)
            {
                if (IsPlayerCollider(h.collider)) continue; // the beam goes through players (and kills them)
                if (h.distance < best) { best = h.distance; end = h.point; hitting = true; }
            }
            _monster.LaserFrame(start, end, hitting);

            if (IsHost) HostLaserHits(start, end);
        }

        private void HostLaserHits(Vector3 a, Vector3 b)
        {
            const float radius = 0.8f;
            if (Time.time < _laserTickAt) return;
            _laserTickAt = Time.time + Abilities.DamageTick;
            foreach (var h in AliveHiders())
                if (DistanceToSegment(PlayerPos(h) + Vector3.up * 0.8f, a, b) < radius) HostDamage(h, Abilities.LaserDamage, "laser");
            foreach (var d in AliveDummies())
                if (DistanceToSegment(d.transform.position + Vector3.up * 0.9f, a, b) < radius)
                    HostDamageDummy(d, Abilities.LaserDamage, a, "laser");
        }

        private static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float t = ab.sqrMagnitude > 0.0001f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return Vector3.Distance(p, a + ab * t);
        }

        private void HostTick()
        {
            if (_hostEndSent) return; // the round is already over, waiting for the end message
            var hiders = AliveHiders();
            if (!_roundTest) RecordEliminations(hiders);

            // The monster died (invincibility off, or a death path we couldn't block): the hiders win.
            if (!IsAlive(Seeker))
            {
                Plugin.Log.LogInfo("[Round] monster died – hiders win");
                HostEnd(Winner.MonsterDied, true);
                return;
            }

            if (Phase == Phase.Hunting)
            {
                // No touch kills any more: the monster has to attack (damage system).
                // Test mode keeps running so you can respawn dummies (F10) and try more monsters.
                if (hiders.Count == 0 && AliveDummies().Count == 0 && !_roundTest && !_stHoldRound)
                {
                    HostEnd(Winner.Seeker, true);
                    return;
                }
                if (Time.time >= _phaseEndTime)
                {
                    HostEnd(Winner.Hiders, true);
                }
            }
            else if (Phase == Phase.Hiding && hiders.Count == 0 && !_roundTest && !_stHoldRound)
            {
                HostEnd(Winner.Aborted, false);
            }
        }

        // The end message needs a moment to come back: send it (and the scores) only once per round.
        private bool _hostEndSent;
        private void HostEnd(Winner w, bool scores)
        {
            if (_hostEndSent) return;
            _hostEndSent = true;
            if (scores) HostSendScores();
            Send(MsgEnd, (int)w);
        }

        private void HostKill(PlayerAvatar h)
        {
            int id = h.photonView.ViewID;
            if (_killCooldown.TryGetValue(id, out float until) && Time.time < until) return;
            _killCooldown[id] = Time.time + 2f;
            if (!_roundTest) _seekerKilled.Add(id); // 1 point per hider, counted once
            Send(MsgKill, id);
        }

        // =====================================================================
        // Scoring (host)
        // =====================================================================
        private static string PlayerKey(PlayerAvatar p)
        {
            var id = Compat.Get<string>(p, "steamID");
            return string.IsNullOrEmpty(id) ? "name:" + NameOf(p) : id;
        }

        private void HostBeginScoring(PlayerAvatar seeker, IEnumerable<PlayerAvatar> hiders)
        {
            _hiderOutTime.Clear();
            _roundNames.Clear();
            _roundKeys.Clear();
            _seekerKilled.Clear();
            _roundSeekerId = seeker.photonView.ViewID;
            foreach (var p in hiders.Concat(new[] { seeker }))
            {
                int id = p.photonView.ViewID;
                _roundNames[id] = NameOf(p);
                _roundKeys[id] = PlayerKey(p);
            }
        }

        /// <summary>Remembers when each hider was eliminated (eaten, or died any other way / left).</summary>
        private void RecordEliminations(List<PlayerAvatar> aliveHiders)
        {
            var alive = new HashSet<int>(aliveHiders.Select(p => p.photonView.ViewID));
            UpdateEliminations(_hiderViewIds, alive, _hiderOutTime, _roundTest ? null : _seekerKilled, Time.time,
                id => FindByViewId(id) != null,
                id =>
                {
                    Plugin.Log.LogInfo($"[Score] {NameOf(FindByViewId(id))} was revived – counts as alive again");
                    if (IsHost) Send(MsgRevived, NameOf(FindByViewId(id))); // everyone sees it
                });
        }

        /// <summary>
        /// Pure scoring step (also used by the self test): a hider who is gone gets an elimination time, a revived one
        /// loses it again. The hunter gets a point for EVERY hider that dies, no matter what killed them (traps, map
        /// hazards, the Swarm ...) – only players who left the game don't count; the set counts each hider once.
        /// </summary>
        internal static void UpdateEliminations(IEnumerable<int> hiderIds, ICollection<int> aliveIds, Dictionary<int, float> outTime,
            ISet<int> seekerKilled, float now, System.Func<int, bool> stillInGame, System.Action<int> onRevived)
        {
            foreach (int id in hiderIds)
            {
                // revived (defibrillator …): back in the game – may still survive or die again later
                if (outTime.ContainsKey(id) && aliveIds.Contains(id))
                {
                    outTime.Remove(id);
                    onRevived?.Invoke(id);
                    continue;
                }
                if (outTime.ContainsKey(id) || aliveIds.Contains(id)) continue;
                outTime[id] = now;
                if (seekerKilled != null && stillInGame(id)) seekerKilled.Add(id);
            }
        }

        /// <summary>
        /// Hiders (rules): 1st to die = 0 points, 2nd = 1, 3rd = 2 ...; everyone who survives gets as many points as
        /// there were hiders. Hiders dying at the same moment get the same points.
        /// Hunter: 1 point per hider that died, whatever killed them.
        /// </summary>
        private void HostSendScores()
        {
            if (_roundTest || _roundSeekerId < 0) return;
            RecordEliminations(AliveHiders());

            var round = RoundPoints(_hiderViewIds, _hiderOutTime, _roundSeekerId, _seekerKilled.Count);

            foreach (var kv in round)
            {
                if (!_roundKeys.TryGetValue(kv.Key, out var key)) continue;
                _totals.TryGetValue(key, out int tot);
                _totals[key] = tot + kv.Value;
                _totalNames[key] = _roundNames[kv.Key];
            }

            // everyone who ever scored, sorted by total
            var keys = _totals.Keys.OrderByDescending(k => _totals[k]).ThenBy(k => _totalNames[k]).ToList();
            var keyToId = _roundKeys.ToDictionary(kv => kv.Value, kv => kv.Key);
            string[] names = keys.Select(k => _totalNames[k]).ToArray();
            int[] roundPts = keys.Select(k => keyToId.TryGetValue(k, out int id) && round.TryGetValue(id, out int r) ? r : 0).ToArray();
            int[] totals = keys.Select(k => _totals[k]).ToArray();
            bool[] seeker = keys.Select(k => keyToId.TryGetValue(k, out int id) && id == _roundSeekerId).ToArray();
            Plugin.Log.LogInfo("[Score] " + string.Join(", ", names.Select((n, i) => $"{n} +{roundPts[i]} = {totals[i]}")));
            Send(MsgScore, names, roundPts, totals, seeker, true);
            _roundSeekerId = -1;
        }

        /// <summary>Points of one round (pure, also used by the self test).</summary>
        internal static Dictionary<int, int> RoundPoints(ICollection<int> hiderIds, Dictionary<int, float> outTime, int seekerId, int seekerKills)
        {
            int h = hiderIds.Count;
            var round = new Dictionary<int, int>();
            foreach (int id in hiderIds)
            {
                bool survived = !outTime.TryGetValue(id, out float t);
                if (survived) { round[id] = h; continue; }
                // number of hiders who died before this one
                round[id] = outTime.Count(kv => kv.Key != id && kv.Value < t - 0.05f);
            }
            round[seekerId] = seekerKills;
            return round;
        }

        private void HostResetScores()
        {
            _totals.Clear();
            _totalNames.Clear();
            Send(MsgScore, new string[0], new int[0], new int[0], new bool[0], false);
        }

        private void HostHandleAttack(Vector3 pos, Vector3 forward)
        {
            if (Phase != Phase.Hunting || Seeker == null || AttackBlocked) return;
            int dmg = Plugin.AttackDamage.Value;
            forward.y = 0;
            forward = forward.sqrMagnitude > 0.001f ? forward.normalized : Seeker.transform.forward;
            foreach (var hd in AliveHiders())
                Plugin.Log.LogInfo($"[Monster] attack check: {NameOf(hd)} at {FlatDistance(PlayerPos(hd), pos):0.0}m, height diff {PlayerPos(hd).y - pos.y:0.0}m (range {_roundAttackRange:0.0}m)");
            foreach (var h in AliveHiders())
            {
                Vector3 to = PlayerPos(h) - pos;
                Vector3 flat = new Vector3(to.x, 0, to.z);
                float dist = flat.magnitude;
                if (dist > _roundAttackRange || Mathf.Abs(to.y) > 2.5f) continue;
                if (dist > 1.2f && flat.sqrMagnitude > 0.001f && Vector3.Dot(flat.normalized, forward) < 0.35f) continue;
                HostDamage(h, dmg, "attack");
            }

            if (!_roundTest) return;
            _attackCount++;
            TestDummy nearest = null;
            float nearestDist = float.MaxValue, nearestAngle = 0f;
            bool hit = false;
            foreach (var d in AliveDummies())
            {
                Vector3 to = d.transform.position - pos;
                Vector3 flat = new Vector3(to.x, 0, to.z);
                float dist = flat.magnitude;
                float angle = flat.sqrMagnitude > 0.001f ? Vector3.Angle(flat, forward) : 0f;
                if (dist < nearestDist) { nearestDist = dist; nearestAngle = angle; nearest = d; }
                if (dist > _roundAttackRange) continue;
                if (dist > 1.2f && Vector3.Dot(flat.normalized, forward) < 0.35f) continue;
                HostDamageDummy(d, dmg, pos, "attack");
                hit = true;
            }
            if (!hit)
                _lastAttackInfo = nearest == null ? L.AttackMissNoTarget
                    : L.AttackMiss(nearest.DummyName, nearestDist, nearestAngle, _roundAttackRange);
        }

        // =====================================================================
        // Test mode
        // =====================================================================
        private static float FlatDistance(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        private List<TestDummy> AliveDummies()
        {
            _dummies.RemoveAll(d => d == null);
            return _dummies.Where(d => !d.Dead).ToList();
        }

        private void KillDummy(TestDummy d, Vector3 from, string how)
        {
            if (d == null || d.Dead) return;
            d.Kill(from);
            _killCount++;
            Banner(L.Caught(d.DummyName), new Color(1f, 0.35f, 0.2f), 2f);
            if (_monster != null) _monster.PlayAttack();
            Plugin.Log.LogInfo($"[Test] {d.DummyName} killed by {how} at {FlatDistance(from, d.transform.position):0.0}m");
        }

        private void SpawnDummyRing(Vector3 center, int count, float radius)
        {
            for (int i = 0; i < count; i++)
            {
                float a = (i / (float)count) * Mathf.PI * 2f;
                SpawnDummyAt(center + new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a)) * radius);
            }
        }

        private void SpawnDummyAt(Vector3 pos)
        {
            // snap to the floor
            if (Physics.Raycast(pos + Vector3.up * 1.5f, Vector3.down, out var hit, 6f, ~0, QueryTriggerInteraction.Ignore))
                pos = hit.point;
            _dummies.Add(TestDummy.Spawn(pos, ++_dummyCounter));
        }

        private void TestKeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;

            if (kb[Key.F9].wasPressedThisFrame)
            {
                Plugin.Log.LogInfo("[Test] F9 pressed");
                CycleMonster(kb[Key.LeftShift].isPressed ? -1 : 1);
            }

            if (kb[Key.F10].wasPressedThisFrame && Seeker != null)
            {
                var cam = GameRefs.ViewTransform(Seeker);
                var f = cam != null ? cam.forward : Seeker.transform.forward; f.y = 0;
                if (f.sqrMagnitude < 0.001f) f = Seeker.transform.forward;
                SpawnDummyAt(SeekerPosition() + f.normalized * 4f);
                Plugin.Log.LogInfo("[Test] F10 dummy spawned");
            }

            if (kb[Key.F11].wasPressedThisFrame) _debugOverlay = !_debugOverlay;
        }

        private void CycleMonster(int dir)
        {
            var list = MonsterCatalog.Entries;
            if (Seeker == null || list.Count == 0)
            {
                Plugin.Log.LogWarning($"[Test] cannot cycle: seeker {(Seeker == null ? "missing" : "ok")}, catalog {list.Count} monsters");
                Banner(L.NoMonsters, Color.white, 2f);
                return;
            }
            int idx = -1;
            for (int i = 0; i < list.Count; i++) if (list[i].Name == _monsterName) idx = i;
            idx = ((idx + dir) % list.Count + list.Count) % list.Count;

            SwitchMonster(list[idx].Name);
        }

        /// <summary>Rebuilds the seeker's monster body (local).</summary>
        private void SwitchMonster(string name)
        {
            if (Seeker == null) return;
            _laserEndTime = -1f;
            if (_monster != null) _monster.Remove();
            _monster = MonsterVisual.Create(Seeker, name, _roundScale);
            _monsterName = _monster != null ? _monster.MonsterName : name;
            Banner(_monsterName, new Color(1f, 0.6f, 0.4f), 1.5f);
            if (_monster != null) _monster.PlayRoar();
        }

        private void ClearDummies()
        {
            foreach (var d in _dummies) if (d != null) Destroy(d.gameObject);
            _dummies.Clear();
        }

        private static void DespawnEnemies()
        {
            var dir = EnemyDirector.instance;
            if (dir == null || dir.enemiesSpawned == null) return;
            foreach (var e in dir.enemiesSpawned)
            {
                if (e == null || IsSummoned(e) || IsDebugSpawned(e)) continue; // our Swarm minions and debug-spawned enemies stay
                try
                {
                    if (Compat.Get(e, "Spawned", false)) Compat.Call(e, "Despawn");
                    if (Compat.Get(e, "DespawnedTimer", 0f) < 30f) Compat.Set(e, "DespawnedTimer", 30f);
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogDebug("Despawn failed: " + ex.Message);
                }
            }
        }

        // =====================================================================
        // Helpers
        // =====================================================================
        private readonly Dictionary<string, float> _errorLogged = new Dictionary<string, float>();

        /// <summary>Runs one part of the update; an error there is logged (max every 5 s) instead of breaking everything else.</summary>
        private void Safe(string part, System.Action action)
        {
            try { action(); }
            catch (System.Exception ex)
            {
                if (!_errorLogged.TryGetValue(part, out float t) || Time.time - t > 5f)
                {
                    _errorLogged[part] = Time.time;
                    Plugin.Log.LogError($"[{part}] {ex}");
                    _lastError = $"{part}: {ex.GetType().Name}: {ex.Message}";
                }
            }
        }

        /// <summary>Where the seeker really is (for the local seeker the controller is the truth).</summary>
        private Vector3 SeekerPosition()
        {
            if (Seeker == null) return Vector3.zero;
            if (GameRefs.IsLocal(Seeker) && PlayerController.instance != null)
            {
                var p = PlayerController.instance.transform.position;
                // controller origin may sit inside the capsule: use the floor below it
                if (Physics.Raycast(p + Vector3.up * 0.2f, Vector3.down, out var hit, 3f, ~0, QueryTriggerInteraction.Ignore)
                    && hit.collider.GetComponentInParent<PlayerController>() == null)
                    return hit.point;
                return p;
            }
            return PlayerPos(Seeker);
        }

        /// <summary>
        /// Real position of a player. For other players R.E.P.O. moves the networked client position,
        /// the avatar's root transform can lag behind or stay put.
        /// </summary>
        internal static Vector3 PlayerPosition(PlayerAvatar p) => PlayerPos(p);
        private static Vector3 PlayerPos(PlayerAvatar p)
        {
            if (p == null) return Vector3.zero;
            if (GameRefs.IsLocal(p) && PlayerController.instance != null) return PlayerController.instance.transform.position;
            var v = Compat.Get(p, "clientPositionCurrent", Vector3.zero);
            if (v == Vector3.zero) v = Compat.Get(p, "clientPosition", Vector3.zero);
            if (v != Vector3.zero) return v;
            if (p.playerAvatarVisuals != null) return p.playerAvatarVisuals.transform.position;
            return p.transform.position;
        }

        private static bool InLevel()
        {
            try { return SemiFunc.RunIsLevel(); }
            catch { return false; }
        }

        private static List<PlayerAvatar> AllPlayers()
        {
            var list = SemiFunc.PlayerGetAll();
            return list == null ? new List<PlayerAvatar>() : list.Where(p => p != null && p.photonView != null).ToList();
        }

        private static bool IsAlive(PlayerAvatar p) => p != null && !p.isDisabled && !p.deadSet;

        private List<PlayerAvatar> AliveHiders() =>
            AllPlayers().Where(p => _hiderViewIds.Contains(p.photonView.ViewID) && IsAlive(p)).ToList();

        private static PlayerAvatar FindByViewId(int id) =>
            AllPlayers().FirstOrDefault(p => p.photonView.ViewID == id);

        private static string NameOf(PlayerAvatar p)
        {
            if (p == null) return "?";
            try
            {
                var n = SemiFunc.PlayerGetName(p);
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { /* ignore */ }
            return string.IsNullOrEmpty(p.playerName) ? "Player" : p.playerName;
        }

        internal void BannerPublic(string text) => Banner(text, new Color(1f, 0.4f, 0.3f), 1.5f);

        private void Banner(string text, Color color, float seconds)
        {
            _bannerText = text;
            _bannerColor = color;
            _bannerUntil = Time.time + seconds;
        }

        // =====================================================================
        // Networking
        // =====================================================================
        private void Send(int type, params object[] args)
        {
            var payload = new object[args.Length + 2];
            payload[0] = Magic;
            payload[1] = type;
            args.CopyTo(payload, 2);

            if (SemiFunc.IsMultiplayer() && PhotonNetwork.InRoom)
            {
                PhotonNetwork.RaiseEvent(EventCode, payload,
                    new RaiseEventOptions { Receivers = ReceiverGroup.All },
                    SendOptions.SendReliable);
            }
            else
            {
                Handle(payload, -1);
            }
        }

        private void SendUnreliable(int type, params object[] args)
        {
            if (!(SemiFunc.IsMultiplayer() && PhotonNetwork.InRoom)) return; // local client already knows
            var payload = new object[args.Length + 2];
            payload[0] = Magic;
            payload[1] = type;
            args.CopyTo(payload, 2);
            PhotonNetwork.RaiseEvent(EventCode, payload,
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendUnreliable);
        }

        public void OnEvent(EventData photonEvent)
        {
            if (photonEvent.Code != EventCode) return;
            if (!(photonEvent.CustomData is object[] data)) return;
            Handle(data, photonEvent.Sender);
        }

        private static bool SenderIsMaster(int actor)
        {
            if (actor < 0 || PhotonNetwork.CurrentRoom == null) return true; // singleplayer
            var p = PhotonNetwork.CurrentRoom.GetPlayer(actor);
            return p != null && p.IsMasterClient;
        }

        private bool SenderIsSeeker(int actor)
        {
            if (Seeker == null) return false;
            if (actor < 0 || PhotonNetwork.CurrentRoom == null) return true;
            var pv = Seeker.photonView;
            if (pv.OwnerActorNr == actor || pv.CreatorActorNr == actor) return true;
            if (pv.Owner != null && pv.Owner.ActorNumber == actor) return true;
            return pv.ViewID / PhotonNetwork.MAX_VIEW_IDS == actor; // ids are actorNr * 1000 + n
        }

        private void Handle(object[] data, int sender)
        {
            if (data.Length < 2 || !(data[0] is string m) || m != Magic) return;
            try
            {
                switch ((int)data[1])
                {
                    case MsgStart:
                        if (!SenderIsMaster(sender)) return;
                        OnStart((int)data[2], (float)data[3], (float)data[4], (float)data[5],
                            (bool)data[6], (bool)data[7], (bool)data[8], (float)data[9], (int[])data[10],
                            (string)data[11], (float)data[12], data.Length > 13 && (bool)data[13]);
                        _roundBanWeapons = data.Length > 14 && (bool)data[14];
                        _roundFreeItem = data.Length > 15 && (bool)data[15];
                        ApplyClassic(data.Length > 16 && (bool)data[16]);
                        if (IsHost) Later(1.5f, HostReturnOwnedItems);
                        break;
                    case MsgKill:
                        if (!SenderIsMaster(sender)) return;
                        OnKill((int)data[2]);
                        break;
                    case MsgEnd:
                        if (!SenderIsMaster(sender)) return;
                        EndRoundLocal((Winner)(int)data[2], true);
                        break;
                    case MsgAttack:
                        if (!SenderIsSeeker(sender) || Phase != Phase.Hunting)
                        {
                            Plugin.Log.LogInfo($"[Monster] attack ignored (sender {sender} is seeker: {SenderIsSeeker(sender)}, phase {Phase})");
                            return;
                        }
                        if (_monster != null) _monster.PlayAttack();
                        if (IsHost) HostHandleAttack((Vector3)data[2], (Vector3)data[3]);
                        break;
                    case MsgSpecial:
                        if (!SenderIsSeeker(sender) || Phase != Phase.Hunting) return;
                        OnSpecial((AbilityType)(int)data[2], (Vector3)data[3], (Vector3)data[4], data.Length > 5 && data[5] is bool g && g);
                        break;
                    case MsgReveal:
                        if (!SenderIsMaster(sender)) return;
                        OnReveal((int[])data[2], (float)data[3]);
                        break;
                    case MsgRegroup:
                        if (!SenderIsMaster(sender)) return;
                        OnRegroup((Vector3)data[2]);
                        break;
                    case MsgVoteStart:
                        if (!SenderIsMaster(sender) || OutsideLevels()) return;
                        OnVoteStart((string[])data[2], (float)data[3], data.Length > 4 ? (string)data[4] : "");
                        break;
                    case MsgVote:
                        if (IsHost && (int)data[2] == VoteSkip) HostOnSkip(sender, (int)data[3] != 0);
                        else if (IsHost && (int)data[2] == VotePickSkip) HostOnPickSkip(sender, (int)data[3] != 0);
                        else if (IsHost) HostOnVote(sender, (int)data[2], (int)data[3]);
                        break;
                    case MsgVoteState:
                        if (!SenderIsMaster(sender)) return;
                        OnVoteState((string[])data[2], (int[])data[3], (float)data[4]);
                        break;
                    case MsgRevived:
                        if (!SenderIsMaster(sender) || !RoundActive) return;
                        Banner(L.PlayerRevived((string)data[2]), new Color(0.4f, 1f, 0.5f), 3f);
                        _stRevivedSeen++;
                        break;
                    case MsgItemLists:
                        if (!SenderIsMaster(sender)) return;
                        OnItemLists((string[])data[2], (string[])data[3], (string[])data[4], (string[])data[5], (string[])data[6], (string[])data[7], (int[])data[8]);
                        break;
                    case MsgPick:
                        if (!SenderIsMaster(sender)) return;
                        OnPick((float)data[2], (int)data[3], (int)data[4]);
                        break;
                    case MsgInspect:
                        if (!SenderIsMaster(sender) || OutsideLevels()) return;
                        OnInspect((float)data[2], (int)data[3], (int)data[4]);
                        break;
                    case MsgVoteResult:
                        if (!SenderIsMaster(sender)) return;
                        OnVoteResult((string)data[2], (int)data[3]);
                        break;
                    case MsgItem:
                        if (!SenderIsMaster(sender)) return;
                        OnItemState((int)data[2], data.Length > 3 ? (int)data[3] : 0);
                        break;
                    case MsgBalloon:
                        if (!SenderIsMaster(sender)) return;
                        OnBalloonExplode((int)data[2]);
                        break;
                    case MsgLasso:
                        if (!SenderIsMaster(sender)) return;
                        OnLassoResult((int)data[2]);
                        break;
                    case MsgLaunch:
                        if (!SenderIsMaster(sender)) return;
                        OnLaunch((int)data[2], (Vector3)data[3]);
                        break;
                    case MsgMinionState:
                        if (!SenderIsMaster(sender)) return;
                        OnMinionState((float[])data[2]);
                        break;
                    case MsgMinionDie:
                        if (!SenderIsMaster(sender)) return;
                        OnMinionDie((int)data[2], (bool)data[3], (Vector3)data[4]);
                        break;
                    case MsgDamage:
                        if (!SenderIsMaster(sender)) return;
                        OnDamage((int)data[2], (int)data[3], (int)data[4]);
                        break;
                    case MsgLaser:
                        if (!SenderIsSeeker(sender) || Phase != Phase.Hunting) return;
                        _laserAim = (Vector3)data[2];
                        _laserChargeUntil = Time.time + LaserCharge;
                        _laserEndTime = _laserChargeUntil + Plugin.LaserDuration.Value;
                        _laserTickAt = 0f;
                        if (_monster != null) { _monster.PlayRoar(); _monster.PlaySpecial(AbilityType.Laser, LaserCharge + Plugin.LaserDuration.Value); }
                        Plugin.Log.LogInfo("[Monster] laser fired");
                        break;
                    case MsgScore:
                        if (!SenderIsMaster(sender)) return;
                        _sbNames = (string[])data[2];
                        _sbRound = (int[])data[3];
                        _sbTotal = (int[])data[4];
                        _sbSeeker = (bool[])data[5];
                        _resultsUntil = (bool)data[6] ? Time.time + 10f : 0f;
                        break;
                    case MsgChoose:
                        // Only the host decides (its own phase timer), then tells everyone – so all players always
                        // see the same monster. Before, each PC decided alone and a pick at the end of the hiding
                        // time could be taken by the monster player but refused by the host.
                        if (!IsHost) return;
                        if (!SenderIsSeeker(sender) || !_roundSeekerChooses) return;
                        var chosen = (string)data[2];
                        if (MonsterCatalog.Find(chosen) == null) return;
                        if (Phase != Phase.Hiding)
                        {
                            Plugin.Log.LogInfo($"[Monster] pick '{chosen}' refused – the hunt already started");
                            Send(MsgMonsterSet, _monsterName); // make sure the monster player shows the current one
                            return;
                        }
                        Send(MsgMonsterSet, chosen);
                        break;
                    case MsgBashStop:
                        if (!SenderIsSeeker(sender)) return;
                        OnBashStop();
                        break;
                    case MsgOwner:
                        if (!SenderIsMaster(sender)) return;
                        OnOwner((int)data[2], (int)data[3], data.Length > 4 && data[4] is bool eqp && eqp);
                        break;
                    case MsgSelfTest:
                        OnSelfTestMsg(data);
                        break;
                    case MsgFreeItem:
                        if (IsHost) HostGiveFreeItem(sender, (string)data[2]);
                        break;
                    case MsgDebug:
                        if (!SenderIsMaster(sender)) return;
                        OnDebug((int)data[2], (Vector3)data[3]);
                        break;
                    case MsgMonsterSet:
                        if (!SenderIsMaster(sender)) return;
                        var setName = (string)data[2];
                        if (MonsterCatalog.Find(setName) == null) return;
                        if (setName != _monsterName) { SwitchMonster(setName); Plugin.Log.LogInfo($"[Monster] seeker chose '{setName}'"); }
                        break;
                    case MsgAim:
                        if (!SenderIsSeeker(sender)) return;
                        if (Seeker != null && !GameRefs.IsLocal(Seeker)) _laserAim = (Vector3)data[2];
                        break;
                    case MsgRoar:
                        if (!SenderIsSeeker(sender) || Phase != Phase.Hunting) return;
                        if (_monster != null)
                        {
                            _monster.PlayRoar();
                            Plugin.Log.LogInfo("[Monster] roar -> " + _monster.LastSoundInfo);
                        }
                        OnRoarScan((Vector3)data[2]);
                        break;
                }
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogError("Bad Hide&Seek message: " + ex);
            }
        }

        // =====================================================================
        // Round flow
        // =====================================================================
        private void HostStartRound()
        {
            if (!IsHost || RoundActive || !InLevel()) return;
            if (!LevelLoaded())
            {
                // a round in the loading screen: players aren't spawned yet, items and inventory don't work
                Plugin.Log.LogInfo("[Round] not started – the level is still loading");
                Banner(L.LevelLoading, new Color(1f, 0.8f, 0.3f), 2f);
                return;
            }
            bool test = (Plugin.TestMode.Value || SelfTestRunning) && !SelfTestRealRounds;
            var alive = AllPlayers().Where(IsAlive).ToList();
            if (alive.Count < 2 && SemiFunc.IsMultiplayer() && !test) return;
            if (alive.Count == 0) return;

            PlayerAvatar seeker = _selectedViewId >= 0 ? alive.FirstOrDefault(p => p.photonView.ViewID == _selectedViewId) : null;
            if (seeker == null && Plugin.TurnOrder.Value && !SelfTestRunning) seeker = NextSeekerInLine(alive);
            // In test mode "random" means: you are the monster.
            if (seeker == null && test) seeker = alive.FirstOrDefault(p => p.isLocal);
            if (seeker == null) seeker = alive[Random.Range(0, alive.Count)];

            _lastSeekerActor = ActorOf(seeker);

            string monster = _selectedMonster;
            var catalog = MonsterCatalog.Entries;
            if (monster == RandomMonster || MonsterCatalog.Find(monster) == null)
                monster = catalog.Count > 0 ? catalog[Random.Range(0, catalog.Count)].Name : "";

            int[] hiders = alive.Where(p => p != seeker).Select(p => p.photonView.ViewID).ToArray();

            _killCooldown.Clear();
            ClearDummies();
            _roundTest = test;
            _attackCount = _killCount = 0;
            _lastAttackInfo = "-";
            if (!test) HostBeginScoring(seeker, alive.Where(p => p != seeker));
            if (test)
            {
                Vector3 c = GameRefs.IsLocal(seeker) && PlayerController.instance != null ? PlayerController.instance.transform.position : seeker.transform.position;
                SpawnDummyRing(c, Plugin.TestDummyCount.Value, 5f);
                Plugin.Log.LogInfo($"[Test] round start: {_dummies.Count} dummies around {c}");
            }

            Send(MsgStart,
                seeker.photonView.ViewID,
                test ? Mathf.Min(Plugin.HideTime.Value, Plugin.SeekerChoosesMonster.Value ? 15f : 3f) : Plugin.HideTime.Value,
                Plugin.RoundTime.Value,
                Plugin.SeekerSpeed.Value,
                Plugin.SeekerInfiniteStamina.Value,
                Plugin.SeekerInvincible.Value,
                Plugin.BlindSeekerWhileHiding.Value,
                Plugin.MonsterScale.Value,
                hiders,
                monster,
                Plugin.AttackRange.Value,
                Plugin.SeekerChoosesMonster.Value,
                Plugin.BanWeapons.Value && Plugin.Mode.Value == GameMode.Monster, // classic: weapons are the point
                Plugin.FreeItem.Value,
                Plugin.Mode.Value == GameMode.Classic);
            if (RoundHasPicking) StartCoroutine(HostPickPhase(test ? Mathf.Min(Plugin.PickSeconds.Value, 20f) : Plugin.PickSeconds.Value));
            HostRechargeAll();
            HostSendItemLists();
            _menuOpen = false;
        }

        private void OnStart(int seekerId, float hide, float hunt, float speed, bool infStamina,
            bool invincible, bool blind, float scale, int[] hiders, string monster, float attackRange, bool seekerChooses)
        {
            if (RoundActive) EndRoundLocal(Winner.Aborted, false);
            _voteOpen = false;
            _revealIds = new int[0];
            if (_afterRound != null) { StopCoroutine(_afterRound); _afterRound = null; }

            var seeker = FindByViewId(seekerId);
            if (seeker == null)
            {
                Plugin.Log.LogWarning("Seeker not found for view id " + seekerId);
                return;
            }

            Seeker = seeker;
            _roundHuntTime = hunt;
            _roundSpeed = speed;
            _roundInfStamina = infStamina;
            SeekerInvincibleThisRound = invincible;
            _roundBlind = blind;
            _roundAttackRange = attackRange;
            _roundScale = scale;
            _roundSeekerChooses = seekerChooses;
            _hideDuration = Mathf.Max(1f, hide);
            _choiceOpen = seekerChooses && GameRefs.IsLocal(seeker);
            _specialReadyAt = 0f;
            _laserEndTime = -1f;
            ClearAbilities();
            ClearTrackers();
            _hiderViewIds.Clear();
            foreach (var h in hiders) _hiderViewIds.Add(h);
            _thirdPerson = Plugin.ThirdPerson.Value;
            _attackReadyAt = _roarReadyAt = 0f;

            Phase = Phase.Hiding;
            _hostEndSent = false;
            _freeItemTaken = false; _startWeaponTaken = false; _freePickOpen = false;
            _hostFreeItemGiven.Clear(); _hostStartWeaponGiven.Clear();
            _gunActors.Clear();
            Later(1f, () => { if (CanPickFreeItem) Banner(L.FreeItemPress, new Color(0.4f, 0.7f, 1f), 4f); });
            _phaseEndTime = Time.time + hide;
            _pickEndAt = 0f;
            Later(0.5f, HealLocalFull); // everyone starts a round with full health

            RemoveAfterMonster();
            _nextRoundAt = 0f;
            _inspectEndAt = 0f;
            _monster = MonsterVisual.Create(seeker, monster, scale);
            _monsterName = _monster != null ? _monster.MonsterName : monster;

            Plugin.Log.LogInfo($"Round started. Seeker: {NameOf(seeker)} as '{_monsterName}', hiders: {hiders.Length}");
        }

        private void OnKill(int victimId)
        {
            var victim = FindByViewId(victimId);
            if (victim == null) return;
            Banner(L.Caught(NameOf(victim)), new Color(1f, 0.35f, 0.2f), 3f);
            if (_monster != null) _monster.PlayAttack();

            if (!victim.isLocal || !IsAlive(victim)) return;

            var health = victim.playerHealth;
            try
            {
                if (health != null)
                {
                    Compat.Set(health, "godMode", false);
                    Compat.Set(health, "invincibleTimer", 0f);
                    int dmg = Mathf.Max(Compat.Get(health, "health", 100), Compat.Get(health, "maxHealth", 100)) + 999;
                    Compat.Call(health, "Hurt", dmg, false);
                }
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogDebug("Hurt failed: " + ex.Message);
            }
            StartCoroutine(EnsureDead(victim));
        }

        private System.Collections.IEnumerator EnsureDead(PlayerAvatar victim)
        {
            yield return new WaitForSeconds(0.4f);
            if (victim != null && IsAlive(victim))
            {
                if (!Compat.Call(victim, "PlayerDeath", -1))
                    Plugin.Log.LogError("PlayerDeath could not be called in this game version");
            }
        }

        private void EndRoundLocal(Winner winner, bool showBanner)
        {
            if (!RoundActive) return;
            string seekerName = NameOf(Seeker);
            if (IsHost && showBanner && winner != Winner.Aborted && !_roundTest && Plugin.AfterRound.Value && InLevel())
            {
                // all hiders of this round get marked while everyone looks at the hiding spots
                HostBeginAfterRound(_hiderViewIds.ToList());
            }
            bool afterRound = winner != Winner.Aborted && !_roundTest && InLevel();

            _laserEndTime = -1f;
            ClearAbilities();
            if (afterRound) KeepMonsterAfterRound(); // stays a monster until the next round
            else { if (_monster != null) _monster.Remove(); RemoveAfterMonster(); _nextRoundAt = 0f; }
            _monster = null;
            ThirdPersonCamera.Active = false;
            ThirdPersonCamera.RestoreAll();
            ShowOwnBody(false);

            Phase = Phase.None;
            Seeker = null;
            _hiderViewIds.Clear();
            _killCooldown.Clear();
            SeekerInvincibleThisRound = false;
            ClearDummies();
            _roundTest = false;

            if (!showBanner) return;
            switch (winner)
            {
                case Winner.Seeker: Banner(L.SeekerWins(seekerName), new Color(1f, 0.2f, 0.2f), 8f); break;
                case Winner.Hiders: Banner(L.HidersWin, new Color(0.3f, 1f, 0.4f), 8f); break;
                case Winner.MonsterDied: Banner(L.MonsterDied(seekerName), new Color(0.3f, 1f, 0.4f), 8f); break;
                default: Banner(L.Aborted, Color.white, 4f); break;
            }
        }

        // =====================================================================
        // GUI
        // =====================================================================
        private void EnsureStyles()
        {
            float s = Screen.height / 1080f;
            if (_bigStyle == null)
            {
                _bigStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, wordWrap = true };
                _hudStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperCenter, fontStyle = FontStyle.Bold };
                _smallStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerCenter, fontStyle = FontStyle.Bold };
            }
            _bigStyle.fontSize = Mathf.RoundToInt(44 * s);
            _hudStyle.fontSize = Mathf.RoundToInt(24 * s);
            _smallStyle.fontSize = Mathf.RoundToInt(20 * s);
        }

        private bool CursorWanted =>
            _menuOpen || _debugOpen || _animTunerOpen || _freePickOpen || VoteVisible || (_choiceOpen && RoundActive && Phase == Phase.Hiding && Seeker != null && GameRefs.IsLocal(Seeker));

        private static void ShowCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        // The game locks / hides the cursor again later in the frame (its own cursor manager / menus), so it's also
        // freed after everything else ran (LateUpdate) and right before our menu is drawn (OnGUI).
        private void LateUpdate()
        {
            Safe("tracker shapes", DrawTrackedShapes);
            if (CursorWanted) ShowCursor();
        }

        private void OnGUI()
        {
            if (CursorWanted && Event.current != null && Event.current.type == EventType.Repaint) ShowCursor();
            EnsureStyles();
            float sw = Screen.width, sh = Screen.height;
            float u = sh / 1080f;
            int secs = Mathf.Max(0, Mathf.CeilToInt(_phaseEndTime - Time.time));
            bool localIsSeeker = RoundActive && Seeker != null && GameRefs.IsLocal(Seeker);

            if (RoundActive)
            {
                if (localIsSeeker && Phase == Phase.Hiding)
                {
                    if (_roundBlind)
                    {
                        GUI.color = Color.black;
                        GUI.DrawTexture(new Rect(0, 0, sw, sh), _white);
                    }
                    GUI.color = new Color(1f, 0.15f, 0.15f);
                    ShadowLabel(new Rect(0, sh * 0.36f, sw, 80 * u), L.YouAreSeeker, _bigStyle);
                    GUI.color = new Color(1f, 0.6f, 0.5f);
                    ShadowLabel(new Rect(0, sh * 0.44f, sw, 60 * u), _monsterName, _hudStyle);
                    GUI.color = Color.white;
                    ShadowLabel(new Rect(0, sh * 0.5f, sw, 80 * u), Picking ? L.WaitForPick : L.WaitForHiders(secs), _bigStyle);
                    if (_roundSeekerChooses && !_choiceOpen)
                    {
                        GUI.color = new Color(1f, 0.8f, 0.6f);
                        ShadowLabel(new Rect(0, sh * 0.6f, sw, 40 * u), L.ReopenChoice, _hudStyle);
                    }
                }
                else if (localIsSeeker && Phase == Phase.Hunting)
                {
                    GUI.color = new Color(0.6f, 0f, 0f, 0.14f);
                    GUI.DrawTexture(new Rect(0, 0, sw, sh), _white);
                    GUI.color = Color.white;
                    DrawRevealMarkers(u);
                    if (!_roundClassic) DrawAbilityBar(sw, sh, u);
                }
                else if (Phase == Phase.Hiding)
                {
                    GUI.color = new Color(1f, 0.85f, 0.2f);
                    ShadowLabel(new Rect(0, sh * 0.15f, sw, 80 * u), Picking ? L.InTruck(NameOf(Seeker), _roundClassic ? L.TheHunter : _monsterName) : L.HideNow(NameOf(Seeker), _roundClassic ? L.TheHunter : _monsterName, secs), _bigStyle);
                    if (_monster != null)
                    {
                        GUI.color = Abilities.UnityColor(_monster.Ability);
                        ShadowLabel(new Rect(0, sh * 0.15f + 70 * u, sw, 40 * u), "★ " + L.Special + ": " + Abilities.Name(_monster.Ability) + " – " + Abilities.Description(_monster.Ability), _hudStyle);
                    }
                }

                if (!localIsSeeker) { DrawStunOverlay(sw, sh); DrawTranqOverlay(sw, sh); }
                // (no red screen flash for hiders any more – the message is enough)

                GUI.color = Color.white;
                string hud = Phase == Phase.Hiding ? L.Hiding(secs) : L.Hunt(secs, CountAliveHidersLocal());
                ShadowLabel(new Rect(0, 12, sw, 40 * u), hud, _hudStyle);
            }

            if (!string.IsNullOrEmpty(_bannerText) && Time.time < _bannerUntil)
            {
                GUI.color = _bannerColor;
                ShadowLabel(new Rect(0, sh * 0.62f, sw, 90 * u), _bannerText, _bigStyle);
            }
            GUI.color = Color.white;

            if (RoundActive && _roundTest && _debugOverlay)
            {
                try { DrawDebugOverlay(u); }
                catch (System.Exception ex) { _lastError = "overlay: " + ex.Message; }
            }

            if (Time.time < _resultsUntil && _sbNames.Length > 0) DrawResults(sw, sh, u);
            try { DrawTrackedMarkers(u); } catch (System.Exception ex) { _lastError = "trackers: " + ex.Message; }
            try { DrawRevealSurvivors(u); } catch (System.Exception ex) { _lastError = "reveal: " + ex.Message; }
            try { DrawInspect(sw, u); } catch (System.Exception ex) { _lastError = "inspect: " + ex.Message; }
            try { DrawPick(sw, u); } catch (System.Exception ex) { _lastError = "pick: " + ex.Message; }
            if (!_menuOpen)
            {
                try { DrawVote(sw, sh, u); }
                catch (System.Exception ex) { if (ex is ExitGUIException) throw; _lastError = "vote: " + ex.Message; }
            }

            if (_choiceOpen && RoundActive && Phase == Phase.Hiding && localIsSeeker)
            {
                GUI.color = Color.white;
                try { DrawChoiceScreen(sw, sh, u); }
                catch (System.Exception ex) { _lastError = "choice: " + ex.Message; }
            }

            if (_menuOpen)
            {
                try { DrawStartMenu(sw, sh, u); }
                catch (System.Exception ex) { _lastError = "menu: " + ex.Message; GUI.color = Color.white; }
            }
            if (_freePickOpen)
            {
                try { DrawFreeItemPicker(sw, sh, u); }
                catch (System.Exception ex) { if (ex is ExitGUIException) throw; _lastError = "free item: " + ex.Message; GUI.color = Color.white; GUI.enabled = true; }
            }
            if (_debugOpen)
            {
                try { DrawDebugMenu(sw, sh, u); }
                catch (System.Exception ex) { if (ex is ExitGUIException) throw; _lastError = "debug menu: " + ex.Message; GUI.color = Color.white; GUI.enabled = true; }
            }
            if (_animTunerOpen)
            {
                try { DrawAnimTuner(sw, sh, u); }
                catch (System.Exception ex) { if (ex is ExitGUIException) throw; _lastError = "anim tuner: " + ex.Message; GUI.color = Color.white; GUI.enabled = true; }
            }
        }

        private void DrawDebugOverlay(float u)
        {
            if (_debugStyle == null)
                _debugStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, wordWrap = true, richText = false };
            _debugStyle.fontSize = Mathf.RoundToInt(16 * u);

            var cat = MonsterCatalog.Entries;
            int idx = -1;
            for (int i = 0; i < cat.Count; i++) if (cat[i].Name == _monsterName) idx = i;
            string text =
                $"{L.TestModeTitle}\n" +
                $"Monster: {_monsterName}  ({idx + 1}/{cat.Count})\n" +
                (_monster != null ? _monster.DebugInfo + "\n" : "") +
                $"Camera: {(ThirdPersonCamera.Active ? (ThirdPersonCamera.Working ? "third person" : "third person NOT WORKING") : "first person")}   Phase: {Phase}\n" +
                $"Last sound: {(_monster != null ? _monster.LastSoundInfo : "-")}\n" +
                $"Dummies alive: {AliveDummies().Count}   Attacks: {_attackCount}   Kills: {_killCount}\n" +
                $"Last attack: {_lastAttackInfo}\n" +
                $"Attack range: {_roundAttackRange:0.0}m   Damage: {Plugin.AttackDamage.Value}\n" +
                $"[Diag] local seeker: {(Seeker != null && GameRefs.IsLocal(Seeker))}  isLocal: {Seeker?.isLocal}  " +
                $"typing: {GameRefs.IsTyping}  camera: {ThirdPersonCamera.MainCameraName} ({ThirdPersonCamera.GameCameraCount} cams) " +
                $"(moved {ThirdPersonCamera.CamerasMoved}, last frame {Time.frameCount - ThirdPersonCamera.AppliedFrame} ago)\n" +
                $"[Diag] clicks L/R: {_rawAttackPresses}/{_rawRoarPresses}  pos: {SeekerPosition():F1}\n" +
                $"[Diag] last error: {_lastError}\n\n" +
                L.TestKeys;

            var rect = new Rect(12, 60 * u, 640 * u, 500 * u);
            GUI.color = new Color(0, 0, 0, 0.6f);
            GUI.DrawTexture(rect, _white);
            GUI.color = Color.white;
            GUI.Label(new Rect(rect.x + 8, rect.y + 6, rect.width - 16, rect.height - 12), text, _debugStyle);
        }

        private void DrawResults(float sw, float sh, float u)
        {
            if (_scoreStyle == null)
                _scoreStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _scoreStyle.fontSize = Mathf.RoundToInt(22 * u);
            float rowH = 34 * u, w = 560 * u;
            float h = (2 + _sbNames.Length) * rowH + 20 * u;
            var box = new Rect((sw - w) / 2f, sh * 0.12f, w, h);
            GUI.color = new Color(0, 0, 0, 0.75f);
            GUI.DrawTexture(box, _white);
            GUI.color = new Color(1f, 0.85f, 0.3f);
            GUI.Label(new Rect(box.x + 16 * u, box.y + 8 * u, w, rowH), L.ScoreTitle, _scoreStyle);
            for (int i = 0; i < _sbNames.Length; i++)
            {
                float y = box.y + 8 * u + (i + 1.3f) * rowH;
                bool seeker = i < _sbSeeker.Length && _sbSeeker[i];
                GUI.color = seeker ? new Color(1f, 0.45f, 0.4f) : Color.white;
                GUI.Label(new Rect(box.x + 16 * u, y, w * 0.6f, rowH), $"{i + 1}. {_sbNames[i]}{(seeker ? "  (" + L.SeekerWord + ")" : "")}", _scoreStyle);
                GUI.color = new Color(0.6f, 1f, 0.6f);
                GUI.Label(new Rect(box.x + w * 0.62f, y, w * 0.18f, rowH), "+" + (i < _sbRound.Length ? _sbRound[i] : 0), _scoreStyle);
                GUI.color = Color.white;
                GUI.Label(new Rect(box.x + w * 0.8f, y, w * 0.2f, rowH), (i < _sbTotal.Length ? _sbTotal[i] : 0).ToString(), _scoreStyle);
            }
            GUI.color = Color.white;
        }

        private void DrawScoreList(bool hostControls)
        {
            GUILayout.Space(6);
            GUILayout.Label(L.ScoreTitle);
            if (_sbNames.Length == 0) GUILayout.Label("  " + L.NoScores);
            for (int i = 0; i < _sbNames.Length; i++)
                GUILayout.Label($"  {i + 1}. {_sbNames[i]}: {(i < _sbTotal.Length ? _sbTotal[i] : 0)}");
            if (hostControls && _sbNames.Length > 0 && GUILayout.Button(L.ResetScores)) HostResetScores();
        }

        // =====================================================================
        // Monster selection screen (seeker, hiding phase)
        // =====================================================================
        private Texture2D Tex(Color c)
        {
            if (_texCache.TryGetValue(c, out var t) && t != null) return t;
            t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            _texCache[c] = t;
            return t;
        }

        private void EnsureChoiceStyles(float u)
        {
            if (_cardStyle == null)
            {
                _cardStyle = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.UpperLeft, wordWrap = true, richText = true };
                _cardStyle.normal.background = Tex(new Color(0.11f, 0.08f, 0.09f, 0.97f));
                _cardStyle.hover.background = Tex(new Color(0.22f, 0.12f, 0.13f, 1f));
                _cardStyle.active.background = Tex(new Color(0.40f, 0.10f, 0.10f, 1f));
                _cardStyle.normal.textColor = _cardStyle.hover.textColor = _cardStyle.active.textColor = Color.white;

                _cardSelStyle = new GUIStyle(_cardStyle);
                _cardSelStyle.normal.background = Tex(new Color(0.55f, 0.08f, 0.08f, 1f));
                _cardSelStyle.hover.background = Tex(new Color(0.62f, 0.10f, 0.10f, 1f));

                _chTitle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
                _chBody = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = true, alignment = TextAnchor.UpperLeft };
                _chBtn = new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold };
                _chBtn.normal.background = Tex(new Color(0.18f, 0.16f, 0.17f, 1f));
                _chBtn.hover.background = Tex(new Color(0.28f, 0.24f, 0.25f, 1f));
                _chBtn.normal.textColor = _chBtn.hover.textColor = Color.white;
                _chBtnMain = new GUIStyle(_chBtn);
                _chBtnMain.normal.background = Tex(new Color(0.70f, 0.10f, 0.08f, 1f));
                _chBtnMain.hover.background = Tex(new Color(0.85f, 0.15f, 0.10f, 1f));
            }
            _cardStyle.fontSize = _cardSelStyle.fontSize = Mathf.RoundToInt(19 * u);
            _cardStyle.padding = _cardSelStyle.padding = new RectOffset((int)(12 * u), (int)(10 * u), (int)(9 * u), (int)(6 * u));
            _chTitle.fontSize = Mathf.RoundToInt(34 * u);
            _chBody.fontSize = Mathf.RoundToInt(18 * u);
            _chBtn.fontSize = _chBtnMain.fontSize = Mathf.RoundToInt(20 * u);
        }

        private void DrawChoiceScreen(float sw, float sh, float u)
        {
            EnsureChoiceStyles(u);
            var list = MonsterCatalog.Entries;
            float left = Mathf.Max(0f, _phaseEndTime - Time.time);

            // dim everything
            GUI.color = new Color(0, 0, 0, 0.92f);
            GUI.DrawTexture(new Rect(0, 0, sw, sh), _white);
            GUI.color = Color.white;

            float pw = Mathf.Min(sw - 40 * u, 1280 * u), ph = Mathf.Min(sh - 40 * u, 820 * u);
            var panel = new Rect((sw - pw) / 2f, (sh - ph) / 2f, pw, ph);
            GUI.DrawTexture(panel, Tex(new Color(0.06f, 0.045f, 0.05f, 1f)));
            GUI.DrawTexture(new Rect(panel.x, panel.y, panel.width, 4 * u), Tex(new Color(0.8f, 0.1f, 0.08f, 1f)));

            float pad = 24 * u;
            // header: title + countdown
            GUI.color = new Color(1f, 0.25f, 0.2f);
            GUI.Label(new Rect(panel.x + pad, panel.y + 14 * u, pw * 0.7f, 50 * u), L.ChooseYourMonster.ToUpperInvariant(), _chTitle);
            GUI.color = Color.white;
            var cdStyle = new GUIStyle(_chTitle) { alignment = TextAnchor.MiddleRight };
            GUI.Label(new Rect(panel.x + pw * 0.5f, panel.y + 14 * u, pw * 0.5f - pad, 50 * u), $"{Mathf.CeilToInt(left)}s", cdStyle);
            GUI.color = new Color(1f, 1f, 1f, 0.75f);
            GUI.Label(new Rect(panel.x + pad, panel.y + 62 * u, pw - 2 * pad, 26 * u), L.ChoiceHint(Mathf.CeilToInt(left)), _chBody);
            // countdown bar
            var bar = new Rect(panel.x + pad, panel.y + 92 * u, pw - 2 * pad, 6 * u);
            GUI.color = Color.white;
            GUI.DrawTexture(bar, Tex(new Color(1f, 1f, 1f, 0.12f)));
            GUI.DrawTexture(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01(left / _hideDuration), bar.height), Tex(new Color(0.9f, 0.15f, 0.1f, 1f)));

            // grid of monster cards (left)
            float top = panel.y + 112 * u, bottom = panel.yMax - pad;
            float gridW = pw * 0.64f;
            var gridRect = new Rect(panel.x + pad, top, gridW - pad, bottom - top);
            int cols = gridRect.width > 700 * u ? 3 : 2;
            float gap = 10 * u, cardH = 66 * u;
            float cardW = (gridRect.width - 18 * u - gap * (cols - 1)) / cols;
            int rows = Mathf.CeilToInt(list.Count / (float)cols);
            var content = new Rect(0, 0, gridRect.width - 18 * u, rows * (cardH + gap));
            _choiceScroll = UiUtil.VScroll(gridRect, _choiceScroll, content);
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                bool sel = e.Name == _monsterName;
                var r = new Rect((i % cols) * (cardW + gap), (i / cols) * (cardH + gap), cardW, cardH);
                var ab = e.Ability;
                string tags = $"<color={Abilities.Color(ab)}>★ {Abilities.Name(ab)}</color>";
                string text = $"<b>{e.Name}</b>\n<size={Mathf.RoundToInt(15 * u)}>{tags}</size>";
                if (GUI.Button(r, text, sel ? _cardSelStyle : _cardStyle) && !sel) Send(MsgChoose, e.Name);
            }
            GUI.EndScrollView();

            // details (right)
            var det = new Rect(panel.x + gridW + pad * 0.5f, top, pw - gridW - pad * 1.5f, bottom - top);
            GUI.DrawTexture(det, Tex(new Color(0.10f, 0.075f, 0.08f, 1f)));
            var entry = MonsterCatalog.Find(_monsterName);
            float dx = det.x + 18 * u, dw = det.width - 36 * u, dy = det.y + 16 * u;
            GUI.color = new Color(1f, 0.6f, 0.5f);
            GUI.Label(new Rect(dx, dy, dw, 26 * u), L.YouAre, _chBody);
            GUI.color = Color.white;
            var nameStyle = new GUIStyle(_chTitle) { wordWrap = true, fontSize = Mathf.RoundToInt(30 * u) };
            GUI.Label(new Rect(dx, dy + 26 * u, dw, 80 * u), _monsterName ?? "?", nameStyle);
            string abilities =
                $"<b>{L.Abilities}</b>\n" +
                $"• {BindName(_attackAction)}: {L.AbilityAttack}\n" +
                $"• {BindName(_roarAction)}: {L.AbilityRoar}\n" +
                (entry != null ? $"• <color={Abilities.Color(entry.Ability)}><b>{BindName(_specialAction)}: ★ {Abilities.Name(entry.Ability)}</b>\n   {Abilities.Description(entry.Ability)}</color>\n" : "") +
                $"• {BindName(_viewAction)}: {L.AbilityView}\n\n" +
                $"<color=#bfb3b5>{L.ChoiceInfo}</color>";
            GUI.Label(new Rect(dx, dy + 110 * u, dw, det.height - 110 * u - 140 * u), abilities, _chBody);

            float by = det.yMax - 128 * u;
            if (GUI.Button(new Rect(dx, by, dw, 52 * u), L.RandomMonster, _chBtn) && list.Count > 0)
                Send(MsgChoose, list[Random.Range(0, list.Count)].Name);
            if (GUI.Button(new Rect(dx, by + 62 * u, dw, 56 * u), L.Done + "  (Enter)", _chBtnMain))
                _choiceOpen = false;
        }

        /// <summary>Keyboard control for the selection screen: arrows/WASD move, Enter closes, C reopens.</summary>
        private void ChoiceKeys()
        {
            if (!RoundActive || Phase != Phase.Hiding || !_roundSeekerChooses || Seeker == null || !GameRefs.IsLocal(Seeker)) return;
            var kb = Keyboard.current;
            if (kb == null) return;
            if (!_choiceOpen)
            {
                if (kb[Key.C].wasPressedThisFrame) _choiceOpen = true;
                return;
            }
            if (kb[Key.Enter].wasPressedThisFrame || kb[Key.NumpadEnter].wasPressedThisFrame) { _choiceOpen = false; return; }

            var list = MonsterCatalog.Entries;
            if (list.Count == 0) return;
            int cols = 3;
            int step = 0;
            if (kb[Key.RightArrow].wasPressedThisFrame || kb[Key.D].wasPressedThisFrame) step = 1;
            else if (kb[Key.LeftArrow].wasPressedThisFrame || kb[Key.A].wasPressedThisFrame) step = -1;
            else if (kb[Key.DownArrow].wasPressedThisFrame || kb[Key.S].wasPressedThisFrame) step = cols;
            else if (kb[Key.UpArrow].wasPressedThisFrame || kb[Key.W].wasPressedThisFrame) step = -cols;
            if (step == 0) return;
            int idx = 0;
            for (int i = 0; i < list.Count; i++) if (list[i].Name == _monsterName) idx = i;
            idx = Mathf.Clamp(idx + step, 0, list.Count - 1);
            if (list[idx].Name != _monsterName) Send(MsgChoose, list[idx].Name);
        }

        private static string BindName(InputAction a)
        {
            try { return a.GetBindingDisplayString(); } catch { return "?"; }
        }

        private static string Cooldown(float readyAt)
        {
            float left = readyAt - Time.time;
            return left > 0 ? $" ({left:0.0}s)" : "";
        }

        private int CountAliveHidersLocal() =>
            AllPlayers().Count(p => _hiderViewIds.Contains(p.photonView.ViewID) && IsAlive(p)) + AliveDummies().Count;

        private static void ShadowLabel(Rect r, string text, GUIStyle style)
        {
            var c = GUI.color;
            GUI.color = new Color(0, 0, 0, c.a * 0.85f);
            GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), text, style);
            GUI.color = c;
            GUI.Label(r, text, style);
        }
    }
}
