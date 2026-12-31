#pragma once

#include "ShmProtocol.h"

#include <atomic>
#include <cstdint>
#include <map>
#include <string>
#include <openvr_driver.h>

namespace amethyst::driver::implementation
{
    enum ITrackerType : int
    {
        Tracker_Handed = 0,
        Tracker_LeftFoot = 1,
        Tracker_RightFoot = 2,
        Tracker_LeftShoulder = 3,
        Tracker_RightShoulder = 4,
        Tracker_LeftElbow = 5,
        Tracker_RightElbow = 6,
        Tracker_LeftKnee = 7,
        Tracker_RightKnee = 8,
        Tracker_Waist = 9,
        Tracker_Chest = 10,
        Tracker_Camera = 11,
        Tracker_Keyboard = 12,
        Tracker_Head = 13,
        Tracker_LeftHand = 14,
        Tracker_RightHand = 15
    };

    inline const std::map<ITrackerType, const char*> ITrackerType_String{
        {Tracker_Handed, "vive_tracker_handed"},
        {Tracker_LeftFoot, "vive_tracker_left_foot"},
        {Tracker_RightFoot, "vive_tracker_right_foot"},
        {Tracker_LeftShoulder, "vive_tracker_left_Shoulder"},
        {Tracker_RightShoulder, "vive_tracker_right_shoulder"},
        {Tracker_LeftElbow, "vive_tracker_left_elbow"},
        {Tracker_RightElbow, "vive_tracker_right_elbow"},
        {Tracker_LeftKnee, "vive_tracker_left_knee"},
        {Tracker_RightKnee, "vive_tracker_right_knee"},
        {Tracker_Waist, "vive_tracker_waist"},
        {Tracker_Chest, "vive_tracker_chest"},
        {Tracker_Camera, "vive_tracker_camera"},
        {Tracker_Keyboard, "vive_tracker_keyboard"},
        {Tracker_LeftHand, "vive_tracker_left_hand"},
        {Tracker_RightHand, "vive_tracker_right_hand"}
    };

    inline const std::map<ITrackerType, const char*> ITrackerType_Role_String{
        {Tracker_Handed, "TrackerRole_Handed"},
        {Tracker_LeftFoot, "TrackerRole_LeftFoot"},
        {Tracker_RightFoot, "TrackerRole_RightFoot"},
        {Tracker_LeftShoulder, "TrackerRole_LeftShoulder"},
        {Tracker_RightShoulder, "TrackerRole_RightShoulder"},
        {Tracker_LeftElbow, "TrackerRole_LeftElbow"},
        {Tracker_RightElbow, "TrackerRole_RightElbow"},
        {Tracker_LeftKnee, "TrackerRole_LeftKnee"},
        {Tracker_RightKnee, "TrackerRole_RightKnee"},
        {Tracker_Waist, "TrackerRole_Waist"},
        {Tracker_Chest, "TrackerRole_Chest"},
        {Tracker_Camera, "TrackerRole_Camera"},
        {Tracker_Keyboard, "TrackerRole_Keyboard"},
        {Tracker_LeftHand, "TrackerRole_LeftHand"},
        {Tracker_RightHand, "TrackerRole_RightHand"}
    };

    inline const std::map<ITrackerType, const char*> ITrackerType_Role_Serial{
        {Tracker_Handed, "AME-HANDED"},
        {Tracker_LeftFoot, "AME-LFOOT"},
        {Tracker_RightFoot, "AME-RFOOT"},
        {Tracker_LeftShoulder, "AME-LSHOULDER"},
        {Tracker_RightShoulder, "AME-RSHOULDER"},
        {Tracker_LeftElbow, "AME-LELBOW"},
        {Tracker_RightElbow, "AME-RELBOW"},
        {Tracker_LeftKnee, "AME-LKNEE"},
        {Tracker_RightKnee, "AME-RKNEE"},
        {Tracker_Waist, "AME-WAIST"},
        {Tracker_Chest, "AME-CHEST"},
        {Tracker_Camera, "AME-CAMERA"},
        {Tracker_Keyboard, "AME-KEYBOARD"},
        {Tracker_LeftHand, "AME-LHAND"},
        {Tracker_RightHand, "AME-RHAND"}
    };

    class BodyTracker : public vr::ITrackedDeviceServerDriver
    {
    public:
        explicit BodyTracker(
            const std::string& serial = "AME-INVALID",
            ITrackerType role = Tracker_Handed,
            std::atomic<uint64_t>* ownedMask = nullptr);
        virtual ~BodyTracker() = default;

        [[nodiscard]] std::string get_serial() const { return _serial; }
        [[nodiscard]] vr::TrackedDeviceIndex_t get_index() const { return _index; }
        [[nodiscard]] ITrackerType get_role() const { return _type; }
        [[nodiscard]] bool is_added() const { return _added; }
        [[nodiscard]] bool is_active() const { return _active; }
        [[nodiscard]] bool is_activated() const { return _activated; }
        [[nodiscard]] bool is_hand() const { return _type == Tracker_LeftHand || _type == Tracker_RightHand; }

        void set_owned_mask(std::atomic<uint64_t>* ownedMask) { _ownedMask = ownedMask; }

        // Called exclusively on SteamVR's RunFrame() thread
        void apply_shm_slot(const amethyst::shm::ShmVirtualTrackerSlot& slot, bool hostAlive);
        void apply_controller_input(const amethyst::shm::ShmControllerInputSlot& input);
        void set_state(bool connected);
        bool spawn();
        void update();

        vr::EVRInitError Activate(vr::TrackedDeviceIndex_t index) override;
        void Deactivate() override;
        void DebugRequest(const char* request, char* response_buffer, uint32_t response_buffer_size) override;
        void EnterStandby() override {}
        void* GetComponent(const char* component) override { return nullptr; }
        vr::DriverPose_t GetPose() override;

    private:
        bool _added = false;
        bool _active = false;
        bool _valid = false;
        bool _activated = false;

        vr::TrackedDeviceIndex_t _index = vr::k_unTrackedDeviceIndexInvalid;
        vr::DriverPose_t _pose{};
        vr::PropertyContainerHandle_t _props = vr::k_ulInvalidPropertyContainer;

        std::string _serial;
        ITrackerType _type = Tracker_Handed;
        std::atomic<uint64_t>* _ownedMask = nullptr;

        // 9 boolean component handles + 4 scalar component handles for emulated hands
        vr::VRInputComponentHandle_t _boolHandles[9]{};
        vr::VRInputComponentHandle_t _scalarHandles[4]{};
    };
}
