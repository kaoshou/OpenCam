from pathlib import Path
p=Path('tests/ScreenRecorder.Media.Tests/ProjectFrameIpcTests.cs')
a=p.read_text()
a=a.replace('"-preset", "ultrafast", path]);','''"-preset", "ultrafast", path + ".seed.mkv"]);
            await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-stream_loop", "74", "-i", path+".seed.mkv", "-c", "copy", path]);
            File.Delete(path+".seed.mkv");''')
a=a.replace('0, 10000)', '0, 750000)').replace('OutPts = 10000 ','OutPts = 750000 ').replace('Assert.Equal(20 * TimeSpan.TicksPerSecond','Assert.Equal(1500 * TimeSpan.TicksPerSecond')
a=a[:a.index('        async Task Check(int seconds')] + '''
        var sw=System.Diagnostics.Stopwatch.StartNew();
        int displayed = 0;
        long previous=-1, first=-1;
        vm.BeginPreviewScrub();
        // Simulate the editor timer, moving through both clips without pausing.
        for(int i=0;i<100;i++)
        {
            var seconds=2+(reverse ? 99-i : i)*15;
            vm.Seek(seconds*TimeSpan.TicksPerSecond);
            await vm.PollPreviewAsync();
            if(vm.PreviewFrame is { Rgba: { } pixels } frame && frame.TimelineTicks!=previous)
            {
                previous=frame.TimelineTicks;
                if(first<0)first=sw.ElapsedMilliseconds;
                displayed++;
                var at=previous / TimeSpan.TicksPerSecond;
                Assert.Equal(360,frame.PixelHeight);
                Assert.Equal(vm.Clips[(int)(at/750)].Id,frame.ClipId);
                Assert.True(pixels[at%10<5?2:0]>225);
            }
            await Task.Delay(33);
        }
        var ms=sw.ElapsedMilliseconds;
        vm.Seek(747 * TimeSpan.TicksPerSecond);
        await vm.EndPreviewScrubAsync();
        for(int i=0;i<250;i++)
        {
            await vm.PollPreviewAsync();
            if(vm.PreviewFrame is {PixelHeight:720} final && final.TimelineTicks==vm.PlayheadTicks)break;
            await Task.Delay(33);
        }
        Assert.Equal(720,vm.PreviewFrame!.PixelHeight);
        Assert.Equal(vm.PlayheadTicks,vm.PreviewFrame.TimelineTicks);
        Assert.True(vm.PreviewFrame.Rgba![0]>225);
        Console.WriteLine($"DRAG reverse={reverse} ticks=100 elapsedMs={ms} displayed={displayed} firstMs={first} settledMs={sw.ElapsedMilliseconds-ms}");
    }

''' + a[a.index('    [Fact]\n    public async Task ProjectFrame_ContinuousScrub'):]
p.write_text(a)
