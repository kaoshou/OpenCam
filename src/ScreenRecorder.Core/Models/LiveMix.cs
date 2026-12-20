// SPDX-License-Identifier: AGPL-3.0-or-later
namespace ScreenRecorder.Core.Models;

// Session-only mix state. Never use the transient mute flags as startup preferences.
public sealed record LiveMix(Guid Segment, int Revision, int Mic, int System, bool MicMuted, bool SystemMuted)
{
    public bool ValidFor(Guid segment, int previous) => Segment != Guid.Empty && segment == Segment &&
        Revision > previous && Mic is >= 0 and <= 100 && System is >= 0 and <= 100;

    public string Command() => FormattableString.Invariant(
        $"MIX {Revision} {Mic} {System} {(MicMuted ? 1 : 0)} {(SystemMuted ? 1 : 0)}");
}

// Describe only the missing evidence, never infer a device or disk failure.
public enum OutputIssue { None, Progress, Video, Audio, File }

public sealed record LiveMixStatus(LiveMix Mix, bool HasMic, bool HasSystem, bool Writing,
    bool MicFresh, bool SystemFresh, long Frames, long AudioPackets, long WrittenBytes, bool RecoverySilence = false)
{
    public OutputIssue Issue { get; init; }
}
