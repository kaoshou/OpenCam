// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Runtime.InteropServices;

namespace ScreenRecorder.Media.Projects;

public sealed partial class ProjectMediaJob
{
    internal static ProjectMediaJob JoinWindow(long start, int length, bool exactClock = false, int padding = 0)
    {
        // Decode with preroll. Round only Matroska's millisecond timestamps back
        // onto the already verified AAC grid, before sample-accurate trimming.
        var job = new ProjectMediaJob(Math.Max(0, start - 48000), new(1, 48000), 0, 0)
            { OutputLimit = length * 8L, ExactLength = length * 8L };
        var filter = exactClock ? $"asettb=1/48000,atrim=start_pts={start}:end_pts={start + length}"
            : JoinTrim(start, start + length, padding);
        job._exportArguments = ["-xerror", ..job.InputArguments(seek: start > 48000), "-map", "0:a:0",
            "-af", filter, "-ac", "2", "-ar", "48000", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1"];
        return job;
    }
}

public static class ProjectSmartJoinCheck
{
    public static async Task VerifyAsync(IProjectMediaProcess process, ProjectRenderPlan plan, ProjectSmartJoin join,
        IReadOnlyList<FileStream> sources, FileStream output, CancellationToken ct, Func<FileStream>? openReader = null)
    {
        const int window = 4096;
        // Leave capacity for the concurrent packet and video checks. Each lane
        // owns its workers and a separately opened reader for the same staged MP4.
        var factory = process as IProjectMediaWorkerFactory;
        var pairs = new List<(IProjectMediaProcess Input, IProjectMediaProcess Result)>
            { (process, factory?.CreateWorker() ?? process) };
        // Long offset-clock recordings also have internal chunk boundaries.
        // Spread them across independently bound readers even with few clips.
        int checks = plan.Clips.Length * 2 + Math.Max(0, join.Chunks.Count - 1);
        var lanes = Math.Min(Math.Min(plan.Clips.Length, checks / 4), Math.Min(3, Environment.ProcessorCount / 2 - 1));
        if (openReader != null && factory != null && lanes > 1 &&
            sources.Distinct(ReferenceEqualityComparer.Instance).Count() == sources.Count)
        {
            var used = new HashSet<IProjectMediaProcess>(ReferenceEqualityComparer.Instance) { process, pairs[0].Result };
            while (used.Count > 1 && pairs.Count < lanes)
            {
                var input = factory.CreateWorker();
                var result = factory.CreateWorker();
                if (!used.Add(input) || !used.Add(result)) break;
                pairs.Add((input, result));
            }
        }
        await ProjectMediaJob.CompleteAllAsync(Enumerable.Range(0, pairs.Count).Select(VerifyLane));

        async Task Compare(int i, long start, int samples, IProjectMediaProcess input,
            IProjectMediaProcess result, FileStream reader)
        {
            ct.ThrowIfCancellationRequested();
            var absolute = plan.Clips[i].StartAudioSample + start;
            var inputJob = ProjectMediaJob.JoinWindow(checked(plan.Clips[i].Clip.InPts * 48 + start), samples,
                padding: join.PaddingFor(i, absolute, absolute + samples));
            var outputJob = ProjectMediaJob.JoinWindow(plan.Clips[i].StartAudioSample + start, samples,
                exactClock: join.LeadingSamples != 0);
            async Task<ProjectMediaResult> Read(IProjectMediaProcess worker, ProjectMediaJob job, FileStream file)
            {
                try { return await worker.RunAsync(job, [file], null, ct); }
                catch (InvalidDataException ex)
                {
                    var side = ReferenceEquals(file, reader) ? "output" : "source";
                    throw new InvalidDataException($"AAC {side} decode failed at clip {i}, local sample {start}: {ex.Message}", ex);
                }
            }
            var reference = Read(input, inputJob, sources[i]);
            if (ReferenceEquals(input, result)) await reference;
            var actual = Read(result, outputJob, reader);
            await ProjectMediaJob.CompleteAllAsync([reference, actual]);
            if (!Matches((await reference).Output, (await actual).Output))
                throw new ProjectRemuxIncompatibleException($"Decoded audio mismatch at clip {i}, sample {start}.");
        }

        async Task VerifyLane(int slot)
        {
            using var extra = slot == 0 ? null : openReader!();
            var reader = extra ?? output;
            var (input, result) = pairs[slot];
            for (var i = slot; i < plan.Clips.Length; i += pairs.Count)
            {
                Task Check(long start, int samples) => Compare(i, start, samples, input, result, reader);
                var part = plan.Clips[i];
                await Check(0, window);
                await Check(part.EndAudioSample - part.StartAudioSample - window, window);
                const int edge = ProjectSmartJoin.Warmup * ProjectSmartJoin.Unit;
                if (i > 0 && i < join.Copies)
                    await Check(edge - window, 2 * window);
                if (i + 1 < join.Copies)
                    await Check(part.EndAudioSample - part.StartAudioSample - edge - window, 2 * window);
                foreach (var chunk in join.Chunks)
                {
                    if (chunk.Start == 0 || chunk.Start < part.StartAudioSample || chunk.Start >= part.EndAudioSample) continue;
                    // Clip endpoints above already check the other side of nearby edits.
                    var from = Math.Max(part.StartAudioSample, chunk.Start - window);
                    var to = Math.Min(part.EndAudioSample, chunk.Start + window);
                    await Check(from - part.StartAudioSample, checked((int)(to - from)));
                }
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
