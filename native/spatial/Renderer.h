#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstddef>

// Latest pose wins. Shared pose and counters only, no PCM or pointers in IPC.
struct alignas(8) PosePage {
    int64_t stamp; // QPC for tracked, -QPC for fixed, -1 publishing, 0 bypass
    float yaw;
    float speed;
    int64_t callback;
    int64_t processed;
    int64_t ageTicks;
    int64_t lastPose;
    int64_t updates;
    int64_t ageSum;
    uint32_t initialized;
    float verticalSpeed;
    uint32_t locked;
    uint32_t audibleFrames;
    uint32_t format;
    float elevation;
    int64_t frames;
};
static_assert(sizeof(PosePage) == 96);
static_assert(offsetof(PosePage,verticalSpeed)==68 && offsetof(PosePage,audibleFrames)==76 && offsetof(PosePage,elevation)==84);

// Estimate the angle at playback without extending small, noisy motions.
// The measured mixer-to-bud delay is ~236 ms on the trial endpoint. Even
// there, predicting that entire interval overshoots on sudden stops.
class YawPredictor {
    int64_t previous{};
    float history{}, lead{};
public:
    float offset(int64_t stamp, float velocity, float age, int64_t frequency) noexcept {
        if (stamp != previous) {
            float dt = float(stamp - previous) / float(frequency);
            if (!previous || dt <= 0 || dt > .100f || history * velocity <= 0)
                history = velocity;
            float speed = std::abs(velocity), prior = std::abs(history);
            float brake = std::clamp((prior - speed) / (.05f + .28f * prior), 0.f, 1.f);
            float turn = std::clamp((speed - .22f) / .48f, 0.f, 1.f);
            // Do not extrapolate independently by half a radian on each
            // axis. Match the digital crossing, then leave transport latency
            // out of the angular model.
            lead = .043f + .048f * turn * (1 - brake) - .021f * brake;
            if (history != velocity)
                history += (velocity - history) * (1 - std::exp(-dt / .055f));
            previous = stamp;
        }
        return std::clamp(velocity * (lead + std::min(age, .03f)), -.25f, .25f);
    }
};

