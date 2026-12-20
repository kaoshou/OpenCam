// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Runtime.InteropServices;
using ScreenRecorder.Platform.macOS;

namespace ScreenRecorder.Media.Tests;

public sealed class MacExportProgressTests
{
    // Use native read, not FileStream.Read, to exercise the shared seek
    // position inherited by the FFmpeg process on Darwin.
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(int fd, [Out] byte[] bytes, nuint count);

    [MacOsOnlyFact]
    public async Task ObservingSharedDescriptorNeverRewindsAConcurrentRead()
    {
        var path = Path.GetTempFileName();
        try
        {
            const int block = 32768, blocks = 256;
            var buffer = new byte[block];
            await using (var file = File.Create(path))
                for (var i = 0; i < blocks; i++)
                {
                    BitConverter.TryWriteBytes(buffer, i);
                    file.Write(buffer);
                }
            await using var input = File.OpenRead(path);
            var fd = input.SafeFileHandle.DangerousGetHandle().ToInt32();
            Assert.Equal(0, MacProjectMediaProcess.InputPosition(fd));
            using var stop = new CancellationTokenSource();
            using var ready = new ManualResetEventSlim();
            var observer = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    MacProjectMediaProcess.InputPosition(fd);
                    ready.Set();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
                for (var pass = 0; pass < 12; pass++)
                {
                    input.Position = 0;
                    _ = input.SafeFileHandle;
                    for (var i = 0; i < blocks; i++)
                    {
                        Assert.Equal(block, (int)Read(fd, buffer, block));
                        Assert.Equal(i, BitConverter.ToInt32(buffer));
                    }
                    Assert.Equal(block * blocks, MacProjectMediaProcess.InputPosition(fd));
                }
            }
            finally
            {
                stop.Cancel();
                await observer;
            }
        }
        finally { File.Delete(path); }
    }
}
