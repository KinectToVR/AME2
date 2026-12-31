#include "BodyTracker.h"

#include <cstring>
#include <format>

namespace amethyst::driver::implementation
{
    BodyTracker::BodyTracker(
        const std::string& serial,
        const ITrackerType role,
        std::atomic<uint64_t>* ownedMask)
        : _serial(serial), _type(role), _ownedMask(ownedMask)
    {
        _pose = {};
        _pose.poseIsValid = false;
        _pose.result = vr::TrackingResult_Running_OK;
        _pose.deviceIsConnected = false;

        _pose.qWorldFromDriverRotation = {1.0, 0.0, 0.0, 0.0};
        _pose.qDriverFromHeadRotation = {1.0, 0.0, 0.0, 0.0};
        _pose.qRotation = {1.0, 0.0, 0.0, 0.0};
    }

    void BodyTracker::apply_shm_slot(const amethyst::shm::ShmVirtualTrackerSlot& slot, bool hostAlive)
    {
        if (!hostAlive)
        {
            // 250 ms heartbeat fail-safe: invalidate pose without crashing/teleporting
            _valid = false;
            _pose.poseIsValid = false;
            _pose.result = vr::TrackingResult_Running_OutOfRange;
            return;
        }

        const uint32_t flags = slot.flags;
        _active = (flags & amethyst::shm::kVtFlagConnected) != 0u;
        _valid = (flags & amethyst::shm::kVtFlagPoseValid) != 0u;

        _pose.vecPosition[0] = slot.pos[0];
        _pose.vecPosition[1] = slot.pos[1];
        _pose.vecPosition[2] = slot.pos[2];

        _pose.qRotation.x = slot.rot[0];
        _pose.qRotation.y = slot.rot[1];
        _pose.qRotation.z = slot.rot[2];
        _pose.qRotation.w = slot.rot[3];

        if ((flags & amethyst::shm::kVtFlagHasVelocity) != 0u)
        {
            _pose.vecVelocity[0] = slot.vel[0];
            _pose.vecVelocity[1] = slot.vel[1];
            _pose.vecVelocity[2] = slot.vel[2];
        }
        else
        {
            _pose.vecVelocity[0] = 0.0;
            _pose.vecVelocity[1] = 0.0;
            _pose.vecVelocity[2] = 0.0;
        }

        if ((flags & amethyst::shm::kVtFlagHasAcceleration) != 0u)
        {
            _pose.vecAcceleration[0] = slot.acc[0];
            _pose.vecAcceleration[1] = slot.acc[1];
            _pose.vecAcceleration[2] = slot.acc[2];
        }
        else
        {
            _pose.vecAcceleration[0] = 0.0;
            _pose.vecAcceleration[1] = 0.0;
            _pose.vecAcceleration[2] = 0.0;
        }

        if ((flags & amethyst::shm::kVtFlagHasAngVelocity) != 0u)
        {
            _pose.vecAngularVelocity[0] = slot.angVel[0];
            _pose.vecAngularVelocity[1] = slot.angVel[1];
            _pose.vecAngularVelocity[2] = slot.angVel[2];
        }
        else
        {
            _pose.vecAngularVelocity[0] = 0.0;
            _pose.vecAngularVelocity[1] = 0.0;
            _pose.vecAngularVelocity[2] = 0.0;
        }

        if ((flags & amethyst::shm::kVtFlagHasAngAccel) != 0u)
        {
            _pose.vecAngularAcceleration[0] = slot.angAcc[0];
            _pose.vecAngularAcceleration[1] = slot.angAcc[1];
            _pose.vecAngularAcceleration[2] = slot.angAcc[2];
        }
        else
        {
            _pose.vecAngularAcceleration[0] = 0.0;
            _pose.vecAngularAcceleration[1] = 0.0;
            _pose.vecAngularAcceleration[2] = 0.0;
        }

        _pose.poseIsValid = _valid;
        _pose.deviceIsConnected = _active;
        _pose.result = _valid ? vr::TrackingResult_Running_OK : vr::TrackingResult_Running_OutOfRange;
    }

