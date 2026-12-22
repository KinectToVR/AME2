## Amethyst 2.0 Avalonia Port

    Please use JetBrains Rider, final warning

```
DEPENDENCIES

On linux, you need to install
libx11-dev
libvlc-dev
vlc
gtk-sharp2

Why? Because linux-first devs are purists and don't care whether an app works on any machine besides their own ones.
Hopefully this can be wrapped in a nice snap or appinstaller script, for you not to care about when installing AME2.
That's also why the whole app is so heavy - we need to ship both it, and every single plugin, with all dependencies.
```

### 1. The plan:
    1.1. Port existing code to avalonia
    1.2. Test and fix broken stuff
    1.3. Implement new UI and logic

### Planned changes:

Don't get your hopes too high up...

### 2. Joint management:
    2.1. There is no base/override concept anymore → all devices are treated like overrides, and auto-initialized when a joint is in use  
    2.2. To accompany for automatic management, "Set as..." will be replaces with "Use this device" triggering a choice "Use for everything" (2.1.) / "Select manually" (2.2.)
        2.2.1. Will go over all pre-defined roles (like base does) and continue with 2.2. for the rest  
        2.2.2. Will EITHER oper a list of pickers from 3. OR go straight to the view from 3.  
    2.3. Joint management should be moved to under each joint expander → will open a dedicated device>joint>mode picker (based on the input one)

### 3. Mixed-mode tracking:
    3.1. By re-using the Relay's mechanism, we can allow (selected?) devices to act as providers for sub-devices (please just see how Relay works)
        3.1.1. The contract will include a IsProxyDevice property to mark a device as a nested one rather than somehing used for actual tracking
        3.1.2. Such devices will appear and act normally, but may cause additional unwanted clutter
            3.1.2.1. To prevent such, "sub" devices will be grouped by the provider and presented ina collapsable sub-list
    3.2. The 2.3. manager will allow to joints "Mix with" each other based on tracking state [bool], confidence [double], and threshold [double, user]

### 4. Custom calibration
    4.1. The calibration view will allow devices to be calibrated be re-using the "Rotation-only" mode view from the OpenVR Emulation Support patch
        4.1.1. Calibration will be pre-defined and event-driven:
            4.1.1.1. Custom statuses, messages, and instructionc can be displayed and changed
            4.1.1.2. Each defined step may call either for full pose, position, or orientation
            4.1.1.3. Timing- and stability-based capture mode will be selectable, but not overridable

### 5. Joint-based offsets
    5.1. Similar to how owoTrackVR works internally, anchoring virtual its joint to the HMD position
    5.2. Ability to set a tracker’s (joint’s) pose to be reported relatively to an other, given one
        5.2.1. Head-based reference anchor may also be used, in case the selected tracking service supports HMD pose reporting

### 6. Improved guided setup
    6.0. In hope of decreasing the general disorientation regarding the setup, some changes need to be made to simplify and streamline the "experience"
        6.0.1. Each plugin can show an information dialog when it is selected to provide extra information about itself. This must not be a 'help' button, but rather something shoved directly in people's faces.
        6.0.2. Similar to points below, plugin_OSC's message should focus on eventual move to SteamVR/OpenVR, while mentioning its desired (proper) use
            6.0.2.1. OpenVR's message may include information regarding HMD emulation and generic setup tips for experiencing less pain in the future
        6.0.3. After showing the message, instead of the 'Next' button, a 'Cancel'/'Ok' model will be used in case of service endpoint setup
    6.1. (Making the endpoint set up and installation more foolproof)
        6.1.1. (With a big colored "Which one should I choose?" button that explains you everything)
            6.1.1.1. (SteamVR is always the superior choice whenever possible (so, when VRChat is executed through SteamVR on PC, which is the most used platform))
            6.1.1.2. (OSC has to be used only if you're either playing VRChat from your standalone headset or (for whatever strange reason) you're not executing VRChat through SteamVR)
            6.1.1.3. (Using OSC will make you lose very nice features such as calibration and Standable support (for example))
    6.2. ((Maybe) A button for replaying the setup without reinstalling Amethyst)
        6.2.1. (Could be used for a quick re-setup and installation of dependencies)
            6.2.1.1. (Of course you can still set up Amethyst from the normal menus, but maybe the first set up screen can be result simpler for some people...)
            
Want to add something? Well, go on; it's not like we're going to implement it anyway!

Anyway, thanks for still being here... ❤

### Status:

**Plan 1.1 (Port existing code to Avalonia) & 1.2 (Test and fix broken stuff):**

- **Core App (`Amethyst`, `Amethyst.Desktop`, `Amethyst.Contract`)**:
  - Functional namespaces: `Amethyst.Contract`, `Amethyst.Classes`, `Amethyst.Models` / `ViewModels`, `Amethyst.Schedulers`, `Amethyst.Utils`, `Amethyst.Controls`, `Amethyst.Popups`, `Amethyst.Installer`, `Amethyst.Pages`, `MainWindow`.
  - Cross-platform Avalonia 11 + FluentAvalonia UI with Mica / extended titlebar, cached page navigation, multi-resolution Windows app icon, in-memory `VlcBitmapPlayer` video playback (setup & calibration), native low-latency PCM app sounds (WinMM on Windows, `afplay` on macOS, LibVLC fallback on Linux), and DEBUG stub device/service plugins for hardware-free testing.
  - Tracking math, calibration, replay/recordings, settings, flyouts, expander/plugin card layouts, and first-time setup flow ported and verified.
- **Monorepo Plugins (`Plugins/`)**:
  - All official plugins integrated in-repo against local `Amethyst.Contract` and auto-packed into `<OutDir>/Plugins`:
    - Cross-platform: `plugin_OpenVR`, `plugin_Kinect360NiTE` & `plugin_KinectOneNiTE` (building OpenNI2 `kinect2` fork, `libfreenect`, `libfreenect2`, Windows Kinect SDK OpenNI2 drivers, and `NiWrapper.Net` from submodules with isolated `OpenNI2/Drivers/` and Linux `$ORIGIN` RPATH), `plugin_OSC`, `plugin_PSMoveService` (with `PSMS` submodule), `plugin_owoTrackVR`.
    - Windows-only SDK: `plugin_Kinect360`, `plugin_KinectOne`.
- **CI / Release (`.github/workflows/`)**:
  - `build.yml`: Full cross-platform CI producing Linux/Windows archives and `Amethyst.Contract` `.nupkg` as workflow artifacts (`2.0.yyyyMMdd.r` versioning).
  - `release.yml`: Publishes GitHub Releases and pushes `Amethyst.Contract` to NuGet.org via Trusted Publishing.

**Left:**

- Plan 1.3+: New UI and logic (sections 2–6 above: unified joint management, mixed-mode tracking, custom calibration, joint-based offsets, improved guided setup).
- Native packaging/installers for Linux (AppImage/Snap/Flatpak) and Windows.

### Kinect NiTE / OpenNI2 Setup (360 & One)

Both `plugin_Kinect360NiTE` and `plugin_KinectOneNiTE` ship with isolated OpenNI2/NiTE2 runtimes and drivers (no `LD_LIBRARY_PATH` workaround needed).

- **Windows**: Uses OpenNI2's built-in Kinect SDK drivers — install the official Microsoft **Kinect for Windows Runtime/SDK 1.8** (Xbox 360) or **2.0** (Xbox One). No `libfreenect` or Zadig setup is required.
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
