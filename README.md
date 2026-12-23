## Amethyst 2.0 Avalonia Port

    Please use JetBrains Rider, final warning

```
DEPENDENCIES

On Linux, install the following runtime packages (exact names vary by distro):
- libvlc5 / vlc-plugin-base (or vlc): video playback and Linux audio fallback
- libusb-1.0-0, libturbojpeg0: OpenNI2 / libfreenect / libfreenect2 (Kinect NiTE plugins)
- libx11-6, libice6, libsm6, libfontconfig1: Avalonia X11 and font rendering

Shared managed dependencies (Avalonia, SkiaSharp, Amethyst.Contract, etc.) and NiTE2 tracking models
are deduplicated across the app and built-in plugins at publish time.
Hopefully this can also be wrapped in a nice AppImage/Flatpak/Snap or installer script later.
```

### 1. The plan:
    1.1. Port existing code to Avalonia (Done)
    1.2. Test and fix broken stuff (Done)
    1.3. Implement v3 plugin contract, core tracking rewrite, Managed SHM OpenVR driver, and updated UI (detailed spec in PLAN.md)

### Planned changes:

Don't get your hopes too high up...

*(Note: Clean-slate `Amethyst.Contract` v3. Backwards compatibility with legacy v2 plugins is not required; all hardcoded Tracking Relay and OpenVR reflection hacks are removed and replaced by contract APIs.)*

### 2. Unified joint management & device lifecycle:
    2.1. Remove the Base/Override split: all devices are managed uniformly and auto-initialized via 4-consumer reference counting (tracker binding, fusion slot, preview selection, or Devices inspection) with a 4 s shutdown debounce
        2.1.1. Decouple legacy `BaseTrackingDevice` assumptions: `SkeletonView` adds a preview device selector, skeleton flip becomes per-device, and host pose helpers take an explicit `deviceKey`
        2.1.2. Devices sidebar lists only added/active devices (plus collapsible provider groups when needed), with a `+ Add Device` item at the bottom of the scroll viewer
    2.2. Replace "Set as Base/Override" with a preset configurator (`3-Point`, `5-Point`, `7-Point`, `Upper Body`, `All Supported`, `Waist Only`, `Custom`) paired with a 2D vector skeleton preview (clickable joint nodes, conflict prompt: `Keep / Replace / Fuse`)
    2.3. Joint bindings live strictly on the Tracker side (`Settings` joint expanders -> `InputActions`-style `TreeView` source picker: `Device > Joint > Position / Orientation / Both` + relative anchor). `Devices` stays hardware-centric and displays a read-only clickable summary of active bindings and fusions
    2.4. Multi-device fusion uses a dedicated top-level selection dialog with setup-style horizontal cards (`Recommended` native plugin handlers first, then `HostPriorityFallback`, `HostWeightedBlend`, `HostComplementary`)

### 3. Unified device providers, variants, multi-instance & mixed-mode fusion:
    3.1. Replace `IsProxyDevice` and hardcoded Tracking Relay reflection with a single `ITrackingDeviceProvider` model exposing `ObservableCollection<ITrackingDevice> Devices`, `DeviceDiscoveryMode` (`StaticOrManual` vs `DynamicHub`), optional `ProviderSettingsRoot`, and `SupportsMultipleDevices`:
        3.1.1. Single-device plugins (`SingleDeviceProvider<T>`), multi-hardware plugins (2+ Kinects, multiple phones/cameras), and remote hubs (Tracking Relay) all use the same `provider.Devices` collection
        3.1.2. UI flattening rule: when `ProviderSettingsRoot == null && Devices.Count == 1`, the Devices sidebar hides the provider header and renders the device flat; otherwise it renders a collapsible provider group
        3.1.3. Add-first, connect-later & soft bindings: each concrete device exposes `Serial` (`DeviceKey = PluginId::Serial`) plus optional `HardwareSerial`. Bindings reference `(PluginId, Serial)` softly so disconnected sensors and offline Relay nodes preserve config and calibrations until reconnected
        3.1.4. Device Families & Variants: separate plugins (Kinect 360 Official SDK, NiTE/OpenNI2, future 120+ Hz custom-firmware mod; Kinect One SDK and NiTE) group under `DeviceFamilyId` + `VariantId` in setup and variant switchers
            3.1.4.1. Calibration is stored separately per `DeviceKey`. When switching to an uncalibrated variant, Amethyst copies the first non-empty calibration in the same `DeviceFamilyId` (matching `HardwareSerial` first) and marks it as inherited until recalibrated
    3.2. Multi-model fusion on full skeletons (`DeviceFullSkeleton`) and individual joints (`PerJoint`), using `TrackedJoint.PositionConfidence` and `OrientationConfidence` in calibrated Playspace:
        3.2.1. Built-in host blenders:
            - `HostPriorityFallback`: switches on `TrackingState` / `Confidence < threshold` with real-`dt` crossfade
            - `HostWeightedBlend`: state/confidence/stability-weighted position average + hemisphere-aligned quaternion averaging
            - `HostComplementary`: optical position + IMU orientation with optional slow yaw drift correction
        3.2.2. Pluggable native fusion (`IFusionHandler`): a device or fusion plugin (e.g. 120+ Hz Kinect 360 mod using a second Kinect or RGB/IR reference camera, or custom EKF/IK) overrides the host blender at device or joint scope
            - Exposes `CheckCompatibility(candidate, identity)` (`Unsupported` / `Supported` / `Recommended`) so same-ALC plugins can check concrete types (`candidate is MyDevice`) and cross-ALC plugins can match `PluginId`/`DeviceFamilyId`
            - Receives the live source `ITrackingDevice` instance, `IFusionSourceContext` (calibration/flip + lock-free joint snapshot), and synchronized `OnFusionUpdate` callbacks in the tracking loop

