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
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Archura.VRInput
{
    public enum GuardMode { Off, Auto, Manual }

    // ------------------------------------------------------------------ STATE
    public class StickState
    {
        public string key;
        public InputControl control;
        public ButtonControl touch;           // varsa kapasitif dokunma sensörü
        public Vector2 offset;                // öğrenilen / kalibre edilen merkez kayması
        public float noise = 0.02f;           // dinlenme halindeki gürültü genliği
        public float calibratedDeadzone = -1; // sihirbazdan gelen değer (-1 = yok)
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
        public float restFloor;               // bırakılmışken okunan en yüksek değer
        public float fullValue = 1f;          // sonuna kadar basınca okunan değer
        public bool pressed;
        public float penalty;                 // chatter algılanınca eşik artışı
        public readonly Queue<double> toggles = new Queue<double>();
        public float lastRaw, lastOut;
        public double lastProcess;
        public bool FaultSuspected => penalty > 0f;

        public float Normalize(float v)
        {
            float full = Mathf.Max(restFloor + 0.3f, fullValue);
            return Mathf.Clamp01((v - restFloor) / (full - restFloor));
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
        public static bool ZeroWhenUntouched = true;   // dokunma sensörü varsa ve dokunulmuyorsa çıkış = 0
        public static float ManualStickDeadzone = 0.15f;

        internal static readonly Dictionary<InputControl, StickState> Sticks = new Dictionary<InputControl, StickState>();
        internal static readonly Dictionary<InputControl, TriggerState> Triggers = new Dictionary<InputControl, TriggerState>();
        static SavedAll saved = new SavedAll();
        const string PrefsKey = "Archura.VRInputGuard";

        public static IEnumerable<StickState> StickStates => Sticks.Values;
        public static IEnumerable<TriggerState> TriggerStates => Triggers.Values;
        public static event Action<TriggerState> OnTriggerFaultDetected;

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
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
            if (c != InputDeviceChange.Removed && c != InputDeviceChange.Disconnected) return;
            RemoveWhere(Sticks, d); RemoveWhere(Triggers, d);
        }

        static void RemoveWhere<T>(Dictionary<InputControl, T> dict, InputDevice d)
        {
            var dead = new List<InputControl>();
            foreach (var k in dict.Keys) if (k.device == d) dead.Add(k);
            foreach (var k in dead) dict.Remove(k);
        }

        // Sol/sağ el ayrımı usages üzerinden; aynı model başka oturumda da aynı anahtarı alır.
        internal static string KeyFor(InputControl c)
            => $"{c.device.layout}|{string.Join(",", c.device.usages)}|{c.name}";

        static ButtonControl FindTouch(InputControl c, params string[] names)
        {
            foreach (var n in names)
            {
                var t = c.device.TryGetChildControl<ButtonControl>(n);
                if (t != null) return t;
            }
            return null;
        }

        internal static StickState GetStick(InputControl c)
        {
            if (Sticks.TryGetValue(c, out var s)) return s;
            s = new StickState { control = c, key = KeyFor(c),
                touch = FindTouch(c, "thumbstickTouched", "thumbstickTouch", "joystickTouched") };
            var sv = saved.sticks.Find(x => x.key == s.key);
            if (sv != null) { s.offset = sv.offset; s.calibratedDeadzone = sv.deadzone; }
            Sticks[c] = s;
            return s;
        }

        internal static TriggerState GetTrigger(InputControl c)
        {
            if (Triggers.TryGetValue(c, out var s)) return s;
            s = new TriggerState { control = c, key = KeyFor(c),
                touch = c.name.Contains("trigger") ? FindTouch(c, "triggerTouched", "triggerTouch") : null };
            var sv = saved.triggers.Find(x => x.key == s.key);
            if (sv != null) { s.restFloor = sv.rest; s.fullValue = sv.full; }
            Triggers[c] = s;
            return s;
        }

        internal static void RaiseFault(TriggerState s) => OnTriggerFaultDetected?.Invoke(s);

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
            if (!string.IsNullOrEmpty(json)) saved = JsonUtility.FromJson<SavedAll>(json) ?? new SavedAll();
            Mode = saved.mode; ZeroWhenUntouched = saved.zeroWhenUntouched; ManualStickDeadzone = saved.manualDeadzone;
        }
    }

    // ------------------------------------------------------------------ STICK
    [Serializable]
    public class StickDriftProcessor : InputProcessor<Vector2>
    {
        public float minDeadzone = 0.08f;
        public float maxDeadzone = 0.35f;
        public float outerZone = 0.95f;      // bu büyüklükte çıkış 1'e ulaşır
        public float noiseMultiplier = 3f;
        public float learnTau = 2f;          // saniye; büyüdükçe öğrenme yavaşlar
        public float maxLearnOffset = 0.5f;

        public override Vector2 Process(Vector2 value, InputControl control)
        {
            if (VRInputGuard.Mode == GuardMode.Off || control == null) return value;
            var s = VRInputGuard.GetStick(control);

            double now = Time.realtimeSinceStartupAsDouble;
            float dt = s.lastTime < 0 ? 0f : Mathf.Min(0.25f, (float)(now - s.lastTime));
            s.lastTime = now;
            s.jitter = Mathf.Lerp(s.jitter, (value - s.lastRaw).magnitude, Mathf.Clamp01(dt * 10f));
            s.lastRaw = value;

            bool hasTouch = s.touch != null;
            bool touched = hasTouch && s.touch.isPressed;

            // "Dinlenme" tespiti: sensör varsa kesin, yoksa sabit + küçük değer.
            bool atRest = hasTouch ? !touched : (s.jitter < 0.01f && value.magnitude < 0.3f);
            s.stableTime = atRest ? s.stableTime + dt : 0f;

            if (VRInputGuard.Mode == GuardMode.Auto && atRest && (hasTouch || s.stableTime > 1.5f)
                && value.magnitude < maxLearnOffset && dt > 0f)
            {
                float a = 1f - Mathf.Exp(-dt / learnTau);
                s.offset = Vector2.Lerp(s.offset, value, a);
                s.noise = Mathf.Lerp(s.noise, (value - s.offset).magnitude, a);
            }

            if (VRInputGuard.ZeroWhenUntouched && hasTouch && !touched)
                return s.lastOut = Vector2.zero;

            float dz = VRInputGuard.Mode == GuardMode.Manual
                ? VRInputGuard.ManualStickDeadzone
                : Mathf.Clamp(Mathf.Max(minDeadzone, s.calibratedDeadzone, s.noise * noiseMultiplier), minDeadzone, maxDeadzone);

            Vector2 v = value - s.offset;
            float mag = v.magnitude;
            if (mag < dz) return s.lastOut = Vector2.zero;

            // Radyal deadzone + yeniden ölçekleme: deadzone sonrası hareket 0'dan başlar, hassasiyet kaybolmaz.
            float outer = Mathf.Max(dz + 0.05f, outerZone - s.offset.magnitude);
            return s.lastOut = v / mag * Mathf.Clamp01((mag - dz) / (outer - dz));
        }
    }

    // ------------------------------------------------------------------ TRIGGER
    // Histerezis + chatter algılama. Zamanlayıcı beklemez (event bazlı çalışır, takılı kalmaz).
    // Varsayım: action press point <= outPressed, release threshold >= outReleased
    // (Input System varsayılanı 0.5 / 0.375, uyumlu).
    [Serializable]
    public class TriggerGuardProcessor : InputProcessor<float>
    {
        public float pressPoint = 0.55f;
        public float releasePoint = 0.30f;
        public float outPressed = 0.8f;
        public float outReleased = 0.25f;
        public float chatterWindow = 1.0f;   // sn
        public int chatterLimit = 8;         // bu pencerede bu kadar durum değişimi = arızalı
        public float penaltyStep = 0.1f;
        public float penaltyDecayPerSec = 0.01f;

        public override float Process(float value, InputControl control)
        {
            if (VRInputGuard.Mode == GuardMode.Off || control == null) return value;
            var s = VRInputGuard.GetTrigger(control);
            double now = Time.realtimeSinceStartupAsDouble;
            s.lastRaw = value;

            // Dokunma sensörü varsa ve parmak yoksa: hayalet değer = 0, rest seviyesini öğren.
            if (s.touch != null && !s.touch.isPressed && VRInputGuard.ZeroWhenUntouched)
            {
                if (VRInputGuard.Mode == GuardMode.Auto && value < 0.3f)
                    s.restFloor = Mathf.Max(s.restFloor * 0.999f, value);
                s.pressed = false;
                return s.lastOut = 0f;
            }

            float v = s.Normalize(value);

            // Ceza zamanla söner (arıza geçiciyse eşik normale döner).
            if (s.lastProcess > 0)
                s.penalty = Mathf.Max(0f, s.penalty - penaltyDecayPerSec * (float)(now - s.lastProcess));
            s.lastProcess = now;

            float pt = Mathf.Min(0.95f, pressPoint + s.penalty);
            float rt = Mathf.Max(0.05f, releasePoint - s.penalty * 0.5f);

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

    // ------------------------------------------------------------------ DİJİTAL BUTON
    // Oyun kodunda: var fire = new DebouncedButton(fireAction); Update'te fire.Tick(); if (fire.WasPressedThisFrame) ...
    public class DebouncedButton
    {
        readonly InputAction action;
        public float stableMs = 25f;        // durum bu kadar sabit kalmadan kabul edilmez
        public float minRepeatMs = 80f;     // bırakıp tekrar basma arasında en az bu süre
        bool raw, logical, lastLogical;
        double rawChangedAt, lastReleaseAt = -1;

        public DebouncedButton(InputAction a) { action = a; }
        public bool IsPressed => logical;
        public bool WasPressedThisFrame => logical && !lastLogical;
        public bool WasReleasedThisFrame => !logical && lastLogical;

        public void Tick()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            lastLogical = logical;
            bool r = action.IsPressed();
            if (r != raw) { raw = r; rawChangedAt = now; }
            if (raw == logical || (now - rawChangedAt) * 1000 < stableMs) return;
            if (raw && lastReleaseAt >= 0 && (now - lastReleaseAt) * 1000 < minRepeatMs) return;
            logical = raw;
            if (!logical) lastReleaseAt = now;
        }
    }

    // ------------------------------------------------------------------ KALİBRASYON
    public class VRInputCalibrator : MonoBehaviour
    {
        public float sampleSeconds = 3f;
        public event Action<string> OnStep;    // UI metni: "Kolları bırak", "Tetiklere sonuna kadar bas"...
        public event Action OnDone;

        public void StartCalibration() => StartCoroutine(Run());

        IEnumerator Run()
        {
            var prevMode = VRInputGuard.Mode;
            VRInputGuard.Mode = GuardMode.Off;   // ham değerleri temiz okumak için

            OnStep?.Invoke("Kontrolcüleri bırak, analoglara ve tetiklere dokunma");
            yield return new WaitForSecondsRealtime(1f);
            var sum = new Dictionary<StickState, Vector2>();
            var max = new Dictionary<StickState, float>();
            var samples = new List<(StickState, Vector2)>();
            var trigRest = new Dictionary<TriggerState, float>();
            int n = 0;
            for (float t = 0; t < sampleSeconds; t += Time.unscaledDeltaTime, n++)
            {
                foreach (var s in VRInputGuard.StickStates)
                {
                    var v = (Vector2)s.control.ReadValueAsObject();
                    sum[s] = (sum.TryGetValue(s, out var a) ? a : Vector2.zero) + v;
                    samples.Add((s, v));
                }
                foreach (var tr in VRInputGuard.TriggerStates)
                    trigRest[tr] = Mathf.Max(trigRest.TryGetValue(tr, out var m) ? m : 0f, (float)tr.control.ReadValueAsObject());
                yield return null;
            }
            foreach (var kv in sum)
            {
                var mean = kv.Value / Mathf.Max(1, n);
                kv.Key.offset = mean;
                foreach (var (s, v) in samples)
                    if (s == kv.Key) max[s] = Mathf.Max(max.TryGetValue(s, out var m) ? m : 0f, (v - mean).magnitude);
                kv.Key.calibratedDeadzone = (max.TryGetValue(kv.Key, out var md) ? md : 0f) + 0.03f;
                kv.Key.noise = md;
            }
            foreach (var kv in trigRest) kv.Key.restFloor = Mathf.Min(0.3f, kv.Value + 0.02f);

            OnStep?.Invoke("Tetiklere ve griplere sonuna kadar bas, 3 saniye tut");
            yield return new WaitForSecondsRealtime(1f);
            var trigMax = new Dictionary<TriggerState, float>();
            for (float t = 0; t < sampleSeconds; t += Time.unscaledDeltaTime)
            {
                foreach (var tr in VRInputGuard.TriggerStates)
                    trigMax[tr] = Mathf.Max(trigMax.TryGetValue(tr, out var m) ? m : 0f, (float)tr.control.ReadValueAsObject());
                yield return null;
            }
            foreach (var kv in trigMax) kv.Key.fullValue = Mathf.Clamp(kv.Value - 0.02f, 0.5f, 1f);

            VRInputGuard.Mode = prevMode == GuardMode.Off ? GuardMode.Auto : prevMode;
            VRInputGuard.SaveSettings();
            OnStep?.Invoke("Kalibrasyon tamam");
            OnDone?.Invoke();
        }
    }
}
//Written by Aybars Barut