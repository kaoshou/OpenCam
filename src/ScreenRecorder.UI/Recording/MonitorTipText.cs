// SPDX-License-Identifier: AGPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;

namespace ScreenRecorder.UI.Recording;

internal sealed class MonitorTipText : TextBlock
{
    protected override Size MeasureOverride(Size availableSize)
    {
        // A native popup rounds its client width to pixels. Leave room for that
        // rounding so the last word isn't pushed onto an unmeasured second line.
        const double allowance = 1;
        var measured = base.MeasureOverride(new Size(Math.Max(0, availableSize.Width - allowance), availableSize.Height));
        return new Size(Math.Min(availableSize.Width, measured.Width + allowance), measured.Height);
    }
}
