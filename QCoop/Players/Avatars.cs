using System.Collections.Generic;
using System.IO;
using QuadrillionCarrots;
using UnityEngine;

namespace QCoop.Players
{
    // Sends our player's pose ~20 times a second and draws everyone else as a simple coloured figure with a name tag.
    internal sealed class Avatars
    {
        private const float SendInterval = 1f / 40f;  // 40 updates a second (LAN)
        private const float InterpDelay = 0.075f;     // render remote players this far in the past, between two samples

        private struct Sample
        {
            public float Time;
            public Vector3 Position;
            public float Yaw, Pitch;
            public byte Flags;
        }

        private sealed class Remote
        {
            public string Name;
            public readonly List<Sample> Samples = new List<Sample>();
            public GameObject Root, Head;
            public Animator Animator;
            public float LabelHeight = 2.15f;
            public Vector3 LastPos;
            public float Speed;
            public float ClockOffset;
            public bool HasClock;
            public Vector3 Position;
            public bool HasPose;
            public byte Flags;
        }

        private static readonly Color[] Palette =
        {
            new Color(0.95f, 0.45f, 0.10f), new Color(0.20f, 0.60f, 0.95f), new Color(0.55f, 0.85f, 0.25f),
            new Color(0.85f, 0.30f, 0.75f), new Color(0.95f, 0.85f, 0.20f), new Color(0.30f, 0.85f, 0.80f),
        };

        private readonly Dictionary<byte, Remote> _remotes = new Dictionary<byte, Remote>();
        private float _nextSend;
        private GUIStyle _labelStyle;

        public IEnumerable<(byte id, string name, Vector3 pos, bool hasPose)> List()
        {
            foreach (var (id, r) in _remotes) yield return (id, r.Name, r.Position, r.HasPose);
        }

        public void OnJoined(byte id, string name)
        {
            if (!_remotes.TryGetValue(id, out var r)) _remotes[id] = r = new Remote();
            r.Name = name;
        }

        public void OnLeft(byte id)
        {
            if (!_remotes.TryGetValue(id, out var r)) return;
            if (r.Root != null) Object.Destroy(r.Root);
            _remotes.Remove(id);
        }

        public void Clear()
        {
            foreach (var id in new List<byte>(_remotes.Keys)) OnLeft(id);
        }

        public static PlayerCharacter LocalPlayer()
        {
            var world = Game.World;
            if (world == null || !world.IsLoaded) return null;
            var p = world.Player;
            return p == null ? null : p;
        }

        // ---- sending ----

        private float _builtScale = -1f;
        private string _builtStyle;

        public void Tick(Net.Session session)
        {
            // Size or style changed in the config: rebuild the figures.
            if (_builtScale != Plugin.AvatarScale.Value || _builtStyle != Plugin.AvatarStyle.Value)
            {
                if (_builtScale >= 0f)
                    foreach (var r in _remotes.Values)
                        if (r.Root != null) { Object.Destroy(r.Root); r.Root = null; r.Head = null; r.Animator = null; }
                _builtScale = Plugin.AvatarScale.Value;
                _builtStyle = Plugin.AvatarStyle.Value;
            }
            if (Time.unscaledTime >= _nextSend)
            {
                _nextSend = Time.unscaledTime + SendInterval;
                var player = LocalPlayer();
                if (player != null)
                {
                    var t = player.transform;
                    var pos = t.position;
                    // Looking around turns the camera, not the character's transform: face where the camera faces.
                    var cam = Game.Camera;
                    float yaw = cam != null ? cam.transform.eulerAngles.y : t.eulerAngles.y, pitch = player.LookPitch;
                    byte flags = (byte)((player.IsSprinting() ? 1 : 0) | (player.IsCrouched() ? 2 : 0));
                    session.SendState(w =>
                    {
                        w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
                        w.Write(yaw); w.Write(pitch); w.Write(flags);
                        w.Write(Time.unscaledTime);     // sender clock: lets the receiver space samples evenly
                    });
                }
            }
            foreach (var r in _remotes.Values) Animate(r);
        }

        public void OnState(byte id, BinaryReader r)
        {
            var s = new Sample
            {
                Time = Time.unscaledTime,
                Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Yaw = r.ReadSingle(),
                Pitch = r.ReadSingle(),
                Flags = r.ReadByte(),
            };
            if (!_remotes.TryGetValue(id, out var remote)) _remotes[id] = remote = new Remote { Name = "Player " + id };
            // TCP can deliver updates in bursts; placing samples by the sender's clock (mapped onto ours) instead of
            // by arrival keeps the motion even. Older versions don't send the clock: fall back to arrival time.
            if (r.BaseStream.Length - r.BaseStream.Position >= 4)
            {
                float sent = r.ReadSingle();
                float offset = Time.unscaledTime - sent;
                // The smallest offset seen is the least delayed packet; let it creep up slowly in case clocks drift.
                remote.ClockOffset = remote.HasClock ? Mathf.Min(offset, remote.ClockOffset + 0.0005f) : offset;
                remote.HasClock = true;
                s.Time = sent + remote.ClockOffset;
                if (remote.Samples.Count > 0 && s.Time <= remote.Samples[remote.Samples.Count - 1].Time) return;   // late duplicate
            }
            remote.Samples.Add(s);
            if (remote.Samples.Count > 40) remote.Samples.RemoveAt(0);
        }

