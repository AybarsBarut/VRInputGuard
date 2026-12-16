// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Fahri Aybars Barut

// VRInputGuard.cs — Stick drift + trigger/button double-press protection (Unity Input System 1.7+)
// Usage:
//  1) Add this file to your project. The processors register themselves automatically.
//  2) In your .inputactions asset:
//       Thumbstick bindings    -> Processors: "Stick Drift"     (stickDrift)
//       Trigger/Grip bindings  -> Processors: "Trigger Guard"   (triggerGuard)
//  3) From your settings menu, change VRInputGuard.Mode / ZeroWhenUntouched / ManualStickDeadzone,
//     then call VRInputGuard.SaveSettings().
//  4) Calibration: add a VRInputCalibrator component to the scene and call StartCalibration() from your UI.
//  5) For double presses on digital buttons (A/B/X/Y), use DebouncedButton in your gameplay code.

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.Scripting;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Archura.VRInput
{
    public enum GuardMode { Off, Auto, Manual }
    public enum CalibrationStep { Rest, FullPress, Done }

    // ------------------------------------------------------------------ STATE
    public class StickState
    {
        public string key;
        public InputControl control;
        public ButtonControl touch;           // capacitive touch sensor, if the controller has one
        public Vector2 offset;                // learned or calibrated center offset
        public float noise = 0.02f;           // noise amplitude while at rest
        public float calibratedDeadzone = -1; // value from the calibrator (-1 = none)
        public Vector2 lastRaw, lastOut;
        public float jitter, stableTime;
        public double lastTime = -1;
        public bool DriftSuspected => offset.magnitude > 0.06f || noise > 0.05f;
    }

    public class TriggerState
    {
        public string key;
        public InputControl control;
        public ButtonControl touch;
        public float restFloor;               // highest value read while released
        public float fullValue = 1f;          // value read when fully pressed
        public bool pressed;
        public float penalty;                 // threshold increase applied after chatter
        public readonly Queue<double> toggles = new Queue<double>();
        public float lastRaw, lastOut;
        public double lastProcess;
        public bool FaultSuspected => penalty > 0f;

        public float Normalize(float v)
        {
            float rf = Mathf.Clamp(restFloor, 0f, 0.6f);
            float full = Mathf.Max(rf + 0.3f, fullValue);
            return Mathf.Clamp01((v - rf) / (full - rf));
        }
    }

    [Serializable] class SavedStick { public string key; public Vector2 offset; public float deadzone; }
    [Serializable] class SavedTrigger { public string key; public float rest; public float full; }
    [Serializable] class SavedAll
    {
        public GuardMode mode = GuardMode.Auto;
        public bool zeroWhenUntouched = true;
        public float manualDeadzone = 0.15f;
        public List<SavedStick> sticks = new List<SavedStick>();
        public List<SavedTrigger> triggers = new List<SavedTrigger>();
    }

    // ------------------------------------------------------------------ CORE
    public static class VRInputGuard
    {
        public static GuardMode Mode = GuardMode.Auto;
        public static bool ZeroWhenUntouched = true;   // output 0 while a touch sensor reports no finger
        public static float ManualStickDeadzone = 0.15f;

        internal static readonly Dictionary<InputControl, StickState> Sticks = new Dictionary<InputControl, StickState>();
        internal static readonly Dictionary<InputControl, TriggerState> Triggers = new Dictionary<InputControl, TriggerState>();
        static readonly List<InputControl> removeBuffer = new List<InputControl>();
        static SavedAll saved = new SavedAll();
        const string PrefsKey = "Archura.VRInputGuard";

        public static IEnumerable<StickState> StickStates => Sticks.Values;
        public static IEnumerable<TriggerState> TriggerStates => Triggers.Values;
        public static event Action<TriggerState> OnTriggerFaultDetected;

        // Statics survive between Play Mode sessions when Domain Reload is disabled.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration), Preserve]
        static void ResetStaticState()
        {
            Sticks.Clear(); Triggers.Clear(); removeBuffer.Clear();
            saved = new SavedAll();
            Mode = GuardMode.Auto; ZeroWhenUntouched = true; ManualStickDeadzone = 0.15f;
            OnTriggerFaultDetected = null;
        }

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad), Preserve]
        static void Register()
        {
            InputSystem.RegisterProcessor<StickDriftProcessor>("stickDrift");
            InputSystem.RegisterProcessor<TriggerGuardProcessor>("triggerGuard");
            InputSystem.onDeviceChange -= OnDeviceChange;
            InputSystem.onDeviceChange += OnDeviceChange;
            if (Application.isPlaying) LoadSettings();
        }

        static void OnDeviceChange(InputDevice d, InputDeviceChange c)
        {
            // UsageChanged: the hand can be assigned after creation, so the entries need a new key.
            if (c != InputDeviceChange.Removed && c != InputDeviceChange.Disconnected
                && c != InputDeviceChange.UsageChanged) return;
            RemoveWhere(Sticks, d); RemoveWhere(Triggers, d);
        }

        static void RemoveWhere<T>(Dictionary<InputControl, T> dict, InputDevice d)
        {
            removeBuffer.Clear();
            foreach (var k in dict.Keys) if (k.device == d) removeBuffer.Add(k);
            foreach (var k in removeBuffer) dict.Remove(k);
            removeBuffer.Clear();
        }

        // Left/right hands are told apart by usages, so the same model gets the same key in later sessions.
        internal static string KeyFor(InputControl c)
            => c == null || c.device == null ? string.Empty
                : $"{c.device.layout}|{string.Join(",", c.device.usages)}|{c.name}";

        static ButtonControl FindTouch(InputControl c, params string[] names)
        {
            if (c == null || c.device == null) return null;
            foreach (var n in names)
                if (c.device.TryGetChildControl(n) is ButtonControl t) return t;
            return null;
        }

        static bool NameContains(InputControl c, string part)
            => c.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        internal static StickState GetStick(InputControl c)
        {
            if (Sticks.TryGetValue(c, out var s)) return s;
            s = new StickState { control = c, key = KeyFor(c),
                touch = FindTouch(c, "thumbstickTouched", "thumbstickTouch", "joystickTouched") };
            ApplySaved(s);
            Sticks[c] = s;
            return s;
        }

        internal static TriggerState GetTrigger(InputControl c)
        {
            if (Triggers.TryGetValue(c, out var s)) return s;
            s = new TriggerState { control = c, key = KeyFor(c) };
            if (NameContains(c, "trigger")) s.touch = FindTouch(c, "triggerTouched", "triggerTouch");
            else if (NameContains(c, "grip")) s.touch = FindTouch(c, "gripTouched", "gripTouch");
            ApplySaved(s);
            Triggers[c] = s;
            return s;
        }

        static void ApplySaved(StickState s)
        {
            var sv = saved.sticks.Find(x => x.key == s.key);
            if (sv != null) { s.offset = sv.offset; s.calibratedDeadzone = sv.deadzone; }
        }

        static void ApplySaved(TriggerState s)
        {
            var sv = saved.triggers.Find(x => x.key == s.key);
            if (sv != null) { s.restFloor = sv.rest; s.fullValue = sv.full; }
        }

        internal static void RaiseFault(TriggerState s) => OnTriggerFaultDetected?.Invoke(s);

        // Mathf.Clamp passes NaN through, so replace it explicitly.
        internal static float ClampFinite(float v, float min, float max, float fallback)
            => float.IsNaN(v) ? fallback : Mathf.Clamp(v, min, max);

        public static void ResetLearning()
        {
            foreach (var s in Sticks.Values) { s.offset = Vector2.zero; s.noise = 0.02f; s.calibratedDeadzone = -1; }
            foreach (var t in Triggers.Values) { t.restFloor = 0; t.fullValue = 1; t.penalty = 0; t.toggles.Clear(); }
            saved.sticks.Clear(); saved.triggers.Clear();
            SaveSettings();
        }

        public static void SaveSettings()
        {
            saved.mode = Mode; saved.zeroWhenUntouched = ZeroWhenUntouched; saved.manualDeadzone = ManualStickDeadzone;
            foreach (var s in Sticks.Values)
            {
                saved.sticks.RemoveAll(x => x.key == s.key);
                saved.sticks.Add(new SavedStick { key = s.key, offset = s.offset, deadzone = s.calibratedDeadzone });
            }
            foreach (var t in Triggers.Values)
            {
                saved.triggers.RemoveAll(x => x.key == t.key);
                saved.triggers.Add(new SavedTrigger { key = t.key, rest = t.restFloor, full = t.fullValue });
            }
            PlayerPrefs.SetString(PrefsKey, JsonUtility.ToJson(saved));
            PlayerPrefs.Save();
        }

        public static void LoadSettings()
        {
            var json = PlayerPrefs.GetString(PrefsKey, "");
            if (!string.IsNullOrEmpty(json))
            {
                try { saved = JsonUtility.FromJson<SavedAll>(json) ?? new SavedAll(); }
                catch (Exception e) { Debug.LogWarning($"[VRInputGuard] Ignoring unreadable settings: {e.Message}"); }
            }
            Sanitize(saved);
            Mode = saved.mode; ZeroWhenUntouched = saved.zeroWhenUntouched; ManualStickDeadzone = saved.manualDeadzone;
            foreach (var s in Sticks.Values) ApplySaved(s);
            foreach (var t in Triggers.Values) ApplySaved(t);
        }

        static void Sanitize(SavedAll data)
        {
            if (data.sticks == null) data.sticks = new List<SavedStick>();
            if (data.triggers == null) data.triggers = new List<SavedTrigger>();
            if (data.mode < GuardMode.Off || data.mode > GuardMode.Manual) data.mode = GuardMode.Auto;
            data.manualDeadzone = ClampFinite(data.manualDeadzone, 0f, 0.9f, 0.15f);
            foreach (var s in data.sticks)
            {
                s.offset.x = ClampFinite(s.offset.x, -1f, 1f, 0f);
                s.offset.y = ClampFinite(s.offset.y, -1f, 1f, 0f);
                s.deadzone = s.deadzone < 0f ? -1f : ClampFinite(s.deadzone, 0f, 0.9f, -1f);
            }
            foreach (var t in data.triggers)
            {
                t.rest = ClampFinite(t.rest, 0f, 0.6f, 0f);
                t.full = ClampFinite(t.full, 0.5f, 1f, 1f);
            }
        }
    }

    // ------------------------------------------------------------------ STICK
    [Serializable, Preserve]
    public class StickDriftProcessor : InputProcessor<Vector2>
    {
        public float minDeadzone = 0.08f;
        public float maxDeadzone = 0.35f;
        public float outerZone = 0.95f;      // output reaches 1 at this magnitude
        public float noiseMultiplier = 3f;
        public float learnTau = 2f;          // seconds; larger values learn more slowly
        public float maxLearnOffset = 0.5f;

        public override Vector2 Process(Vector2 value, InputControl control)
        {
            if (VRInputGuard.Mode == GuardMode.Off || control == null) return value;
            var s = VRInputGuard.GetStick(control);

            double now = Time.realtimeSinceStartupAsDouble;
            if (s.lastTime < 0) { s.lastTime = now; s.lastRaw = value; }
            float dt = Mathf.Min(0.25f, (float)(now - s.lastTime));

            // Repeated reads with no elapsed time must not dilute the jitter estimate.
            bool advance = dt > 1e-5f;
            if (advance)
            {
                s.lastTime = now;
                s.jitter = Mathf.Lerp(s.jitter, (value - s.lastRaw).magnitude, Mathf.Clamp01(dt * 10f));
                s.lastRaw = value;
            }

            bool hasTouch = s.touch != null;
            bool touched = hasTouch && s.touch.isPressed;

            // Rest detection: exact with a touch sensor, otherwise a steady and small value.
            bool atRest = hasTouch ? !touched : (s.jitter < 0.01f && value.magnitude < 0.3f);
            if (advance)
            {
                s.stableTime = atRest ? s.stableTime + dt : 0f;
                if (VRInputGuard.Mode == GuardMode.Auto && atRest && (hasTouch || s.stableTime > 1.5f)
                    && value.magnitude < maxLearnOffset)
                {
                    float tau = Mathf.Max(learnTau, 0.01f); // this argument order also rejects NaN
                    float a = 1f - Mathf.Exp(-dt / tau);
                    s.offset = Vector2.Lerp(s.offset, value, a);
                    s.noise = Mathf.Lerp(s.noise, (value - s.offset).magnitude, a);
                }
            }

            if (VRInputGuard.ZeroWhenUntouched && hasTouch && !touched)
                return s.lastOut = Vector2.zero;

            float minDz = Mathf.Clamp(minDeadzone, 0f, 0.9f);
            float maxDz = Mathf.Clamp(maxDeadzone, minDz, 0.95f);
            // Nested two-argument Max: the three-argument overload allocates on every call.
            float dz = VRInputGuard.Mode == GuardMode.Manual
                ? VRInputGuard.ClampFinite(VRInputGuard.ManualStickDeadzone, 0f, 0.9f, 0.15f)
                : Mathf.Clamp(Mathf.Max(minDz, Mathf.Max(s.calibratedDeadzone, s.noise * noiseMultiplier)), minDz, maxDz);

            Vector2 v = value - s.offset;
            float mag = v.magnitude;
            if (mag <= 0f || mag < dz) return s.lastOut = Vector2.zero;

            // Radial deadzone with rescaling: motion starts at 0 past the deadzone, so no precision is lost.
            float outer = Mathf.Max(dz + 0.05f, outerZone - s.offset.magnitude);
            return s.lastOut = v / mag * Mathf.Clamp01((mag - dz) / (outer - dz));
        }
    }

    // ------------------------------------------------------------------ TRIGGER
    // Hysteresis + chatter detection. Runs on reads and never waits on a timer, so it cannot get stuck.
    // Assumption: action press point <= outPressed and release threshold >= outReleased
    // (the Input System defaults of 0.5 / 0.375 are compatible).
    [Serializable, Preserve]
    public class TriggerGuardProcessor : InputProcessor<float>
    {
        public float pressPoint = 0.55f;
        public float releasePoint = 0.30f;
        public float outPressed = 0.8f;
        public float outReleased = 0.25f;
        public float chatterWindow = 1.0f;   // seconds
        public int chatterLimit = 8;         // this many state changes inside the window = faulty
        public float penaltyStep = 0.1f;
        public float penaltyDecayPerSec = 0.01f;

        public override float Process(float value, InputControl control)
        {
            if (VRInputGuard.Mode == GuardMode.Off || control == null) return value;
            var s = VRInputGuard.GetTrigger(control);
            double now = Time.realtimeSinceStartupAsDouble;
            double elapsed = s.lastProcess > 0 ? Math.Max(0.0, now - s.lastProcess) : 0.0;
            float dt = Mathf.Min(0.25f, (float)elapsed);
            s.lastProcess = now;
            s.lastRaw = value;

            // The penalty fades over real time, so a temporary fault does not stick.
            s.penalty = Mathf.Max(0f, s.penalty - (float)elapsed * penaltyDecayPerSec);

            // Touch sensor reports no finger: suppress ghost values and learn the rest level.
            if (s.touch != null && !s.touch.isPressed && VRInputGuard.ZeroWhenUntouched)
            {
                if (VRInputGuard.Mode == GuardMode.Auto && value < 0.3f)
                    s.restFloor = Mathf.Max(s.restFloor * Mathf.Exp(-dt / 12f), value); // 12 s time constant
                s.pressed = false;
                return s.lastOut = 0f;
            }

            float v = s.Normalize(value);
            float pt = Mathf.Clamp(pressPoint + s.penalty, 0.1f, 0.95f);
            float rt = Mathf.Clamp(releasePoint - s.penalty * 0.5f, 0.05f, pt - 0.05f);

            bool prev = s.pressed;
            if (!s.pressed && v >= pt) s.pressed = true;
            else if (s.pressed && v <= rt) s.pressed = false;

            if (prev != s.pressed)
            {
                s.toggles.Enqueue(now);
                while (s.toggles.Count > 0 && now - s.toggles.Peek() > chatterWindow) s.toggles.Dequeue();
                if (s.toggles.Count >= chatterLimit)
                {
                    s.penalty = Mathf.Min(0.35f, s.penalty + penaltyStep);
                    s.toggles.Clear();
                    VRInputGuard.RaiseFault(s);
                }
            }

            return s.lastOut = s.pressed ? Mathf.Max(v, outPressed) : Mathf.Min(v, outReleased);
        }
    }

    // ------------------------------------------------------------------ DIGITAL BUTTON
    // Gameplay: var fire = new DebouncedButton(fireAction); in Update: fire.Tick(); if (fire.WasPressedThisFrame) ...
    public class DebouncedButton
    {
        readonly InputAction action;
        public float stableMs = 25f;        // a new state must hold this long before it is accepted
        public float minRepeatMs = 80f;     // minimum time between a release and the next press
        bool raw, logical, lastLogical;
        double rawChangedAt, lastReleaseAt = -1;
        int lastTickFrame = -1;

        public DebouncedButton(InputAction a) { action = a; }
        public bool IsPressed => logical;
        public bool WasPressedThisFrame => logical && !lastLogical;
        public bool WasReleasedThisFrame => !logical && lastLogical;

        public void Tick()
        {
            // Only the first call in a frame counts, so the ThisFrame flags survive extra calls.
            if (action == null || lastTickFrame == Time.frameCount) return;
            lastTickFrame = Time.frameCount;

            double now = Time.realtimeSinceStartupAsDouble;
            lastLogical = logical;
            bool r = action.IsPressed();
            if (r != raw) { raw = r; rawChangedAt = now; }
            if (raw == logical || (now - rawChangedAt) * 1000 < stableMs) return;
            if (raw && lastReleaseAt >= 0 && (now - lastReleaseAt) * 1000 < minRepeatMs) return;
            logical = raw;
            if (!logical) lastReleaseAt = now;
        }

        public void Reset()
        {
            raw = logical = lastLogical = false;
            rawChangedAt = 0;
            lastReleaseAt = -1;
            lastTickFrame = -1;
        }
    }

    // ------------------------------------------------------------------ CALIBRATION
    public class VRInputCalibrator : MonoBehaviour
    {
        public float sampleSeconds = 3f;
        // {0} in a prompt is replaced with sampleSeconds, rounded up.
        public string restPrompt = "Release the controllers. Do not touch the sticks or triggers for {0} seconds";
        public string fullPressPrompt = "Press the triggers and grips all the way and hold for {0} seconds";
        public string donePrompt = "Calibration complete";

        public event Action<string> OnStep;                 // UI text for the current step
        public event Action<CalibrationStep> OnStepChanged;
        public event Action OnDone;
        public bool IsCalibrating { get; private set; }

        GuardMode savedPrevMode;
        int runId;   // changes on every start and cancel, so an outdated coroutine exits

        public void StartCalibration()
        {
            if (IsCalibrating) return;
            if (!gameObject.activeInHierarchy) { Debug.LogWarning("[VRInputGuard] Calibration needs an active GameObject."); return; }
            enabled = true;   // OnDisable has to fire for Mode to be restored
            IsCalibrating = true;
            savedPrevMode = VRInputGuard.Mode;
            VRInputGuard.Mode = GuardMode.Off;   // read clean raw values
            StartCoroutine(Run(++runId));
        }

        public void CancelCalibration()
        {
            if (!IsCalibrating) return;
            runId++;
            IsCalibrating = false;
            VRInputGuard.Mode = savedPrevMode;
        }

        void OnDisable() => CancelCalibration();

        IEnumerator Run(int id)
        {
            try
            {
                Announce(CalibrationStep.Rest, restPrompt);
                yield return new WaitForSecondsRealtime(1f);
                if (id != runId) yield break;

                DiscoverControls();
                var stickSamples = new Dictionary<StickState, List<Vector2>>();
                var trigRest = new Dictionary<TriggerState, float>();
                for (float t = 0; t < sampleSeconds; t += Time.unscaledDeltaTime)
                {
                    foreach (var s in VRInputGuard.StickStates)
                    {
                        if (!IsLive(s.control) || !(s.control is InputControl<Vector2> stick)) continue;
                        if (!stickSamples.TryGetValue(s, out var list)) stickSamples[s] = list = new List<Vector2>();
                        list.Add(stick.ReadValue());
                    }
                    SampleTriggers(trigRest);
                    yield return null;
                    if (id != runId) yield break;
                }
                foreach (var kv in stickSamples) ApplyRest(kv.Key, kv.Value);
                foreach (var kv in trigRest) kv.Key.restFloor = Mathf.Min(0.3f, kv.Value + 0.02f);

                Announce(CalibrationStep.FullPress, fullPressPrompt);
                yield return new WaitForSecondsRealtime(1f);
                if (id != runId) yield break;

                DiscoverControls();   // picks up controllers that reconnected in the meantime
                var trigMax = new Dictionary<TriggerState, float>();
                for (float t = 0; t < sampleSeconds; t += Time.unscaledDeltaTime)
                {
                    SampleTriggers(trigMax);
                    yield return null;
                    if (id != runId) yield break;
                }
                foreach (var kv in trigMax) kv.Key.fullValue = Mathf.Clamp(kv.Value - 0.02f, 0.5f, 1f);

                VRInputGuard.Mode = savedPrevMode == GuardMode.Off ? GuardMode.Auto : savedPrevMode;
                IsCalibrating = false;
                VRInputGuard.SaveSettings();
                Announce(CalibrationStep.Done, donePrompt);
                OnDone?.Invoke();
            }
            finally
            {
                // Also reached when a subscriber or a read throws: never leave Mode stuck at Off.
                if (id == runId) CancelCalibration();
            }
        }

        void Announce(CalibrationStep step, string prompt)
        {
            OnStepChanged?.Invoke(step);
            string text = prompt ?? "";
            try { text = string.Format(text, Mathf.CeilToInt(sampleSeconds)); }
            catch (FormatException) { }   // show a prompt with stray braces unchanged
            OnStep?.Invoke(text);
        }

        static bool IsLive(InputControl c) => c != null && c.device != null && c.device.added;

        static void SampleTriggers(Dictionary<TriggerState, float> peaks)
        {
            foreach (var tr in VRInputGuard.TriggerStates)
            {
                if (!IsLive(tr.control) || !(tr.control is InputControl<float> axis)) continue;
                peaks[tr] = Mathf.Max(peaks.TryGetValue(tr, out var m) ? m : 0f, axis.ReadValue());
            }
        }

        static void ApplyRest(StickState s, List<Vector2> samples)
        {
            var mean = Vector2.zero;
            foreach (var v in samples) mean += v;
            mean /= samples.Count;
            float spread = 0f;
            foreach (var v in samples) spread = Mathf.Max(spread, (v - mean).magnitude);
            s.offset = mean;
            s.noise = spread;
            s.calibratedDeadzone = spread + 0.03f;
        }

        // Register controls up front: processors have not seen untouched controls, and skip while Mode is Off.
        static void DiscoverControls()
        {
            foreach (var d in InputSystem.devices)
            {
                if (!d.added || !IsXRController(d)) continue;
                foreach (var path in new[] { "thumbstick", "joystick" })
                    if (d.TryGetChildControl(path) is Vector2Control stick) VRInputGuard.GetStick(stick);
                foreach (var path in new[] { "trigger", "grip" })
                    if (d.TryGetChildControl(path) is AxisControl axis) VRInputGuard.GetTrigger(axis);
            }
        }

        static bool IsXRController(InputDevice d)
        {
            foreach (var usage in d.usages)
                if (usage == CommonUsages.LeftHand || usage == CommonUsages.RightHand) return true;
            if (d.layout.Contains("XRController")) return true;
            // Matched by name so no XR assembly reference is needed. Derived layouts inherit the type.
            for (var type = d.GetType(); type != null; type = type.BaseType)
                if (type.Name.Contains("XRController")) return true;
            return false;
        }
    }
}
//Written by Aybars Barut
