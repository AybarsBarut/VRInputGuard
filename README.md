# VRInputGuard

![Unity Input System 1.7+](https://img.shields.io/badge/Unity-Input%20System%201.7%2B-black) ![OpenXR and Meta Quest](https://img.shields.io/badge/XR-OpenXR%20%7C%20Meta%20Quest-blue) ![C# Script](https://img.shields.io/badge/language-C%23-green)

Software protection against **thumbstick drift** and **trigger/button double presses** for VR controllers in Unity (Input System 1.7+, works with XR Interaction Toolkit, Quest and PC VR via OpenXR).

It works as a filtering layer between the raw controller values and your game, so existing gameplay and XRI code does not need to change.

**Türkçe Özet:** VRInputGuard, Meta Quest ve PC VR kontrolcülerinde sık görülen analog çubuk kayması (thumbstick drift) ve tetik/tuş çift basma sorunlarını Unity Input System ve OpenXR katmanında otomatik kalibrasyonla filtreleyen yazılım korumasıdır.

```mermaid
flowchart LR
    Raw["Raw XR Controller Input"] --> Filter["VRInputGuard (StickDrift / TriggerGuard / DebouncedButton)"]
    Filter --> XRI["Unity Input System & XRI Gameplay"]
```

## Features

- **Stick drift filter** (`stickDrift` processor)
  - Uses the capacitive thumbstick touch sensor (where available) to zero the output when the thumb is not on the stick
  - Learns the stick's resting offset and noise automatically
  - Radial deadzone with rescaling, so you keep fine control past the deadzone
- **Trigger guard** (`triggerGuard` processor)
  - Hysteresis (press at 0.55, release at 0.30) stops chatter around the threshold
  - Rest/full-press calibration for triggers that never read 0 or never reach 1
  - Chatter detection: flags a faulty trigger, temporarily raises its threshold and fires an event for your UI
- **DebouncedButton**: debounce and anti-double-press for digital buttons (A/B/X/Y)
- **Calibration wizard** (`VRInputCalibrator`) with per-hand results saved to PlayerPrefs
- Three modes: **Off / Auto / Manual**

## Setup

1. Add `VRInputGuard.cs` to your project. The processors register themselves automatically.
2. In your `.inputactions` asset, add the processors:
   - Thumbstick bindings → **Stick Drift**
   - Trigger/Grip bindings → **Trigger Guard**
3. Optional: add a `VRInputCalibrator` component to a scene and call `StartCalibration()` from your settings UI.

## Usage

```csharp
using Archura.VRInput;

// Settings menu
VRInputGuard.Mode = GuardMode.Auto;          // Off / Auto / Manual
VRInputGuard.ManualStickDeadzone = 0.15f;    // used in Manual mode
VRInputGuard.ZeroWhenUntouched = true;       // ignore stick/trigger when not touched
VRInputGuard.SaveSettings();

// Warn the player about a faulty trigger
VRInputGuard.OnTriggerFaultDetected += t => Debug.Log($"Trigger fault: {t.key}");

// Digital buttons
var jump = new DebouncedButton(jumpAction);
void Update() { jump.Tick(); if (jump.WasPressedThisFrame) Jump(); }
```

For a debug panel, read raw and filtered values from `VRInputGuard.StickStates` and `VRInputGuard.TriggerStates` (`lastRaw`, `lastOut`, `DriftSuspected`, `FaultSuspected`).

## Limitations

- Only affects your own app. A system-wide fix needs an OpenXR API layer or a SteamVR driver.
- Severe drift (above ~0.5), or drift while the stick is being touched, cannot be fully told apart from real input. That needs a hardware fix.
- On controllers without touch sensors, holding the stick perfectly still at a small angle for a long time may be learned as drift. Learning is kept slow to limit this.
- Button-type actions should use a press point of 0.75 or lower (the Input System default of 0.5 is fine).

## License

This project is licensed under the [MIT License](LICENSE). Commercial and non-commercial use is permitted provided that the copyright and license notice is included in copies or substantial portions of the software.