    void BodyTracker::apply_controller_input(const amethyst::shm::ShmControllerInputSlot& input)
    {
        if (!_activated || !is_hand())
            return;

        auto* driverInput = vr::VRDriverInput();
        if (driverInput == nullptr)
            return;

        for (uint32_t i = 0; i < 9u; ++i)
        {
            if (_boolHandles[i] != vr::k_ulInvalidInputComponentHandle)
            {
                const bool pressed = (input.boolMask & (1u << i)) != 0u;
                driverInput->UpdateBooleanComponent(_boolHandles[i], pressed, 0.0);
            }
        }

        for (uint32_t i = 0; i < 4u; ++i)
        {
            if (_scalarHandles[i] != vr::k_ulInvalidInputComponentHandle)
            {
                driverInput->UpdateScalarComponent(_scalarHandles[i], input.scalars[i], 0.0);
            }
        }
    }

    void BodyTracker::set_state(const bool connected)
    {
        _active = connected;
        _pose.deviceIsConnected = connected;
        if (!connected)
            _pose.poseIsValid = false;
    }

    bool BodyTracker::spawn()
    {
        if (_added || _serial.empty())
            return _added;

        if (vr::VRServerDriverHost()->TrackedDeviceAdded(
                _serial.c_str(), vr::TrackedDeviceClass_GenericTracker, this))
        {
            _added = true;
            return true;
        }
        return false;
    }

    void BodyTracker::update()
    {
        if (_index != vr::k_unTrackedDeviceIndexInvalid && _activated)
        {
            _pose.poseIsValid = _valid;
            _pose.deviceIsConnected = _active;
            vr::VRServerDriverHost()->TrackedDevicePoseUpdated(_index, _pose, sizeof(_pose));
        }
    }

    void BodyTracker::Deactivate()
    {
        if (_ownedMask != nullptr && _index < amethyst::shm::kMaxOpenVrDevices)
            _ownedMask->fetch_and(~(1ULL << _index), std::memory_order_acq_rel);

        _index = vr::k_unTrackedDeviceIndexInvalid;
        _activated = false;
    }

    void BodyTracker::DebugRequest(const char* request, char* response_buffer, uint32_t response_buffer_size)
    {
        (void)request;
        if (response_buffer != nullptr && response_buffer_size >= 1)
            response_buffer[0] = '\0';
    }

    vr::EVRInitError BodyTracker::Activate(vr::TrackedDeviceIndex_t index)
    {
        _index = index;
        if (_ownedMask != nullptr && _index < amethyst::shm::kMaxOpenVrDevices)
            _ownedMask->fetch_or(1ULL << _index, std::memory_order_acq_rel);

        _props = vr::VRProperties()->TrackedDeviceToPropertyContainer(_index);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_CurrentUniverseId_Uint64, 2);

        uint64_t hapticHandle = 0;
        vr::VRDriverInput()->CreateHapticComponent(_props, "/output/haptic", &hapticHandle);

        if (is_hand())
        {
            const bool isLeft = (_type == Tracker_LeftHand);
            const char* boolPaths[9] = {
                "/input/system/click",
                isLeft ? "/input/x/click" : "/input/a/click",
                isLeft ? "/input/x/touch" : "/input/a/touch",
                isLeft ? "/input/y/click" : "/input/b/click",
                isLeft ? "/input/y/touch" : "/input/b/touch",
                "/input/trigger/touch",
                "/input/grip/touch",
                "/input/joystick/click",
                "/input/joystick/touch"
            };

            for (uint32_t i = 0; i < 9u; ++i)
            {
                vr::VRDriverInput()->CreateBooleanComponent(_props, boolPaths[i], &_boolHandles[i]);
            }

            const char* scalarPaths[4] = {
                "/input/grip/value",
                "/input/trigger/value",
                "/input/joystick/x",
                "/input/joystick/y"
            };
            const vr::EVRScalarUnits scalarUnits[4] = {
                vr::VRScalarUnits_NormalizedOneSided,
                vr::VRScalarUnits_NormalizedOneSided,
                vr::VRScalarUnits_NormalizedTwoSided,
                vr::VRScalarUnits_NormalizedTwoSided
            };

            for (uint32_t i = 0; i < 4u; ++i)
            {
                vr::VRDriverInput()->CreateScalarComponent(
                    _props, scalarPaths[i], &_scalarHandles[i],
                    vr::VRScalarType_Absolute, scalarUnits[i]);
            }
        }

