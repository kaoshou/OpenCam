# SPDX-License-Identifier: AGPL-3.0-or-later
"""Check the capture against known test material and the live monitor coordinates."""
import pathlib
import statistics
import subprocess
import sys
import imageio_ffmpeg

folder = pathlib.Path(sys.argv[1])
ffmpeg = imageio_ffmpeg.get_ffmpeg_exe()
video = str(folder / "monitor.mp4")
subprocess.run([ffmpeg, "-v", "error", "-xerror", "-i", video, "-f", "null", "-"], check=True)
x, y = map(int, (folder / "button-position.txt").read_text().split())
assert 8 <= x < 792 and 8 <= y < 212, (x, y)
frames = []
for when in ("0.7", "-0.4"):
    offset = "-sseof" if when.startswith("-") else "-ss"
    pixels = subprocess.check_output([ffmpeg, "-v", "error", offset, when, "-i", video,
                                      "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-"])
    assert len(pixels) == 800 * 220 * 3
    def sample(left, top):
        return [int(statistics.median(pixels[((top+j)*800+left+i)*3+c]
                     for j in range(-6, 7) for i in range(-6, 7))) for c in range(3)]
    frames.append((sample(400, 180), sample(x, y)))
background, button = zip(*frames)
assert min(background[0]) > 220 and background[1][1] > 210 and background[1][0] < 40, frames
visible = all(max(rgb) < 180 for rgb in button)
excluded = all(max(abs(a-b) for a, b in zip(outside, inside)) < 25 for outside, inside in frames)
assert visible or excluded, frames
print("Monitor in MP4:", "visible" if visible else "excluded", frames, flush=True)
if sys.platform.startswith("linux"):
    assert visible, "Expected the X11 desktop to include the monitor"
else:
    assert excluded, "Expected Windows Graphics Capture to exclude the monitor"
