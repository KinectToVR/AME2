# plugin_Sample

Amethyst's hardware-free development plugin exports both a full-body tracking
device and an in-memory tracking service. It can exercise calibration, offsets,
tracker controls, input bindings, flip/freeze, and the skeleton preview without
a VR runtime, tracking hardware, or network access.

## Simulated device

The device exposes every one of the 25 non-manual joint roles. Each update
provides a deterministic pose, orientation, tracking state, confidence values,
linear/angular physics, and the contract's monotonic pose timestamps.

Its persistent settings select:

- **Guided calibration route** (default): three non-collinear stations with
  five-second holds and smooth travel between them. Keep the service's
  **Follow device motion and calibration route** option enabled for automatic
  calibration.
- **Idle**, **Walk in place**, or **Stationary** motion.
- Motion speed from 0.25x to 2x.
- Fully tracked, intermittent hand/foot occlusion, or tracking-loss behavior.

The device advertises `IsFlipSupported`. Raw poses are deliberately not flipped
by the plugin; Amethyst applies per-device flip and calibration transforms so
they are not applied twice. `SignalJoint` produces a short confidence pulse for
the selected joint.

A three-point `ICalibrationProvider` is also implemented. It validates captured
head/HMD samples, rejects collinear or inconsistent captures, and recovers a
rigid transform. The current host's built-in calibration views do not consume
this optional device hook yet; use the existing automatic/manual routines.

## In-memory service

The service supplies an animated HMD and left/right controller reference poses.
It implements real concurrent in-memory tracker storage: state updates add or
replace trackers, pose updates validate and replace existing poses, and lookup
returns defensive clones. Disconnected trackers are not returned as active
poses, native reference objects cannot be overwritten, and local restart clears
stored state.

Persistent settings control headset/controller availability, reference-motion
synchronization, controller animation, headset yaw, and fine manual-calibration
adjustment. Settings changes do not require a service restart.

The virtual controllers expose stable-GUID button and joystick actions through
`SupportedInputActions`. The settings panel can pulse or hold these actions and
route them through the host's input-binding pipeline. Fixed calibration controls
also work directly:

| Input | Action |
| --- | --- |
| Left X | Switch manual-calibration position/rotation mode |
| Left Y | Toggle tracking freeze |
| Right A | Confirm manual calibration |
| Right B | Toggle skeleton flip |
| Left stick X/Y | Horizontal, forward/backward movement and yaw adjustment |
| Right stick Y | Height and pitch adjustment |

## Debug-only loading

This plugin is **built and loaded only in Debug builds of the application**:

- `Amethyst.Desktop` bundles it into `Plugins/plugin_Sample/` when configured
  as Debug (see `Amethyst.Desktop.csproj`).
- The application blocks the plugin GUIDs at load time in release builds
  (`AppPlugins.DebugOnlyPluginGuids` in `Amethyst/Classes/AppPlugins.cs`).

When copying this project for your own plugin, generate new GUIDs. The sample
GUIDs (`K2VRTEAM-AME2-APII-DVCE-STUBDEVICE` and
`K2VRTEAM-AME2-APII-SNDP-STUBSERVICE`) remain debug-only.

## Project layout

| File | Contents |
| --- | --- |
| `SampleDevice.cs` | Device provider export, lifecycle, settings, and 25-joint device |
| `SampleService.cs` | In-memory endpoint, tracker store, controller actions, and settings |
| `SampleSimulation.cs` | Shared deterministic skeleton, route, HMD, and controller model |
| `SampleCalibrationProvider.cs` | Optional three-point rigid calibration provider |
| `SampleSettings.cs` | Setting models, localization fallback, and programmatic UI helpers |
| `SetupData.cs` | First-run setup metadata and information dialogs |
| `Strings/en.json` | English resources copied to the plugin output |
