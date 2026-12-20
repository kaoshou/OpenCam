// SPDX-License-Identifier: AGPL-3.0-or-later
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
namespace opencam {
class SourceAudioMeter {
    std::atomic<float> value{0};
    std::atomic<uint64_t> timestamp{0};
public:
    void note(const float *const *channels, size_t count, uint32_t frames, bool muted, uint64_t now) {
        if (!frames) return;
        float maximum = 0;
        if (!muted) for (size_t channel = 0; channel < count; ++channel) if (channels[channel])
            for (uint32_t i = 0; i < frames; ++i) if (std::isfinite(channels[channel][i]))
                maximum = std::max(maximum, std::abs(channels[channel][i]));
        timestamp.store(now);
        if (muted) { value.store(0); return; }
        // Audio callbacks arrive much faster than the monitor polls. Keep the
        // maximum until reported, without locking or allocating on this thread.
        maximum = std::min(maximum, 1.f);
        float prior = value.load();
        while (maximum > prior && !value.compare_exchange_weak(prior, maximum)) {}
    }
    float takePeak() { return value.exchange(0); }
    bool received() const { return timestamp.load() != 0; }
    int64_t ageUs(uint64_t now) const { auto at = timestamp.load(); return !at ? -1 : now < at ? 0 : static_cast<int64_t>((now-at)/1000); }
};
}
