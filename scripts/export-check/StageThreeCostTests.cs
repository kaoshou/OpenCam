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
    sealed class Sink3 : IProjectAudioOutput {
        public long Samples;
        public long PositionSamples=>Interlocked.Read(ref Samples);
        public Task StartAsync(CancellationToken ct)=>Task.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> pcm,CancellationToken ct){Interlocked.Add(ref Samples,pcm.Length/8);return Task.CompletedTask;}
        public Task CompleteAsync(CancellationToken ct)=>Task.CompletedTask;
        public Task StopAsync(CancellationToken ct)=>Task.CompletedTask;
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    [Fact]
    public async Task StageThreeCost()
    {
        await using var scope = new RecordingScope();
        var store=new JsonProjectStore();
        string manifest;
        var sw=Stopwatch.StartNew();
        var ffmpeg=FFmpegDiscovery.FindFFmpegExecutable()!;
        IProjectMediaProcess Native()=>OperatingSystem.IsWindows()?new ScreenRecorder.Platform.Windows.WindowsProjectMediaProcess(ffmpeg):new ScreenRecorder.Platform.macOS.MacProjectMediaProcess(ffmpeg);
        var input=Environment.GetEnvironmentVariable("OC_COURSE")!;
        var result=Environment.GetEnvironmentVariable("OC_RESULT")!;
        var sum=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input)));
        foreach(int n in new[]{1,12}) {
            await using var owner=await store.CreateAsync(scope.Configuration.OutputDirectory,"Cost"+n);
            var sources=Enumerable.Range(0,n).Select(i=>new ProjectSource{Id=Guid.NewGuid(),SessionId="a",RelativePath=$"sources/test{i}.mkv",FileSize=new FileInfo(input).Length,Sha256=sum,Width=640,Height=360,VideoCodec="h264",AudioCodec="aac",Timing=new(new(1,1000),0,320000)}).ToArray();
            var paths=sources.Select(s=>Path.Combine(owner.ProjectDirectory,s.RelativePath)).ToArray();
            foreach(var path in paths)File.Copy(input,path);
            var project=owner.Current with {Revision=1,Canvas=new(640,360,new(20,1)),Sessions=["a"],Sources=[..sources],Clips=[..Enumerable.Range(0,12).Select(i=>new ProjectClip{Id=Guid.NewGuid(),Name=$"c{i}",SourceId=sources[i%n].Id,InPts=i*3200,OutPts=i*3200+1600})]};
            await owner.SaveAsync(project,0);
            var dest=Directory.CreateDirectory(Path.Combine(scope.Configuration.OutputDirectory,"export"+n)).FullName;
            for(int k=0;k<3;k++){
                sw.Restart();
                var export=await new ProjectFfmpegExporter(Native()).ExportAsync(owner,project,dest,Guid.NewGuid(),new Progress<double>(),default);
                Assert.True(export.Success,export.Error);
                Console.WriteLine($"COST export files={n} ms={sw.ElapsedMilliseconds}");
                File.Copy(export.FinalPath!,result+n+"-"+k+".mp4");
            }
            if(n==1)for(int k=0;k<3;k++){
                var sink=new Sink3();
                var decoder=new ProjectPreviewDecoder(()=>(IProjectStreamingMediaProcess)Native(),()=>sink);
                int count=0;long first=0,prev=0,last=-1,max=0;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sw.Restart();
                await decoder.PlayConfiguredAsync(project,0,new(new(320,180)),(id,ct)=>Task.FromResult(File.OpenRead(paths[0])),f=>{
                    long now=sw.ElapsedMilliseconds;
                    if(count==0)first=now;else if(count%32==0)max=Math.Max(max,now-prev);
                    Assert.True(f.TimelineTicks>last);last=f.TimelineTicks;prev=now;hash.AppendData(f.Rgba);count++;return Task.CompletedTask;},_=>{},default);
                Console.WriteLine($"COST play ms={sw.ElapsedMilliseconds} first={first} worstcut={max} frames={count} samples={sink.Samples} rgba={Convert.ToHexString(hash.GetHashAndReset())}");
                Assert.Equal(384,count);Assert.Equal(921600,sink.Samples);
            }
            foreach(var path in paths)Assert.Equal(sum,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        }
        await using(var owner=await store.CreateAsync(scope.Configuration.OutputDirectory,"Large")){
            manifest=Path.Combine(owner.ProjectDirectory,"project.opencam");
            var s=new ProjectSource{Id=Guid.NewGuid(),SessionId="a",RelativePath="sources/long.mkv",FileSize=new FileInfo(input).Length,Sha256=sum,Width=640,Height=360,VideoCodec="h264",AudioCodec="aac",Timing=new(new(1,1000),0,320000)};
            File.Copy(input,Path.Combine(owner.ProjectDirectory,s.RelativePath));
            await owner.SaveAsync(owner.Current with {Revision=1,Canvas=new(640,360,new(20,1)),Sessions=["a"],Sources=[s],Clips=[..Enumerable.Range(0,2000).Select(i=>new ProjectClip{Id=Guid.NewGuid(),Name=$"c{i}",SourceId=s.Id,OutPts=1600})]},0);
        }
        for(int i=0;i<3;i++){
            await using var coordinator=new ProjectRecordingCoordinator(scope.Recorder,store,new ProjectProbeStub());
            var dispatcher=new ProjectIpcDispatcher(coordinator);
            var client=new ProjectClient((cmd,req,ct)=>dispatcher.DispatchAsync(new(){MessageType=cmd,PayloadJson=JsonSerializer.Serialize(req)}));
            var vm=new ProjectWorkspaceViewModel(client);int notices=0;vm.Clips.CollectionChanged+=(_,_)=>notices++;
            var allocated=GC.GetTotalAllocatedBytes(true);sw.Restart();
            await vm.OpenAsync(manifest);
            Console.WriteLine($"COST open ms={sw.ElapsedMilliseconds} clips={vm.Clips.Count} notices={notices} bytes={GC.GetTotalAllocatedBytes(true)-allocated}");
            Assert.Equal(2000,vm.Clips.Count);
        }
        Assert.True((await scope.Recorder.StartRecordingAsync(scope.Configuration)).Success);
        for(int i=1;i<12;i++){Assert.True((await scope.Recorder.PauseRecordingAsync()).Success);Assert.True((await scope.Recorder.ResumeRecordingAsync()).Success);}
        var size=scope.Recorder.GetTelemetry().CurrentFileSizeBytes;
        for(int k=0;k<3;k++){
            var a=GC.GetTotalAllocatedBytes(true);sw.Restart();
            for(int i=0;i<1000;i++)Assert.Equal(size,scope.Recorder.GetTelemetry().CurrentFileSizeBytes);
            Console.WriteLine($"COST telemetry ms={sw.Elapsed.TotalMilliseconds:F2} bytes={GC.GetTotalAllocatedBytes(true)-a} size={size}");
        }
        Assert.True((await scope.Recorder.StopRecordingAsync()).Success);
    }
}