        // ---- drawing ----

        private void Animate(Remote r)
        {
            if (r.Samples.Count == 0) return;
            float renderTime = Time.unscaledTime - InterpDelay;
            Sample a = r.Samples[0], b = a;
            for (int i = r.Samples.Count - 1; i >= 0; i--)
            {
                if (r.Samples[i].Time <= renderTime)
                {
                    a = r.Samples[i];
                    b = i + 1 < r.Samples.Count ? r.Samples[i + 1] : a;
                    break;
                }
            }
            float k = b.Time > a.Time ? Mathf.Clamp01((renderTime - a.Time) / (b.Time - a.Time)) : 1f;
            var pos = Vector3.Lerp(a.Position, b.Position, k);
            float yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, k), pitch = Mathf.Lerp(a.Pitch, b.Pitch, k);
            // Teleports: don't glide across the map.
            if ((b.Position - a.Position).sqrMagnitude > 20f * 20f) pos = b.Position;

            if (r.Root == null) Build(r);
            r.Position = pos;
            r.HasPose = true;
            r.Flags = b.Flags;
            r.Root.transform.position = pos;
            r.Root.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
            if (r.Animator != null)
            {
                // Ground speed, smoothed, drives the creature's run cycle.
                var d = pos - r.LastPos;
                d.y = 0f;
                float dt = Mathf.Max(Time.unscaledDeltaTime, 0.001f);
                r.Speed = Mathf.Lerp(r.Speed, Mathf.Min(d.magnitude / dt, 20f), 1f - Mathf.Exp(-dt * 8f));
                r.Animator.SetFloat(SpeedParam, r.Speed * SpeedScale);
            }
            else if (r.Head != null)
            {
                r.Head.transform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
                float height = (b.Flags & 2) != 0 ? 0.7f : 1f;
                r.Root.transform.localScale = new Vector3(1f, height, 1f);
            }
            r.LastPos = pos;
        }

        private static int SpeedParam => QuadrillionCarrots.AI.MandragoraAnimId.SPEED;
        private const float SpeedScale = 1f;        // the creature's Run state plays at 0.2 x SPEED (m/s)

        private static int _colorIndex;

        private void Build(Remote r)
        {
            var color = Palette[_colorIndex++ % Palette.Length];
            r.Root = new GameObject("QCoop Player " + r.Name);
            Object.DontDestroyOnLoad(r.Root);

            var style = Plugin.AvatarStyle.Value;
            if (style != "Simple")
            {
                try { if (BuildModel(r, style)) return; }
                catch (System.Exception e) { Plugin.Log.LogWarning($"{style} avatar failed, using the simple one: {e.Message}"); }
            }

            var body = Part(PrimitiveType.Capsule, r.Root.transform, new Vector3(0f, 0.85f, 0f), new Vector3(0.6f, 0.85f, 0.6f), color);
            body.name = "Body";
            r.Head = new GameObject("Head");
            r.Head.transform.SetParent(r.Root.transform, false);
            r.Head.transform.localPosition = new Vector3(0f, 1.6f, 0f);
            Part(PrimitiveType.Sphere, r.Head.transform, Vector3.zero, Vector3.one * 0.45f, color);
            // Visor, so you can see where they look.
            Part(PrimitiveType.Cube, r.Head.transform, new Vector3(0f, 0.02f, 0.2f), new Vector3(0.34f, 0.12f, 0.12f), Color.black);
        }

        private const float ModelHeight = 1.8f;      // for the name tag