### 4. Custom event-driven calibration:
    4.1. Generalize `_CalibrateAutomaticRotation` into a step-driven `ICalibrationHost` / `ICalibrationProvider` shared by built-in routines and plugins:
        4.1.1. Each step defines status, instructions, optional preview media, capture target (`FullPose` / `PositionOnly` / `OrientationOnly`), and capture mode (`Stability`, `Timed`, `ManualConfirm`, `UserChoice`, optionally locked)
        4.1.2. Plugins (e.g. owoTrackVR Forward/Down, 120+ Hz stereo/reference extrinsics) receive captured samples (`HmdPose`, controller poses, raw joints) and save internal calibration or return a standard Playspace transform
        4.1.3. Built-in multi-device sensor-to-sensor auto-calibration (Kabsch alignment of a secondary sensor against an already-calibrated primary sensor)

### 5. Joint-based relative offsets (DAG):
    5.1. Any tracker can anchor relatively to `Hmd`, `LeftController`, `RightController`, or another active tracker
    5.2. Explicit frame modes (`PositionOnly`, `YawOnly` so head pitch/roll does not move a waist tracker, `FullTransform`) and position modes (`ReplacePosition` for orientation-only IMUs vs `AddRelativeToAnchor`)
    5.3. Topological DAG evaluation with cycle rejection in config and UI (`A -> B -> A` blocked)

### 6. Guided setup, plugin setup wizards, elevation & profiles:
    6.1. Plugin selection dialogs:
        6.1.1. Selecting a device family opens the variant picker + `SetupInfoDialogData` (tags, requirements, OS availability)
        6.1.2. Service endpoints require `Cancel / Ok` confirmation (`SteamVR` explains driver/emulation; `VRChat OSC` states standalone target and lack of automatic HMD calibration, SteamVR bindings, and Standable support)
        6.1.3. Prominent "Which one should I choose?" helper trigger
    6.2. Multi-step setup wizards (`ISetupWizardProvider`):
        6.2.1. Plugins with complex hardware setup (e.g. flashing firmware for the 120+ Hz Kinect 360 mod) supply custom Avalonia wizard pages inside a modal host with stepper, live log pane, and `RunElevatedAsync`
        6.2.2. Main `Amethyst.Desktop` stays strictly unelevated (`asInvoker` on Windows, non-root on Linux). Privileged steps run in a short-lived `amethyst-app:elevated-worker` child process (single `runas` UAC prompt + authenticated Named Pipe on Windows; `pkexec` + terminal copy/re-check fallback on Linux)
        6.2.3. Accessible from both initial setup and the `Devices` page
    6.3. Embeddable `GuidedSetupView` & named `TrackingProfile` presets: create/edit profiles and re-run setup without wiping stored calibrations

