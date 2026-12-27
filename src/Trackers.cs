using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;

namespace HideAndSeekMonster
{
    /// <summary>
    /// How To Play: the two trackers get a new job during a round.
    ///  - Valuable Tracker = trap scanner: shows all harmful valuables through walls (infinite range).
    ///  - Extraction Tracker = hunter radar: shows the hunter through walls (limited range).
    /// Both drain their battery faster. Only the player holding the switched-on tracker sees the white shapes.
    /// </summary>
    public partial class HideAndSeekManager
    {
        internal const float HunterRadarRange = 25f, TrackerDrain = 3f;

        private sealed class Tracked
        {
            public string Name;
            public System.Func<Vector3> Pos;
            public List<Renderer> Parts;
        }

        private readonly List<Tracked> _tracked = new List<Tracked>();
        private ItemTracker _tracker;       // the switched-on tracker the local player holds
        private float _trackerScanAt;
        private Material _shapeMat;
        private readonly Dictionary<int, Mesh> _baked = new Dictionary<int, Mesh>();
        private readonly Dictionary<int, bool> _harmful = new Dictionary<int, bool>();

        /// <summary>Can this valuable hurt someone (blades, fire, explosion …)?</summary>
        internal static bool IsHarmful(ValuableObject v)
        {
            var mgr = Instance;
            if (v == null || mgr == null) return false;
            int id = v.GetInstanceID();
            if (!mgr._harmful.TryGetValue(id, out bool h))
                mgr._harmful[id] = h = v.GetComponentInChildren<HurtCollider>(true) != null || v.GetComponentInChildren<ParticleScriptExplosion>(true) != null;
            return h;
        }

        private static ItemTracker HeldTracker()
        {
            var held = PhysGrabber.instance != null ? PhysGrabber.instance.grabbedPhysGrabObject : null;
            var t = held != null ? held.GetComponent<ItemTracker>() : null;
            if (t == null) return null;
            var toggle = t.GetComponent<ItemToggle>();
            var battery = t.GetComponent<ItemBattery>();
            return toggle != null && toggle.toggleState && (battery == null || battery.batteryLife > 0f) ? t : null;
        }

        private void TrackerTick()
        {
            _tracker = RoundActive ? HeldTracker() : null;
            if (_tracker == null)
            {
                if (_tracked.Count > 0) _tracked.Clear();
                _trackerScanAt = 0f;
                return;
            }
            if (Time.time < _trackerScanAt) return;
            _trackerScanAt = Time.time + 0.5f;
            _tracked.Clear();
            if (_tracker.trackerType == ItemTracker.TrackerType.Valuable)
            {
                foreach (var v in Object.FindObjectsOfType<ValuableObject>())
                {
                    if (!IsHarmful(v)) continue;
                    var o = v;
                    _tracked.Add(new Tracked
                    {
                        Name = o.name.Replace("(Clone)", "").Replace("Valuable ", "").Trim(),
                        Pos = () => o != null && o.physGrabObject != null ? o.physGrabObject.midPoint : o != null ? o.transform.position : Vector3.zero,
                        Parts = Shapes(o.transform),
                    });
                }
                return;
            }
            var hunter = Seeker;
            if (hunter == null || GameRefs.IsLocal(hunter) || !IsAlive(hunter)) return;
            if (Vector3.Distance(PlayerPos(hunter), GameRefs.MainCamera != null ? GameRefs.MainCamera.transform.position : Vector3.zero) > HunterRadarRange) return;
            var root = _monster != null ? _monster.transform : hunter.playerAvatarVisuals != null ? hunter.playerAvatarVisuals.transform : hunter.transform;
            _tracked.Add(new Tracked { Name = L.Hunter, Pos = () => PlayerPos(hunter) + Vector3.up, Parts = Shapes(root) });
        }

