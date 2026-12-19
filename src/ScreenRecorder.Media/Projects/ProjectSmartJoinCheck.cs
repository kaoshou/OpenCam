// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Runtime.InteropServices;

namespace ScreenRecorder.Media.Projects;

public sealed partial class ProjectMediaJob
{
    internal static ProjectMediaJob JoinWindow(long start, int length, bool exactClock = false)
    {
        // Decode with preroll. Round only Matroska's millisecond timestamps back
        // onto the already verified AAC grid, before sample-accurate trimming.
        var job = new ProjectMediaJob(Math.Max(0, start - 48000), new(1, 48000), 0, 0)
            { OutputLimit = length * 8L, ExactLength = length * 8L };
        var filter = exactClock ? $"asettb=1/48000,atrim=start_pts={start}:end_pts={start + length}"
            : JoinTrim(start, start + length);
        job._exportArguments = ["-xerror", ..job.InputArguments(seek: start > 48000), "-map", "0:a:0",
            "-af", filter, "-ac", "2", "-ar", "48000", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1"];
        return job;
    }
}

public static class ProjectSmartJoinCheck
{
    public static async Task VerifyAsync(IProjectMediaProcess process, ProjectRenderPlan plan, ProjectSmartJoin join,
        IReadOnlyList<FileStream> sources, FileStream output, CancellationToken ct)
    {
        const int window = 4096;
        // Each pair uses disjoint, already authenticated handles. Finish both
        // reads before reusing either handle, including on error or cancellation.
        var verifier = (process as IProjectMediaWorkerFactory)?.CreateWorker();
        async Task Compare(int i, long start, int samples)
        {
            ct.ThrowIfCancellationRequested();
            var inputJob = ProjectMediaJob.JoinWindow(checked(plan.Clips[i].Clip.InPts * 48 + start), samples);
            var outputJob = ProjectMediaJob.JoinWindow(plan.Clips[i].StartAudioSample + start, samples,
                exactClock: join.LeadingSamples != 0);
            async Task<ProjectMediaResult> Read(IProjectMediaProcess worker, ProjectMediaJob job, FileStream file)
            {
                try { return await worker.RunAsync(job, [file], null, ct); }
                catch (InvalidDataException ex)
                {
                    var side = ReferenceEquals(file, output) ? "output" : "source";
                    throw new InvalidDataException($"AAC {side} decode failed at clip {i}, local sample {start}: {ex.Message}", ex);
                }
            }
            var reference = Read(process, inputJob, sources[i]);
            if (verifier is null || ReferenceEquals(process, verifier)) await reference;
            var actual = Read(verifier ?? process, outputJob, output);
            var pair = await Task.WhenAll(reference, actual);
            if (!Matches(pair[0].Output, pair[1].Output))
                throw new ProjectRemuxIncompatibleException($"Decoded audio mismatch at clip {i}, sample {start}.");
        }

        for (var i = 0; i < plan.Clips.Length; i++)
        {
            var part = plan.Clips[i];
            await Compare(i, 0, window);
            await Compare(i, part.EndAudioSample - part.StartAudioSample - window, window);
            const int edge = ProjectSmartJoin.Warmup * ProjectSmartJoin.Unit;
            if (i > 0 && i < join.Copies)
                await Compare(i, edge - window, 2 * window);
            if (i + 1 < join.Copies)
                await Compare(i, part.EndAudioSample - part.StartAudioSample - edge - window, 2 * window);
            foreach (var chunk in join.Chunks)
            {
                if (chunk.Start == 0 || chunk.Start < part.StartAudioSample || chunk.Start >= part.EndAudioSample) continue;
                // Clip endpoints above already check the other side of nearby edits.
                var from = Math.Max(part.StartAudioSample, chunk.Start - window);
                var to = Math.Min(part.EndAudioSample, chunk.Start + window);
                await Compare(i, from - part.StartAudioSample, checked((int)(to - from)));
            }
        }
    }

    internal static bool Matches(byte[] source, byte[] result)
    {
        if (source.Length == 0 || source.Length % 8 != 0 || source.Length != result.Length) return false;
        var a = MemoryMarshal.Cast<byte, float>(source);
        var b = MemoryMarshal.Cast<byte, float>(result);
        // Check channels separately in small blocks so a silent or shifted
        // attack cannot hide behind the energy of the rest of the window.
        for (int start = 0; start < a.Length; start += 512)
        for (int channel = 0; channel < 2; channel++)
        {
            double energy = 0, error = 0;
            for (int i = start + channel; i < Math.Min(start + 512, a.Length); i += 2)
            {
                if (!float.IsFinite(a[i]) || !float.IsFinite(b[i])) return false;
                double diff = a[i] - b[i];
                error += diff * diff;
                energy += a[i] * a[i];
            }
            if (error > .0625 * energy + .001) return false;
        }
        return true;
    }
}
