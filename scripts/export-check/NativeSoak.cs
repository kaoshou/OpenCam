// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Media.Capture;
using ScreenRecorder.Media.FFmpeg;
namespace ScreenRecorder.Media.Tests;

public class Stage3Soak
{
    [Fact]
    public async Task ObserveOwnedHelper()
    {
        var helper = Environment.GetEnvironmentVariable("OPENCAM_OBS_HELPER")!;
        var runtime = Environment.GetEnvironmentVariable("OPENCAM_OBS_RUNTIME")!;
        var display = new MonitorInfo(0, "synthetic", new(0, 0, 320, 240), true, 1);
        var dest = Environment.GetEnvironmentVariable("OC_SOAK")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(140));
        for (var j=0;j<2;j++)
        {
            await using var destination = new FileStream(dest+j+".mkv", FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, true);
            await using var engine = new ObsScreenRecorderEngine(helper, runtime, (_,_,_) => display)
                {UseSyntheticCaptureSource = true, OutputStream = destination};
            await engine.StartRecordingAsync("unused",new(){Fps=30, AudioSource=AudioSourceType.SystemAndMicrophone},display.Bounds, deadline.Token);
            var timer=Stopwatch.StartNew();
            int samples=0;
            while(timer.Elapsed.TotalSeconds < (j==0 ? 71 : 4))
            {
                Assert.True(engine.IsRunning);
                var size=engine.HelperResidentBytes;
                Assert.True(size>0);
                if(samples++ % 50 == 0)
                    Console.WriteLine($"OBS run={j} sec={timer.Elapsed.TotalSeconds:F1} frames={engine.CurrentFramesRecorded} helper={size} parent={Environment.WorkingSet} bytes={destination.Length}");
                await Task.Delay(200,deadline.Token);
            }
            await engine.StopRecordingAsync(deadline.Token);
            Assert.Null(engine.HelperResidentBytes);
            Assert.True(destination.Length>4096);
            Console.WriteLine($"OBS stopped run={j} reported={engine.CurrentFramesRecorded} bytes={destination.Length}");
        }
    }
}
