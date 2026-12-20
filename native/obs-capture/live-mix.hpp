// SPDX-License-Identifier: AGPL-3.0-or-later
#pragma once
#include <obs.h>
#include <charconv>
#include <cmath>
#include <string>

// Owned by the capture control loop. A command carries a complete snapshot,
// never a toggle. The parent waits for readback in the next progress report.
struct LiveMixControl {
    obs_source_t *mic, *system;
    int revision = 0;
    bool consume(const std::string &line) {
        if (line.compare(0, 4, "MIX ") != 0) return false;
        const char *next = line.data() + 4, *end = line.data() + line.size();
        int values[5]{};
        for (int i = 0; i < 5; ++i) {
            auto result = std::from_chars(next, end, values[i]);
            if (result.ec != std::errc() || values[i] < 0) return false;
            next = result.ptr;
            if (i < 4 && (next == end || *next++ != ' ')) return false;
        }
        if (next != end || values[1] > 100 || values[2] > 100 || values[3] > 1 || values[4] > 1)
            return false;
        if (values[0] <= revision) return true;
        auto apply = [](obs_source_t *source, int volume, bool muted) {
            if (!source) return;
            if (muted) obs_source_set_muted(source, true);
            obs_source_set_volume(source, volume / 100.0f);
            if (!muted) obs_source_set_muted(source, false);
        };
        apply(mic, values[1], values[3] != 0);
        apply(system, values[2], values[4] != 0);
        revision = values[0];
        return true;
    }
    std::string report(uint64_t packets) const {
        auto gain = [](obs_source_t *src) { return std::to_string(src ? std::lround(obs_source_get_volume(src)*100) : 0); };
        auto muted = [](obs_source_t *src) { return src && obs_source_muted(src) ? "true" : "false"; };
        return ",\"mixRev\":" + std::to_string(revision) + ",\"audioPackets\":" + std::to_string(packets)
            + ",\"micGain\":" + gain(mic) + ",\"systemGain\":" + gain(system)
            + ",\"micMuted\":" + muted(mic) + ",\"systemMuted\":" + muted(system);
    }
};
