// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Recorder.Services;
using ScreenRecorder.UI.Projects;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Fact]
    public async Task EditorStageTwoCost()
    {
        await using var scope = new RecordingScope();
        var store = new JsonProjectStore();
        string manifest;
        await using (var owner = await store.CreateAsync(scope.Configuration.OutputDirectory, "Cost"))
        {
            manifest = Path.Combine(owner.ProjectDirectory, "project.opencam");
            const string relative="sources/test.mkv";
            var data=new byte[4096];
            await File.WriteAllBytesAsync(Path.Combine(owner.ProjectDirectory,relative),data);
            var source=new ProjectSource {Id=Guid.NewGuid(),SessionId="a",RelativePath=relative,Width=320,Height=240,
                VideoCodec="h264",FileSize=data.Length,Sha256=Convert.ToHexString(SHA256.HashData(data)),Timing=new(new(1,1000),0,1000)};
            await owner.SaveAsync(owner.Current with {Revision=1,Canvas=new(320,240,new(20,1)), Sessions=["a"],Sources=[source],
                Clips=[..Enumerable.Range(0,600).Select(i=>new ProjectClip {Id=Guid.NewGuid(),SourceId=source.Id,Name=$"clip{i}",OutPts=1000})]},0);
        }
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder,store,new ProjectProbeStub());
        var fake=new ScrubStillStub();
        await using var frames=new ProjectFrameService(coordinator,fake);
        var dispatcher=new ProjectIpcDispatcher(coordinator,frames:frames);
        var client=new ProjectClient((cmd,req,ct)=>dispatcher.DispatchAsync(new(){MessageType=cmd,PayloadJson=JsonSerializer.Serialize(req)}),
            (req,ct)=>dispatcher.DispatchMediaAsync(new(){MessageType="GetProjectFrame",PayloadJson=JsonSerializer.Serialize(req)}));
        Assert.True((await coordinator.OpenAsync(manifest)).Success);
        var p=coordinator.Current!;
        async Task Hit(int i)
        {
            var ticks=5990000000L+i*500000L;
            var req=new ProjectRequest {ProjectId=p.ProjectId,ExpectedRevision=p.Revision,TimelineTicks=ticks,PreviewQuality=ProjectPreviewQuality.P360,Scrubbing=true};
            for(int n=0;n<50;++n) {
                var r=await client.SendAsync("GetProjectFrame",req);
                Assert.True(r.Success,r.Error);
                if(r.Frame is {HasValidPixels:true} f) {Assert.Equal(ticks,f.TimelineTicks);Assert.Equal(p.Clips[^1].Id,f.ClipId);return;}
                await Task.Delay(5);
            }
            Assert.Fail("No frame");
        }
        for(int i=0;i<25;i++) await Hit(i%6);
        var sw=new Stopwatch();
        for(int trial=0;trial<3;trial++)
        {
            var start=GC.GetTotalAllocatedBytes(true);
            sw.Restart();
            for(int i=0;i<240;i++)await Hit(i%6);
            Console.WriteLine($"COST trial={trial} hits=240 ms={sw.Elapsed.TotalMilliseconds:F1} bytes={GC.GetTotalAllocatedBytes(true)-start} decodes={fake.Runs}");
        }
        Assert.Equal(6,fake.Runs);
        var ffmpeg=FFmpegDiscovery.FindFFmpegExecutable()!;
        IProjectMediaProcess native=OperatingSystem.IsWindows()?new ScreenRecorder.Platform.Windows.WindowsProjectMediaProcess(ffmpeg):new ScreenRecorder.Platform.macOS.MacProjectMediaProcess(ffmpeg);
        foreach(var audio in new[]{false,true}) {
            await using var input=File.OpenRead(Environment.GetEnvironmentVariable(audio?"OC_SOUND":"OC_SILENT")!);
            var count=new CountProcess(native);
            var start=GC.GetTotalAllocatedBytes(true);
            sw.Restart();
            var waveform=await new ProjectWaveformReader(count).ReadAsync(input,0,3600000,new(1,1000),audio,256,default);
            var ms=sw.ElapsedMilliseconds;
            Assert.Equal(172800000,waveform.SampleCount);
            Assert.Equal(!audio,waveform.IsSilent);
            Console.WriteLine($"WAVE audio={audio} ms={ms} bytes={GC.GetTotalAllocatedBytes(true)-start} processes={count.Runs} min={waveform.Buckets.Min(x=>x.Minimum)} max={waveform.Buckets.Max(x=>x.Maximum)}");
            File.WriteAllText(Environment.GetEnvironmentVariable("OC_OUT")+$"-{audio}.json",JsonSerializer.Serialize(waveform));
        }
    }
    private sealed class CountProcess(IProjectMediaProcess native):IProjectMediaProcess,IProjectStreamingMediaProcess
    {
        public int Runs;
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job,IReadOnlyList<FileStream> inputs,FileStream? output,CancellationToken ct)
        {Runs++;return native.RunAsync(job,inputs,output,ct);}
        public Task RunStreamingAsync(ProjectMediaJob job,FileStream input,Func<Stream,CancellationToken,Task> consume,CancellationToken ct)
        {Runs++;return ((IProjectStreamingMediaProcess)native).RunStreamingAsync(job,input,consume,ct);}
    }
}
