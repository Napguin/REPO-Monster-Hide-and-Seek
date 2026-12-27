using System.Linq;
using System.Collections.Generic;

namespace HideAndSeekMonster
{
    internal enum AbilityType
    {
        None = 0,
        Laser = 1,     // Clown: the game's laser
        Shot = 2,      // long range single shot
        Sprint = 3,    // 1.5x speed, damages everyone close
        Leap = 4,      // jump forward, kills on contact with a larger reach
        Reveal = 5,    // "Radar Ping": shows hiders in range (they are not told)
        Throw = 6,     // throw a projectile that kills on hit
        Shockwave = 7, // stun / slow every hider nearby
        FlyingCharge = 8, // Apex Predator: fly + damage everyone close (attack form)
        Bomb = 9,        // Cleanup Crew: throws its head – explosion + uranium cloud
        Puke = 10,       // Spewer: vomit stream in front of it
        Levitate = 11,   // Mentalist: lifts hiders up and slams them down
        Slam = 12,       // Trudge: ground slam with knock-back
        Pull = 13,       // Heart Hugger: gas that pulls hiders towards it
        Gamble = 14,     // Gambit: random special
        FlyingGrab = 15, // Oogly: invisible bubble that stuns hiders around it
        ZeroGGrab = 16,  // Mentalist: stun bubble + zero gravity inside
        NoxiousGas = 17, // Heart Hugger: 5 big lingering gas clouds that tranquilize hiders
        Swarm = 18,      // Gnome / Banger: summon 5 allies that hunt hiders on their own
        Charge = 19,     // Robe / Headgrab: freeze, then dash forward horizontally (60 damage on contact)
        Lunge = 20,      // Headman / Chef: like Charge, but in the camera direction (also up / in the air)
        ItemThrow = 21,  // Rugrat: pick up a valuable, use again to throw it very fast
        Tornado = 22,    // Bowtie: wandering tornado that whirls items around and flings them out
        Launch = 23,     // Upscream: the closest hider tumbles and is launched in the camera direction
        Impulse = 24,    // Trudge: hiders around tumble, get sucked in, then blasted away
        Lasso = 25,      // Snatcher (pony): lasso in the camera direction, reels a hit hider in for 5 s
        BalloonMines = 26, // Birthday Boy: hovering balloon mines (max 5), 40 damage when a hider comes close
        TumbleBash = 27   // Tick: roll around fast, bounce off walls, knock hiders over
    }

    internal static class Abilities
    {
        // Which special each monster of the game gets (by in-game name, lower case).
        private static readonly Dictionary<string, AbilityType> ByMonster = new Dictionary<string, AbilityType>
        {
            { "clown", AbilityType.Laser },
            { "huntsman", AbilityType.Shot },
            { "robe", AbilityType.Charge },
            { "reaper", AbilityType.Sprint },
            { "animal", AbilityType.Sprint },
            { "headman", AbilityType.Lunge },
            { "headgrab", AbilityType.Charge },
            { "upscream", AbilityType.Launch },
            { "snatcher", AbilityType.Lasso },
            { "chef", AbilityType.Lunge },
            { "tick", AbilityType.TumbleBash },
            { "apex predator", AbilityType.FlyingCharge },
            { "peeper", AbilityType.Reveal },
            { "mentalist", AbilityType.ZeroGGrab },
            { "loom", AbilityType.Reveal },
            { "oogly", AbilityType.FlyingGrab },
            { "elsa", AbilityType.Sprint },
            { "rugrat", AbilityType.ItemThrow },
            { "cleanup crew", AbilityType.Bomb },
            { "spewer", AbilityType.Puke },
            { "birthday boy", AbilityType.BalloonMines },
            { "bowtie", AbilityType.Tornado },
            { "trudge", AbilityType.Impulse },
            { "heart hugger", AbilityType.NoxiousGas },
            { "gnome", AbilityType.Swarm },
            { "banger", AbilityType.Swarm },
            { "gambit", AbilityType.Gamble },
            { "bella", AbilityType.Sprint },
            { "pony", AbilityType.Lasso },
        };

        public static AbilityType For(MonsterCatalog.Entry e)
        {
            if (e == null) return AbilityType.Sprint;
            if (e.HasLaser) return AbilityType.Laser;
            return ByMonster.TryGetValue(e.Name.ToLowerInvariant(), out var a) ? a : AbilityType.Sprint;
        }

