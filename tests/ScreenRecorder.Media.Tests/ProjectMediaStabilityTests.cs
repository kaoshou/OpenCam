// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Media.Projects;
using ScreenRecorder.Media.FFmpeg;
using ScreenRecorder.Recorder.Services;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Fact]
    public async Task ProjectWaveform_NoTrackNeedsNoPcmAndPreservesFractionalDuration()
    {
        var process = new WaveStreamStub();
        var reader = new ProjectWaveformReader(process);
        await using var input = File.OpenRead(typeof(ProjectWaveformReader).Assembly.Location);
        var data = await reader.ReadAsync(input, 3, 108004, new(1, 30), false, 256, default);
        Assert.False(data.HasAudio);
        Assert.True(data.IsSilent);
        Assert.Equal(172801600, data.SampleCount);
        Assert.Equal(256, data.Buckets.Length);
        Assert.All(data.Buckets, b => Assert.Equal(new ProjectWaveformBucket(0, 0, 0), b));
        Assert.Equal(0, process.Streams);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectWaveform_StreamsPastThirtySecondsAndRejectsTruncation(bool truncated)
    {
        await using var input = File.OpenRead(typeof(ProjectWaveformReader).Assembly.Location);
        var process = new WaveStreamStub { Truncate = truncated };
        var reader = new ProjectWaveformReader(process);
        var work = reader.ReadAsync(input, 2000, 62000, new(1, 1000), true, 60, default);
        if (truncated) await Assert.ThrowsAnyAsync<InvalidDataException>(() => work);
        else
        {
            var result = await work;
            Assert.Equal(2880000, result.SampleCount);
            Assert.True(result.HasAudio);
            Assert.False(result.IsSilent);
            Assert.Equal(.75f, result.Buckets[30].Maximum);
            Assert.Equal(0, result.Buckets[29].Maximum);
        }
        Assert.Equal(1, process.Streams);
    }

    [Fact]
    public async Task ProjectWaveform_RejectsStaleDataAfterSameLengthOverwrite()
    {
        await using var scope = new RecordingScope();
        var (store, manifest, path, bytes) = await ScrubFixture(scope);
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, store, new ProjectProbeStub());
        Assert.True((await coordinator.OpenAsync(manifest)).Success);
        var project = coordinator.Current!;
        await using var waves = new ProjectWaveformService(coordinator, new SilentWaveStub());
        async Task<ProjectWaveformReply> Read()
        {
            for (var n = 0; n < 150; ++n)
            {
                var response = await waves.QueryAsync(project.ProjectId, project.Revision, project.Clips[0].Id);
                if (response.Data != null || response.Error != null) return response;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }
        Assert.NotNull((await Read()).Data);
        var mtime = File.GetLastWriteTimeUtc(path);
        await Task.Delay(25);
        bytes[0] = 17;
        await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, mtime);
        Assert.NotNull((await Read()).Error);
        await waves.SuspendAsync();
        bytes[0] = 0;
        await File.WriteAllBytesAsync(path, bytes);
        Assert.NotNull((await Read()).Data);
    }

    [NativeMediaTheory]
    [InlineData(2000, 30)]
    [InlineData(3000, 29)]
    public async Task ProjectWaveform_NativeLongTrimPreservesPulseAcrossChunkBoundary(int start, int bucket)
    {
        var folder = Directory.CreateTempSubdirectory("OpenCam-waveform-");
        try
        {
            var path = Path.Combine(folder.FullName, "pulse.wav");
            var ffmpeg = FFmpegDiscovery.FindFFmpegExecutable()!;
            await RecordingContentExportIntegrationTests.Run(ffmpeg, ["-f", "lavfi", "-i",
                "aevalsrc='if(between(t,32.20,32.29),0.375,0)':s=48000:d=34", "-c:a", "pcm_f32le", path]);
            IProjectMediaProcess native = OperatingSystem.IsWindows()
                ? new ScreenRecorder.Platform.Windows.WindowsProjectMediaProcess(ffmpeg)
                : new ScreenRecorder.Platform.macOS.MacProjectMediaProcess(ffmpeg);
            await using var input = File.OpenRead(path);
            var result = await new ProjectWaveformReader(native).ReadAsync(input, start, start + 33000,
                new(1, 1000), true, 33, default);
            Assert.Equal(33 * 48000, result.SampleCount);
            Assert.Equal(.375f, result.Buckets[bucket].Maximum);
            Assert.Single(result.Buckets, b => b.Rms > 0);
            Assert.True(input.CanRead);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void ProjectWaveform_MixedReadSizesPreserveExtremaAndRms()
    {
        var pcm = new byte[10001 * 4];
        for (int i = 0; i < pcm.Length / 4; i++)
            BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(i * 4), (i % 37 - 18) / 20f);
        var whole = new ProjectWaveformBuilder(10001, 173, true);
        whole.Append(pcm);
        var grouped = new ProjectWaveformBuilder(10001, 173, true);
        for (int pos = 0; pos < pcm.Length;)
        {
            int count = Math.Min((pos % 113) + 1, pcm.Length - pos);
            grouped.Append(pcm.AsSpan(pos, count));
            pos += count;
        }
        Assert.Equal(whole.Complete().Buckets.ToArray(), grouped.Complete().Buckets.ToArray());
    }

    private sealed class SilentWaveStub : IProjectMediaProcess
    {
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct) =>
            Task.FromResult(new ProjectMediaResult(new byte[job.ExpectedOutputBytes], ""));
    }

    private sealed class WaveStreamStub : IProjectMediaProcess, IProjectStreamingMediaProcess
    {
        public int Streams;
        public bool Truncate;
        public Task<ProjectMediaResult> RunAsync(ProjectMediaJob job, IReadOnlyList<FileStream> inputs,
            FileStream? output, CancellationToken ct) => throw new InvalidOperationException("Unexpected separate PCM process.");

        public async Task RunStreamingAsync(ProjectMediaJob job, FileStream input,
            Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            ++Streams;
            var data = new byte[2880000 * 4 - (Truncate ? 1 : 0)];
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1440000 * 4), .75f);
            using var stream = new MemoryStream(data);
            await consume(stream, ct);
        }
    }
}