        vr::VRProperties()->SetStringProperty(_props, vr::Prop_TrackingSystemName_String, "amethyst");
        vr::VRProperties()->SetStringProperty(_props, vr::Prop_SerialNumber_String, _serial.c_str());

        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_WillDriftInYaw_Bool, false);
        vr::VRProperties()->SetStringProperty(_props, vr::Prop_ManufacturerName_String, is_hand() ? "Oculus" : "HTC");
        vr::VRProperties()->SetStringProperty(
            _props, vr::Prop_TrackingFirmwareVersion_String,
            "1541800000 RUNNER-WATCHMAN$runner-watchman@runner-watchman 2018-01-01 FPGA 512(2.56/0/0) BL 0 VRC 1541800000 Radio 1518800000");
        vr::VRProperties()->SetStringProperty(
            _props, vr::Prop_HardwareRevision_String, "product 128 rev 2.5.6 lot 2000/0/0 0");

        vr::VRProperties()->SetStringProperty(_props, vr::Prop_ConnectedWirelessDongle_String, "D0000BE000");
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_DeviceIsWireless_Bool, true);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_DeviceIsCharging_Bool, false);
        vr::VRProperties()->SetFloatProperty(_props, vr::Prop_DeviceBatteryPercentage_Float, 1.f);

        vr::HmdMatrix34_t l_transform = {-1.f, 0.f, 0.f, 0.f, 0.f, 0.f, -1.f, 0.f, 0.f, -1.f, 0.f, 0.f};
        vr::VRProperties()->SetProperty(
            _props, vr::Prop_StatusDisplayTransform_Matrix34, &l_transform,
            sizeof(vr::HmdMatrix34_t), vr::k_unHmdMatrix34PropertyTag);

        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_Firmware_UpdateAvailable_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_Firmware_ManualUpdate_Bool, false);
        vr::VRProperties()->SetStringProperty(
            _props, vr::Prop_Firmware_ManualUpdateURL_String,
            "https://developer.valvesoftware.com/wiki/SteamVR/HowTo_Update_Firmware");
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_HardwareRevision_Uint64, 2214720000);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_FirmwareVersion_Uint64, 1541800000);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_FPGAVersion_Uint64, 512);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_VRCVersion_Uint64, 1514800000);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_RadioVersion_Uint64, 1518800000);
        vr::VRProperties()->SetUint64Property(_props, vr::Prop_DongleVersion_Uint64, 8933539758);

        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_DeviceProvidesBatteryStatus_Bool, true);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_DeviceCanPowerOff_Bool, true);
        vr::VRProperties()->SetStringProperty(_props, vr::Prop_Firmware_ProgrammingTarget_String, _serial.c_str());
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_Firmware_ForceUpdateRequired_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_Identifiable_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_Firmware_RemindUpdate_Bool, false);
        vr::VRProperties()->SetInt32Property(_props, vr::Prop_ControllerHandSelectionPriority_Int32, -1);

        switch (_type)
        {
        case Tracker_LeftHand:
            vr::VRProperties()->SetInt32Property(_props, vr::Prop_ControllerRoleHint_Int32, vr::TrackedControllerRole_LeftHand);
            break;
        case Tracker_RightHand:
            vr::VRProperties()->SetInt32Property(_props, vr::Prop_ControllerRoleHint_Int32, vr::TrackedControllerRole_RightHand);
            break;
        default:
            vr::VRProperties()->SetInt32Property(_props, vr::Prop_ControllerRoleHint_Int32, vr::TrackedControllerRole_Invalid);
            break;
        }

        if (is_hand())
        {
            const bool isLeft = (_type == Tracker_LeftHand);
            const char* sideLower = isLeft ? "left" : "right";
            const char* sideTitle = isLeft ? "Left" : "Right";

            vr::VRProperties()->SetInt32Property(_props, vr::Prop_DeviceClass_Int32, vr::TrackedDeviceClass_Controller);
            vr::VRProperties()->SetStringProperty(
                _props, vr::Prop_ModelNumber_String,
                std::format("Miramar ({} Controller)", sideTitle).c_str());
            vr::VRProperties()->SetStringProperty(
                _props, vr::Prop_RenderModelName_String,
                std::format("oculus_quest2_controller_{}", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(
                _props, vr::Prop_RegisteredDeviceType_String,
                std::format("culus/1WMHH000X00000_Controller_{}", sideTitle).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_ControllerType_String, "oculus_touch");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_InputProfilePath_String, "{oculus}/input/touch_profile.json");

            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceReady_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_ready.png", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceOff_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_off.png", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceSearching_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_searching.gif", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceSearchingAlert_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_searching_alert.gif", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceReadyAlert_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_ready_alert.png", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceNotReady_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_not_ready.png", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceStandby_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_standby.png", sideLower).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceAlertLow_String,
                                                  std::format("{{oculus}}/icons/rifts_{}_controller_ready_low.png", sideLower).c_str());
        }
        else
        {
            vr::VRProperties()->SetInt32Property(_props, vr::Prop_DeviceClass_Int32, vr::TrackedDeviceClass_GenericTracker);
            vr::VRProperties()->SetStringProperty(
                _props, vr::Prop_RegisteredDeviceType_String, ("amethyst/vr_tracker/" + _serial).c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_ResourceRoot_String, "htc");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_ModelNumber_String, "Amethyst BodyTracker");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_RenderModelName_String, "{htc}vr_tracker_vive_1_0");

            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceOff_String, "{htc}/icons/tracker_status_off.png");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceSearching_String, "{htc}/icons/tracker_status_searching.gif");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceSearchingAlert_String, "{htc}/icons/tracker_status_searching_alert.gif");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceReady_String, "{htc}/icons/tracker_status_ready.png");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceReadyAlert_String, "{htc}/icons/tracker_status_ready_alert.png");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceNotReady_String, "{htc}/icons/tracker_status_error.png");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceStandby_String, "{htc}/icons/tracker_status_standby.png");
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_NamedIconPathDeviceAlertLow_String, "{htc}/icons/tracker_status_ready_low.png");

            const std::string role_enum_string = ITrackerType_String.at(_type);
            const std::string input_path = "{htc}/input/tracker/" + role_enum_string + "_profile.json";

            vr::VRProperties()->SetStringProperty(_props, vr::Prop_InputProfilePath_String, input_path.c_str());
            vr::VRProperties()->SetStringProperty(_props, vr::Prop_ControllerType_String, role_enum_string.c_str());

            vr::VRSettings()->SetString(
                vr::k_pch_Trackers_Section,
                ("/devices/amethyst/vr_tracker/" + _serial).c_str(),
                ITrackerType_Role_String.at(_type));
        }

        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_HasDisplayComponent_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_HasCameraComponent_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_HasDriverDirectModeComponent_Bool, false);
        vr::VRProperties()->SetBoolProperty(_props, vr::Prop_HasVirtualDisplayComponent_Bool, false);

        _activated = true;
        return vr::VRInitError_None;
    }

    vr::DriverPose_t BodyTracker::GetPose()
    {
        return _pose;
    }
}