        /// <summary>Cooldown in seconds after use (laser: see config).</summary>
        public static float Cooldown(AbilityType a)
        {
            switch (a)
            {
                case AbilityType.Laser: return 40f;
                case AbilityType.Shot: return 15f;
                case AbilityType.Sprint: return 40f;
                case AbilityType.FlyingCharge: return 30f;
                case AbilityType.Bomb: return 40f;
                case AbilityType.Puke: return 30f;
                case AbilityType.Levitate: return 20f;
                case AbilityType.Slam: return 10f;
                case AbilityType.Pull: return 16f;
                case AbilityType.Gamble: return 30f;
                case AbilityType.FlyingGrab: return 30f;
                case AbilityType.ZeroGGrab: return 30f;
                case AbilityType.NoxiousGas: return 40f;
                case AbilityType.Swarm: return SwarmLife + 60f; // 60 s after they are gone
                case AbilityType.Charge: return 30f;
                case AbilityType.Lunge: return 30f;
                case AbilityType.ItemThrow: return 6f;
                case AbilityType.Tornado: return 40f;
                case AbilityType.Launch: return 30f;
                case AbilityType.Impulse: return 30f;
                case AbilityType.Lasso: return 25f;
                case AbilityType.BalloonMines: return 3f;     // between two balloons (see Balloons.cs for refills)
                case AbilityType.Leap: return 30f;
                case AbilityType.TumbleBash: return 30f;
                case AbilityType.Reveal: return 120f;
                case AbilityType.Throw: return 5f;
                case AbilityType.Shockwave: return 15f;
                default: return 5f;
            }
        }

        public static float Duration(AbilityType a)
        {
            switch (a)
            {
                case AbilityType.Laser: return Plugin.LaserDuration.Value;
                case AbilityType.Sprint: return 5f;
                case AbilityType.FlyingCharge: return 6f;
                case AbilityType.Puke: return 2.5f;
                case AbilityType.Levitate: return 1.6f;  // time in the air before the slam
                case AbilityType.Slam: return 0.6f;      // wind-up
                case AbilityType.Pull: return 3f;
                case AbilityType.FlyingGrab: return 8f;
                case AbilityType.Tornado: return 7f;
                case AbilityType.Lasso: return 5f;       // reeling time
                case AbilityType.TumbleBash: return 5f;
                case AbilityType.Impulse: return 1.2f;   // suck-in time before the blast
                case AbilityType.ZeroGGrab: return 8f;
                case AbilityType.Leap: return 1.2f;
                case AbilityType.Reveal: return 2f;
                case AbilityType.Shockwave: return 2.5f; // stun time
                default: return 0f;
            }
        }

        // ---- damage values (players have 100 HP) ----
        public const float SwarmLife = 15f;
        public const int ShotDamage = 60, ThrowDamage = 40, LeapDamage = 40;
        public const int LaserDamage = 50;          // per hit (every 0.5 s while in the beam)
        public const int SprintDamage = 20;    // per tick
        public const int FlyingChargeDamage = 10;   // per tick
        public const float DamageTick = 0.5f;
        public const float ChargeRadius = 2.2f;
        public const float RadarRange = 30f;
        public const int BombDamage = 50, CloudDamage = 10, PukeDamage = 10, LevitateDamage = 30, SlamDamage = 50;
        public const float BombRadius = 4f, CloudRadius = 3f, CloudTime = 5f;
        public const float PukeRange = 7f, LevitateRange = 10f, SlamRadius = 5f, PullRange = 12f;

        /// <summary>
        /// Abilities Gambit can roll: exactly the specials other monsters of the game have right now (built from the
        /// monster list, so changes to any monster carry over automatically). Item Throw needs two presses – left out.
        /// </summary>
        public static AbilityType[] GambleTable
        {
            get
            {
                if (_gambleTable != null) return _gambleTable;
                var set = new HashSet<AbilityType>();
                foreach (var e in MonsterCatalog.Entries) set.Add(For(e));
                if (set.Count <= 1) foreach (var a in ByMonster.Values) set.Add(a); // catalog not loaded yet
                set.Remove(AbilityType.None); set.Remove(AbilityType.Gamble); set.Remove(AbilityType.ItemThrow);
                var arr = set.ToArray();
                if (MonsterCatalog.Entries.Count > 0)
                {
                    _gambleTable = arr;
                    Plugin.Log.LogInfo("[Gambit] pool: " + string.Join(", ", arr.Select(x => x.ToString()).ToArray()));
                }
                return arr;
            }
        }
        private static AbilityType[] _gambleTable;

        public static bool IsCharge(AbilityType a) => a == AbilityType.Sprint || a == AbilityType.FlyingCharge;
        public const int DashDamage = 50;
        public const float DashWindup = 0.5f, DashSpeed = 24f, DashHitRadius = 1.8f;
        public static float DashTime(AbilityType a) => a == AbilityType.Charge ? 0.6f : 0.35f; // Charge ~14 m, Lunge ~8 m
        public static bool IsDash(AbilityType a) => a == AbilityType.Charge || a == AbilityType.Lunge;

