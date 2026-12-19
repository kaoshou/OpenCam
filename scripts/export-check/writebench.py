from pathlib import Path
import sys
d=Path(sys.argv[1])/'tests/ScreenRecorder.Media.Tests'
a=(d/'ProjectFrameIpcTests.cs').read_text()
t=a[:a.index('    [',a.index('public partial class'))] if False else a[:a.index('    [NativeMediaTheory]\n    [InlineData(false)]\n    [InlineData(true)]\n    public async Task ProjectFrame_DecodesLive')]
t=t[:t.index('{',t.index('public partial class'))+1]
t+='\n    [Fact]\n    public async Task LongEditorScrubMeasurement()\n'+a[a.index('    {',a.index('public async Task ProjectFrame_DecodesLive')):a.index('            await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-f", "lavfi"',a.index('public async Task ProjectFrame_DecodesLive'))]
t+='''            File.Copy(Environment.GetEnvironmentVariable("OC_LONG_SOURCE")!,path);
            await using var file=File.OpenRead(path);
'''+a[a.index('            var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "seek"'):a.index('        async Task Check(int seconds')]
t=t.replace('SHA256.HashData(await File.ReadAllBytesAsync(path))','await SHA256.HashDataAsync(file)').replace('10000','1800000').replace('Assert.Equal(20 *','Assert.Equal(3600 *')
t+='''
        async Task Settle(long target)
        {
            for (int i=0;i<300;i++) {
                await vm.PollPreviewAsync();
                if (vm.PreviewFrame is {PixelHeight:720} frame && frame.TimelineTicks==target) {
                    Assert.True(frame.Rgba![target/TimeSpan.TicksPerSecond%10<5?2:0]>180);return;
                }
                await Task.Delay(33);
            }
            Assert.Fail("did not settle "+vm.Error);
        }
        var cold=System.Diagnostics.Stopwatch.StartNew();
        await Settle(0);
        Console.WriteLine($"COLD ms={cold.ElapsedMilliseconds}");
        foreach(var mode in new[]{"forward","reverse","near","rewind","repeat"})
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            int displayed=0;long first=-1,previous=-1;
            vm.BeginPreviewScrub();
            int steps=mode=="repeat"?60:100;
            for(int i=0;i<steps;i++) {
                long ms=mode switch {
                    "forward"=>2000+i*36000L, "reverse"=>2000+(99-i)*36000L,
                    "near"=>902000+i*50L, "rewind"=>902000+(99-i)*50L, _=>122000+i%6*12000L
                };
                vm.Seek(ms*TimeSpan.TicksPerMillisecond);
                await vm.PollPreviewAsync();
                if(vm.PreviewFrame is {PixelHeight:360,Rgba:{} pixels} frame && frame.TimelineTicks!=previous) {
                    if(first<0)first=sw.ElapsedMilliseconds;
                    previous=frame.TimelineTicks;
                    var sec=previous/TimeSpan.TicksPerSecond;
                    Assert.Equal(vm.Clips[(int)(sec/1800)].Id,frame.ClipId);
                    Assert.True(pixels[sec%10<5?2:0]>180,$"wrong pixels {mode} {previous}");
                    displayed++;
                }
                await Task.Delay(33);
            }
            var held=sw.ElapsedMilliseconds;
            var target=vm.PlayheadTicks;
            await vm.EndPreviewScrubAsync();
            await Settle(target);
            Console.WriteLine($"DRAG {mode} steps={steps} heldMs={held} displayed={displayed} firstMs={first} settledMs={sw.ElapsedMilliseconds-held}");
        }
    }
}
'''
(d/'LongEditorScrubMeasurement.cs').write_text(t)
