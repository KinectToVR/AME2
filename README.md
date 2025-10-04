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
    5.0. Similar to how owoTrackVR works internally, anchoring virtual its joint to the HMD position
    5.1. Ability to set a tracker’s (joint’s) pose to be reported relatively to an other, given one
        5.1.1 Head-based reference anchor may also be used, in case the selected tracking service supports HMD pose reporting

Want to add something? Well, go on; it's not like we're going to implement it anyway!

Anyway, thanks for still being here... ❤

### Status:

Functional namespaces:

    - Amethyst.Contract

    - Amethyst.Classes
    - Amethyst.MVVM
    - Amethyst.Schedulers
    - Amethyst.Utils
    - Amethyst.Controls
    - Amethyst.Popups*
    - Amethyst.Installer**
    - Amethyst.Pages*,***

    *File operations and drag and drop are not implemented yet
    **GridView item selection handling is not implemented yet
    ***Temporary compilation errors due to Windows Language APIs

Left:

    - Amethyst.Pages***
    - MainWindow*****

    - Styles (Classes)
    - Animations
    - Handlers

    ***Please have a break every 15 to 20 minutes, stay hydrated, and watch out for your sanity
    *****Refer to FACG's page handling; remove all sharp objects from your vicinity before proceeding