        public const float TornadoSpeed = 2.2f, TornadoCatchRange = 5f, TornadoPullRange = 6f, TornadoFlingSpeed = 18f, TornadoTrapRange = 2.5f;
        public const int TornadoMaxItems = 10;
        public const float LaunchRange = 6f, LaunchSpeed = 22f;
        public const int LaunchDamage = 25;
        public const float ImpulseRange = 9f, ImpulseBlastSpeed = 15f;
        public const int ImpulseDamage = 40;
        public const int BalloonMax = 5, BalloonDamage = 40;
        public const float BalloonRecharge = 40f, BalloonReplace = 3f;
        public const float BashSpeed = 13f, BashSteer = 160f, BashTurnDrag = 0.006f, BashTurnMinSpeed = 0.45f, BashBounce = 0.2f, BashBounceGap = 0.2f, BashWallSlow = 0.6f, BashHitRadius = 1.6f, BashKnockback = 10f;
        public const int BashDamage = 15;
        public const float BashJump = 6.5f;
        public const float TranqTime = 5f;
        public const float BalloonHeight = 1.6f, BalloonArmTime = 1f, BalloonTriggerRange = 1.8f, BalloonRadius = 2.5f;
        public const float LassoRange = 18f, LassoSpeed = 35f, LassoHitRadius = 1f, LassoPullSpeed = 2.5f, LassoStopDistance = 2f, LassoMonsterSpeed = 0.3f;

        public const int GasClouds = 5;
        public const float GasTime = 10f, GasRadius = 1.8f, GasSpread = 4f;

        public static bool IsGrab(AbilityType a) => a == AbilityType.FlyingGrab || a == AbilityType.ZeroGGrab;
        public static float GrabRadius(AbilityType a) => a == AbilityType.ZeroGGrab ? 6f : 4f;

        /// <summary>Monsters that can always fly (jump = up, crouch = down).</summary>
        public static bool FreeFlight(string monster)
        {
            var n = (monster ?? "").ToLowerInvariant();
            return n == "oogly" || n == "spewer";
        }
        public static int ChargeDamage(AbilityType a) => a == AbilityType.FlyingCharge ? FlyingChargeDamage : SprintDamage;
        public static float ChargeSpeed(AbilityType a) => 1.5f;

        public static string Name(AbilityType a) => L.AbilityName(a);
        public static string Description(AbilityType a) => L.AbilityDescription(a);

        /// <summary>Rich-text colour per ability (menus / HUD).</summary>
        public static string Color(AbilityType a)
        {
            switch (a)
            {
                case AbilityType.Laser: return "#ff5a3c";
                case AbilityType.Shot: return "#ffd34d";
                case AbilityType.Sprint: return "#5ad1ff";
                case AbilityType.Leap: return "#9dff5a";
                case AbilityType.Reveal: return "#d68cff";
                case AbilityType.Throw: return "#ffb347";
                case AbilityType.Shockwave: return "#6f8cff";
                case AbilityType.FlyingCharge: return "#ff6fd0";
                case AbilityType.Bomb: return "#7dff3a";
                case AbilityType.Puke: return "#b5c93a";
                case AbilityType.Levitate: return "#c9a0ff";
                case AbilityType.Slam: return "#d08a4a";
                case AbilityType.Pull: return "#ff5f8f";
                case AbilityType.Gamble: return "#ffe14d";
                case AbilityType.FlyingGrab: return "#7dff5a";
                case AbilityType.ZeroGGrab: return "#9a6bff";
                case AbilityType.NoxiousGas: return "#e070c0";
                case AbilityType.Swarm: return "#5f6bff";
                case AbilityType.Charge: return "#9dff5a";
                case AbilityType.Lunge: return "#ffee44";
                case AbilityType.ItemThrow: return "#e0a030";
                case AbilityType.Tornado: return "#a8d8ff";
                case AbilityType.Launch: return "#ff8a3d";
                case AbilityType.Impulse: return "#c07a40";
                case AbilityType.Lasso: return "#ff7ac8";
                case AbilityType.BalloonMines: return "#ff5577";
                case AbilityType.TumbleBash: return "#c0504d";
                default: return "#a89a9c";
            }
        }

        public static UnityEngine.Color UnityColor(AbilityType a)
        {
            UnityEngine.ColorUtility.TryParseHtmlString(Color(a), out var c);
            return c;
        }
    }
}
