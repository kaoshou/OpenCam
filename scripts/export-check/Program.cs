using System.Diagnostics;
using System.Security.Cryptography;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Platform.Windows;
using ScreenRecorder.Recorder.Services;
using Serilog;

Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new Sink()).CreateLogger();
var root = Directory.CreateTempSubdirectory("OpenCam-Benchmark-").FullName;
Console.WriteLine(root);
var process = new WindowsProjectMediaProcess(ScreenRecorder.Media.FFmpeg.FFmpegDiscovery.FindFFmpegExecutable()!);
await using var owner = await new JsonProjectStore().CreateAsync(root, "Bench");
var parts = new List<ProjectSource>();
var clips = new List<ProjectClip>();
foreach (var name in args)
{
    var relative = $"sources/{parts.Count}.mkv";
    var path = Path.Combine(owner.ProjectDirectory, relative);
    File.Copy(name,path);
    await using var file = File.OpenRead(path);
    var evidence = await ProjectPacketInspector.InspectAsync(process, file, default);
    var v = evidence.Video;
    Console.WriteLine($"video={v.StartSeconds}..{v.EndSeconds} audio={evidence.Audio?.StartSeconds}..{evidence.Audio?.EndSeconds} frames={v.PacketCount}");
    file.Position = 0;
    var source = new ProjectSource { Id = Guid.NewGuid(), SessionId = "s", RelativePath = relative,
        Width = v.Width, Height = v.Height, VideoCodec = "h264", AudioCodec = evidence.Audio?.Codec, FileSize = file.Length,
        Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file)),
        Timing = new(v.TimeBase, v.FirstPts, v.EndPts - v.FirstPts) };
    parts.Add(source);
    clips.Add(new() { Id = Guid.NewGuid(), SourceId = source.Id, Name = "Test", InPts = v.FirstPts, OutPts = v.EndPts });
}
var snapshot = owner.Current with { Revision = 1, Canvas = new(parts[0].Width, parts[0].Height, new(20,1)), Sessions = ["s"], Sources = [..parts], Clips = [..clips] };
await owner.SaveAsync(snapshot, 0);
Console.WriteLine($"CPU={Environment.ProcessorCount} OS={Environment.OSVersion} Tool={ScreenRecorder.Media.FFmpeg.FFmpegDiscovery.FindFFmpegExecutable()}");
var result = await new ProjectFfmpegExporter(process).ExportAsync(owner, snapshot, root, Guid.NewGuid(), new InlineProgress(), default);
if (!result.Success) throw new InvalidDataException(result.Error);
Console.WriteLine($"RESULT={result.FinalPath}");
sealed class InlineProgress : IProgress<double> { public void Report(double value) {} }
sealed class Sink : Serilog.Core.ILogEventSink
{
    public void Emit(Serilog.Events.LogEvent entry) => Console.WriteLine(entry.RenderMessage());
}