        // A copy of one of the game's own characters (a mandragora - the walking carrot - or a robot) with everything
        // but its looks and animator removed. Instantiated under an inactive holder so none of its scripts wake up.
        private static bool BuildModel(Remote r, string style)
        {
            var config = QuadrillionCarrots.Game.Config;
            Component prefab = style == "Robot" ? config?.RobotPrefab : config?.MandragoraPrefab;
            if (prefab == null) return false;

            var holder = new GameObject("QCoop avatar staging");
            holder.SetActive(false);
            var model = Object.Instantiate(prefab.gameObject, holder.transform);
            foreach (var c in model.GetComponentsInChildren<MonoBehaviour>(true)) Object.DestroyImmediate(c);
            foreach (var c in model.GetComponentsInChildren<UnityEngine.AI.NavMeshAgent>(true)) Object.DestroyImmediate(c);
            foreach (var c in model.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(c);
            foreach (var c in model.GetComponentsInChildren<Rigidbody>(true)) Object.DestroyImmediate(c);
            foreach (var c in model.GetComponentsInChildren<AudioSource>(true)) Object.DestroyImmediate(c);
            // The prefab carries its world effects (pickup glow, wind trails): not part of the character.
            foreach (var ps in model.GetComponentsInChildren<ParticleSystem>(true))
                if (ps != null) Object.DestroyImmediate(ps.gameObject);
            model.name = "Model";
            model.transform.SetParent(r.Root.transform, false);
            // Pivot is at the feet. Players are drawn bigger than the real creature (AvatarScale), so nobody mistakes a
            // friend for a mandragora to catch.
            model.transform.localScale *= Mathf.Clamp(Plugin.AvatarScale.Value, 0.5f, 5f);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = Quaternion.identity;
            Object.Destroy(holder);
            model.SetActive(true);

            r.Animator = style == "Carrot" ? model.GetComponentInChildren<Animator>() : null;
            if (r.Animator != null)
            {
                // The controller starts in Sleep (buried); the game's own script wakes it. Go straight to running.
                r.Animator.enabled = true;
                r.Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                r.Animator.SetBool(QuadrillionCarrots.AI.MandragoraAnimId.SLEEP, false);
                r.Animator.SetBool(QuadrillionCarrots.AI.MandragoraAnimId.IS_DEAD, false);
                r.Animator.Play("Run", 0, 0f);
            }
            int renderers = model.GetComponentsInChildren<Renderer>(true).Length;
            r.LabelHeight = ModelHeight * Mathf.Clamp(Plugin.AvatarScale.Value, 0.5f, 5f) + 0.35f;
            Plugin.Log.LogInfo($"Avatar for {r.Name}: {style} ({renderers} renderers, animator {(r.Animator != null ? "on" : "none")})");
            return true;
        }

        private static GameObject Part(PrimitiveType type, Transform parent, Vector3 localPos, Vector3 scale, Color color)
        {
            var go = GameObject.CreatePrimitive(type);
            var col = go.GetComponent<Collider>();
            if (col != null) Object.Destroy(col);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            var mr = go.GetComponent<Renderer>();
            if (mr != null)
            {
                var m = new Material(BaseMaterial());
                m.color = color;
                if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
                mr.material = m;
            }
            return go;
        }

        // CreatePrimitive's default material uses the built-in Standard shader, which this URP build doesn't ship
        // (renders magenta). Use a URP shader if one is in the build, else copy a material the game itself renders with.
        private static Material _base;

        internal static Material BaseMaterial()
        {
            if (_base != null) return _base;
            foreach (var name in new[] { "Universal Render Pipeline/Lit", "Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit" })
            {
                var sh = Shader.Find(name);
                if (sh != null) { _base = new Material(sh); Plugin.Log.LogInfo($"Avatar shader: {name}"); return _base; }
            }
            foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                var m = r.sharedMaterial;
                if (m == null || m.shader == null || !m.shader.name.StartsWith("Universal Render Pipeline")) continue;
                _base = new Material(m);
                if (_base.HasProperty("_BaseMap")) _base.SetTexture("_BaseMap", null);
                _base.mainTexture = null;
                Plugin.Log.LogInfo($"Avatar shader (borrowed): {m.shader.name}");
                return _base;
            }
            Plugin.Log.LogWarning("No URP shader found for avatars");
            return _base = new Material(Shader.Find("Hidden/InternalErrorShader"));
        }

        public void OnGUI()
        {
            var cam = Game.Camera;
            if (cam == null) return;
            _labelStyle ??= new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 16, fontStyle = FontStyle.Bold };
            float k = UI.Lobby.Scale;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(k, k, 1f));
            foreach (var r in _remotes.Values)
            {
                if (!r.HasPose) continue;
                var world = r.Position + Vector3.up * r.LabelHeight;
                var sp = cam.WorldToScreenPoint(world);
                if (sp.z <= 0f) continue;
                float dist = sp.z;
                var text = dist > 30f ? $"{r.Name} ({dist:0} m)" : r.Name;
                var rect = new Rect(sp.x / k - 100f, (Screen.height - sp.y) / k - 12f, 200f, 24f);
                var shadow = new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height);
                GUI.color = Color.black; GUI.Label(shadow, text, _labelStyle);
                GUI.color = Color.white; GUI.Label(rect, text, _labelStyle);
            }
            GUI.matrix = Matrix4x4.identity;
        }
    }
}