### 7. High-frequency runtime, Pure-SHM OpenVR driver & pose interception:
    7.1. Pure-SHM OpenVR transport (`plugin_OpenVR` <-> `driver_Amethyst` / `00Amethyst`): replace TCP Cap'n Proto (`*:1234` + `RpcDispatcher`) and legacy COM remnants with a single 64 KB Shared Memory region (named `Local\` mapping on Windows; file-backed `mmap` inside driver dir on Linux to work across SteamVR Pressure Vessel) containing:
        - Lock-free seqlock data planes: `VirtualTrackers[16]`, `ControllerInputs[2]`, `PoseOverrides[64]`, and pre-hook `RawExternalDevices[64]`
        - Lock-free SPSC `CmdRing` / `RespRing` drained on `ServerProvider::RunFrame()` (eliminates Cap'n Proto/KJ/vcpkg dependencies, firewall prompts, and background-thread OpenVR API races)
    7.2. Closed-loop Tracking Handoff (`IPoseInterceptSink` on `IServiceEndpoint`, powered by opt-in `00Amethyst` hooks + SHM):
        7.2.1. `plugin_OpenVR` discovers external SteamVR devices (HMD, Left/Right Controllers, generic trackers) via `OpenVR.System` (`GetTrackedDeviceClass`, `GetControllerRoleForTrackedDeviceIndex`, `Prop_TrackingSystemName_String` such as `"holographic"`, `Prop_SerialNumber_String`, `PollNextEvent`) and resolves persistent `TargetKey`s (`openvr::role::LeftController` etc.) to live `openVRID` indices
        7.2.2. `00Amethyst` captures unmodified pre-hook `DriverPose_t` + raw `ETrackingResult` into `RawExternalDevices[64]` (exposed via `RawDevicesTap` as a `DynamicHub` `ITrackingDeviceProvider`, mapping WMR `TrackingResult_Fallback_RotationOnly (300)` to `PositionConfidence = 0, OrientationConfidence = 1`) and injects fused corrections back in-place with `PoseOverrideChannels` masking (`Position | Velocity | Validity`, preserving native IMU orientation, buttons, and haptics)
        7.2.3. Managed via a dedicated **Tracking Handoff Manager** (`HandoffRules` stored separately from virtual FBT trackers and per-profile): lists external SteamVR devices with live pre-hook `ETrackingResult`, gates 1-click `00Amethyst` driver switching, offers 1-click WMR Controller Handoff (`Left/RightController <- HandLeft/Right`), reuses the `TreeView` source picker, and runs the `Native -> ActiveHandoff -> Recovering` state machine (live hand-to-controller EMA offset, recovery hysteresis, dual-loss fallback, 250 ms heartbeat fail-safe) while fixing existing `driver_Amethyst` bugs (`DriverService.cpp:139` hardcoded `id = 0`, missing `qWorldFromDriver`/`qDriverFromHead` Raw World <-> driver conversion, unsynchronized `pose_overrides_` map and `BodyTracker::_pose`, Linux `mprotect` vtable hooks)
    7.3. Lock-free tracking loop & real `dt` filters: double-buffered `TrackingFrameSnapshot` decoupling 120+ Hz tracking from 30-60 Hz UI, plus real-`dt` `1€` / `LowPass` / `Lerp` / `SLERP` filters

### 8. Diagnostics, safety guards & testing:
    8.1. Runtime tools & guards:
        - Collapsible Tracking & Fusion Diagnostics view (per-device Hz, sample age, confidences, live blend weights, SHM heartbeat)
        - USB / driver contention checks on `ExclusiveHardwareFamily` + `HardwareSerial`
        - Non-blocking snapshot reads across mixed-rate sensors (30 Hz / 60 Hz / 120+ Hz / 200 Hz IMU)
        - UI thread marshaling for dynamic `ITrackingDeviceProvider.Devices` mutations
        - Graceful hot-plug degradation on sensor/relay disconnect
    8.2. Automated `Amethyst.Tests` suite (xUnit core/math/SHM ABI tests + `Avalonia.Headless.XUnit` UI tests) run in CI on Windows and Linux

Want to add something? Well, go on; it's not like we're going to implement it anyway!

Anyway, thanks for still being here... ❤

### Status:

**Plan 1.1 (Port existing code to Avalonia) & 1.2 (Test and fix broken stuff):**

- **Core App (`Amethyst`, `Amethyst.Desktop`, `Amethyst.Contract`)**:
  - Functional namespaces: `Amethyst.Contract`, `Amethyst.Classes`, `Amethyst.Models` / `ViewModels`, `Amethyst.Schedulers`, `Amethyst.Utils`, `Amethyst.Controls`, `Amethyst.Popups`, `Amethyst.Installer`, `Amethyst.Pages`, `MainWindow`.
  - Cross-platform Avalonia 11 + FluentAvalonia UI with Mica / extended titlebar, cached page navigation, multi-resolution Windows app icon, hidden console in Release (`WinExe`) / visible in Debug (`Exe`), in-memory `VlcBitmapPlayer` video playback (`VideoLAN.LibVLC.Windows` trimmed on Windows, system LibVLC on Linux), native low-latency PCM app sounds (WinMM on Windows, `afplay` on macOS, LibVLC fallback on Linux), and DEBUG stub device/service plugins for hardware-free testing.
  - Tracking math, calibration, replay/recordings, settings, flyouts, expander/plugin card layouts, and first-time setup flow ported and verified.
- **Monorepo Plugins (`Plugins/`)**:
  - All official plugins integrated in-repo against local `Amethyst.Contract`, auto-packed per target OS into `<OutDir>/Plugins` with host-dependency deduplication (`ModuleAssemblyLoadContext`) and shared `NiTE2/` models:
    - Cross-platform: `plugin_OpenVR`, `plugin_Kinect360NiTE` & `plugin_KinectOneNiTE` (building OpenNI2 `kinect2` fork, `libfreenect`, `libfreenect2`, Windows Kinect SDK OpenNI2 drivers, and `NiWrapper.Net` from submodules with isolated `OpenNI2/Drivers/`, Linux `$ORIGIN` RPATH, and automatic `pkexec` udev installer), `plugin_OSC`, `plugin_owoTrackVR`.
    - Windows-only: `plugin_Kinect360`, `plugin_KinectOne`, `plugin_PSMoveService` (with `PSMS` submodule).
- **CI / Release (`.github/workflows/`)**:
  - `release.yml` (default CI on `master`/`main` push + manual dispatch): builds all native libs & plugins, verifies per-OS layouts, packages single ready-to-run `-mx=9` zips per platform (`AME2-<version>-WINDOWS.zip`, `AME2-<version>-LINUX.zip`) + `Amethyst.Contract.<version>.nupkg`, cleans intermediate artifacts, updates rolling GitHub Release tag `ame2-latest`, and supports opt-in NuGet Trusted Publishing.
  - `build.yml`: manual-only (`workflow_dispatch`) artifact build.

**Left:**

- Plan 1.3+: Clean-slate v3 contract, unified device provider model, device families/variants, setup wizards + elevation worker, multi-model & native fusion, custom calibration, DAG relative offsets, Pure-SHM OpenVR driver + `IPoseInterceptSink`, profiles, and automated tests (see [PLAN.md](PLAN.md)).
- Native packaging/installers for Linux (AppImage/Snap/Flatpak) and Windows.

### Kinect NiTE / OpenNI2 Setup (360 & One)

Both `plugin_Kinect360NiTE` and `plugin_KinectOneNiTE` ship with isolated OpenNI2/NiTE2 runtimes and drivers (no `LD_LIBRARY_PATH` workaround needed).

- **Windows**: Uses OpenNI2's built-in Kinect SDK drivers. Install the official Microsoft **Kinect for Windows Runtime/SDK 1.8** (Xbox 360) or **2.0** (Xbox One). No `libfreenect` or Zadig setup is required.
- **Linux**: Uses bundled `libfreenect` (Xbox 360) and `libfreenect2` (Xbox One) drivers (`libusb-1.0` and `libturbojpeg` system packages required).
  - USB device permissions (`udev` rules) are installed automatically via Amethyst's dependency installer (`pkexec`) during setup, or can be installed manually once:
    ```bash
    # Xbox 360 Kinect
    sudo install -m 644 Plugins/plugin_Kinect360NiTE/51-kinect.rules /etc/udev/rules.d/
    # Xbox One Kinect (v2)
    sudo install -m 644 Plugins/plugin_KinectOneNiTE/90-kinect2.rules /etc/udev/rules.d/
    # Reload and apply immediately (no replug needed)
    sudo udevadm control --reload-rules && sudo udevadm trigger --subsystem-match=usb --attr-match=idVendor=045e
    ```