        private static List<Renderer> Shapes(Transform root) =>
            root.GetComponentsInChildren<Renderer>(false).Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) && r.enabled && !r.forceRenderingOff
                && r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly && r.GetComponent<TMPro.TMP_Text>() == null).ToList();

        /// <summary>White shapes over everything, drawn by the game's own camera (same pixel look as the drawing).</summary>
        private void DrawTrackedShapes()
        {
            if (_tracker == null || _tracked.Count == 0) return;
            if (_shapeMat == null)
            {
                var shader = Shader.Find("Hidden/Internal-Colored");
                if (shader == null) return; // the markers are still there
                _shapeMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave, renderQueue = 5000 };
                _shapeMat.SetColor("_Color", Color.white);
                _shapeMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                _shapeMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                _shapeMat.SetInt("_ZWrite", 0);
                _shapeMat.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
                _shapeMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            }
            var cam = GameRefs.MainCamera;
            foreach (var t in _tracked)
                foreach (var r in t.Parts)
                {
                    if (r == null) continue;
                    Mesh mesh; Matrix4x4 at = r.localToWorldMatrix;
                    if (r is SkinnedMeshRenderer skin)
                    {
                        int id = r.GetInstanceID();
                        if (!_baked.TryGetValue(id, out mesh) || mesh == null) _baked[id] = mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                        skin.BakeMesh(mesh, true);
                    }
                    else
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        mesh = mf != null ? mf.sharedMesh : null;
                    }
                    if (mesh == null) continue;
                    for (int s = 0; s < mesh.subMeshCount; s++)
                        Graphics.DrawMesh(mesh, at, _shapeMat, r.gameObject.layer, cam, s, null, false, false);
                }
        }

        private void ClearTrackers()
        {
            _tracked.Clear();
            _harmful.Clear();
            foreach (var m in _baked.Values) if (m != null) Destroy(m);
            _baked.Clear();
        }

        private void DrawTrackedMarkers(float u)
        {
            if (_tracker == null || _tracked.Count == 0) return;
            var cam = GameRefs.MainCamera;
            if (cam == null) return;
            Vector3 saved = cam.transform.position;
            if (ThirdPersonCamera.Working) cam.transform.position += ThirdPersonCamera.LastOffset;
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperCenter, fontStyle = FontStyle.Bold, fontSize = Mathf.RoundToInt(13 * u) };
            foreach (var t in _tracked)
            {
                Vector3 pos = t.Pos();
                if (pos == Vector3.zero || !UiUtil.WorldToGui(cam, pos, out var gp)) continue;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(gp.x - 3 * u, gp.y - 3 * u, 6 * u, 6 * u), _white);
                GUI.Label(new Rect(gp.x - 120 * u, gp.y + 5 * u, 240 * u, 40 * u), $"{t.Name}  {Vector3.Distance(saved, pos):0}m", style);
            }
            cam.transform.position = saved;
        }
    }

    /// <summary>Host: the trackers' needle and display point to the nearest harmful valuable / the hunter.</summary>
    [HarmonyPatch(typeof(ItemTracker), "ValuableTarget")]
    internal static class TrapScannerPatch
    {
        private static bool Prefix(ItemTracker __instance)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr == null || !mgr.RoundActive || __instance.trackerType != ItemTracker.TrackerType.Valuable) return true;
            Vector3 from = __instance.transform.position;
            var v = Object.FindObjectsOfType<ValuableObject>().Where(x => HideAndSeekManager.IsHarmful(x) && x.physGrabObject != null && !x.physGrabObject.grabbed)
                .OrderBy(x => (x.transform.position - from).sqrMagnitude).FirstOrDefault();
            TrackerTarget.Set(__instance, v != null ? v.physGrabObject.photonView : null, v != null ? v.physGrabObject : null);
            return false;
        }
    }

    [HarmonyPatch(typeof(ItemTracker), "ExtractionTarget")]
    internal static class HunterRadarPatch
    {
        private static bool Prefix(ItemTracker __instance)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr == null || !mgr.RoundActive || __instance.trackerType != ItemTracker.TrackerType.Extraction) return true;
            var hunter = mgr.Seeker;
            bool near = hunter != null && Vector3.Distance(HideAndSeekManager.PlayerPosition(hunter), __instance.transform.position) <= HideAndSeekManager.HunterRadarRange;
            TrackerTarget.Set(__instance, near ? hunter.photonView : null, null);
            return false;
        }
    }

    internal static class TrackerTarget
    {
        public static void Set(ItemTracker t, PhotonView target, PhysGrabObject obj)
        {
            if (target == null)
            {
                if (Compat.Get<Transform>(t, "currentTarget") != null) Compat.Call(t, "CurrentTargetUpdate", false); // "NOT FOUND" on every PC
                Compat.Set(t, "hasTarget", false);
                return;
            }
            HarmonyLib.AccessTools.Field(typeof(ItemTracker), "currentTarget").SetValue(t, target.transform);
            HarmonyLib.AccessTools.Field(typeof(ItemTracker), "currentTargetPhysGrabObject").SetValue(t, obj);
            HarmonyLib.AccessTools.Field(typeof(ItemTracker), "currentTargetValuable").SetValue(t, null);
            HarmonyLib.AccessTools.Field(typeof(ItemTracker), "currentTargetValuableCustom").SetValue(t, null);
            HarmonyLib.AccessTools.Field(typeof(ItemTracker), "hasTarget").SetValue(t, true);
            Compat.Call(t, "SetTarget", target.ViewID);
        }
    }

    /// <summary>Rules: the trackers drain their battery faster during a round.</summary>
    [HarmonyPatch(typeof(ItemBattery), "DrainContinuous")]
    internal static class TrackerDrainPatch
    {
        private static void Prefix(ItemBattery __instance, ref float __0)
        {
            var mgr = HideAndSeekManager.Instance;
            if (mgr != null && mgr.RoundActive && __instance.GetComponent<ItemTracker>() != null) __0 *= HideAndSeekManager.TrackerDrain;
        }
    }
}
