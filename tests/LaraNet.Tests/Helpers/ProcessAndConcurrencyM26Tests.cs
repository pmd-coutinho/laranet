using System.Diagnostics;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Hosting;
using LaraNet.Core.Support;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LaraNet.Tests.Helpers;

[Collection("M26GlobalFakes")]
public sealed class ProcessAndConcurrencyM26Tests
{
    private static bool IsPidAlive(int pid)
    {
        try
        {
            var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillPid(int pid)
    {
        try { System.Diagnostics.Process.GetProcessById(pid).Kill(); } catch { }
    }

    [Fact]
    public async Task ArrayCommandNeverInvokesShell()
    {
        var result = await LaraNet.Core.Support.Process.RunAsync(["/bin/echo", "$(echo INJECTED); touch /tmp/should-not-exist"]);
        Assert.True(result.Successful);
        Assert.Equal("$(echo INJECTED); touch /tmp/should-not-exist\n", result.Output);
        Assert.False(File.Exists("/tmp/should-not-exist"));
    }

    [Fact]
    public async Task StringCommandRunsThroughShell()
    {
        var result = await LaraNet.Core.Support.Process.RunAsync("echo hello && echo err >&2");
        Assert.True(result.Successful);
        Assert.Equal("hello\n", result.Output);
        Assert.Equal("err\n", result.ErrorOutput);
        Assert.True(result.SeeInOutput("hello"));
        Assert.True(result.SeeInErrorOutput("err"));
    }

    [Fact]
    public async Task ProcessHonorsEnvPathInputQuietlyAndClearEnvironment()
    {
        var key = "LARANET_M26_TEST_PARENT_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(key, "inherited");
        try
        {
            var inherited = await LaraNet.Core.Support.Process.Command("/bin/sh", "-c", $"printf '%s|%s' \"${key}\" \"$CUSTOM_VAR\"")
                .Env("CUSTOM_VAR", "abc")
                .RunAsync();
            Assert.Equal("inherited|abc", inherited.Output);

            var cleared = await LaraNet.Core.Support.Process.Command("/bin/sh", "-c", $"printf '%s|%s' \"${key}\" \"$CUSTOM_VAR\"")
                .ClearEnvironment()
                .Env("CUSTOM_VAR", "only")
                .RunAsync();
            Assert.Equal("|only", cleared.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
        }

        var tmpDir = Path.GetTempPath();
        var pwd = await LaraNet.Core.Support.Process.Command(["/bin/pwd"]).Path(tmpDir).RunAsync();
        Assert.True(pwd.Successful);

        var echoed = await LaraNet.Core.Support.Process.Command(["/bin/cat"]).Input("hello-stdin").RunAsync();
        Assert.Equal("hello-stdin", echoed.Output);

        var cbCalled = false;
        var quiet = await LaraNet.Core.Support.Process.Command(["/bin/echo", "hi"]).Quietly().RunAsync((_, _) => cbCalled = true);
        Assert.False(cbCalled);
        Assert.Equal("hi\n", quiet.Output);

        var fail = await LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "exit 7"]).Forever().RunAsync();
        Assert.True(fail.Failed);
        Assert.Throws<ProcessFailedException>(() => fail.Throw());
        Assert.Throws<ProcessFailedException>(() => fail.ThrowIf(true));
        Assert.Same(fail, fail.ThrowIf(false));

        // Regression for N7: missing executable returns a failed ProcessResult (exit 127) on both macOS and Linux
        var missing = await LaraNet.Core.Support.Process.RunAsync(["/nonexistent/laranet-tool-xyz"]);
        Assert.True(missing.Failed);
        Assert.Equal(127, missing.ExitCode);
        Assert.NotEmpty(missing.ErrorOutput);
    }

    [Fact]
    public async Task ChildWithNoInputSeesImmediateEofAndNeverInheritsHostStdin()
    {
        // Regression for M2: /bin/cat with no input must return immediately with EOF (not block on stdin).
        var sw = Stopwatch.StartNew();
        var res = await LaraNet.Core.Support.Process.Command(["/bin/cat"]).Timeout(3).RunAsync();
        sw.Stop();
        Assert.True(res.Successful);
        Assert.Equal(string.Empty, res.Output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"/bin/cat took {sw.Elapsed}");
    }

    [Fact]
    public async Task TimeoutFiresAndKillsBackgroundGrandchildHoldingStdoutOpen()
    {
        // Regression for M1: direct child (/bin/sh) exits immediately while backgrounded /bin/sleep holds stdout open.
        var pidFile = Path.GetTempFileName();
        var gpid = 0;
        try
        {
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", $"/bin/sleep 6 & echo $! > {pidFile}; echo started"])
                    .Timeout(0.5)
                    .RunAsync());
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Timeout took too long: {sw.Elapsed}");
            await Task.Delay(150);
            gpid = int.Parse(File.ReadAllText(pidFile).Trim());
            Assert.False(IsPidAlive(gpid), $"Background grandchild {gpid} survived timeout!");
        }
        finally
        {
            if (gpid > 0) TryKillPid(gpid);
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task TimeoutCancellationIdleTimeoutAndOutputLimitKillGrandchildren()
    {
        var pidFile = Path.GetTempFileName();
        var gpid = 0;
        try
        {
            // Timeout kills grandchild while parent is alive
            await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", $"/bin/sleep 30 & echo $! > {pidFile}; wait"])
                    .Timeout(0.3)
                    .RunAsync());
            await Task.Delay(150);
            gpid = int.Parse(File.ReadAllText(pidFile).Trim());
            Assert.False(IsPidAlive(gpid));

            // Cancellation kills grandchild
            using var cts = new CancellationTokenSource(250);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", $"/bin/sleep 30 & echo $! > {pidFile}; wait"])
                    .RunAsync(cancellationToken: cts.Token));
            await Task.Delay(150);
            gpid = int.Parse(File.ReadAllText(pidFile).Trim());
            Assert.False(IsPidAlive(gpid));

            // Idle timeout fires
            var idleEx = await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "echo a; /bin/sleep 5"])
                    .IdleTimeout(0.3)
                    .RunAsync());
            Assert.True(idleEx.IsIdleTimeout);

            // Output limit on both stdout and stderr
            await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "yes aaaa"]).MaxOutputBytes(1024).Timeout(5).RunAsync());
            await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "yes bbbb 1>&2"]).MaxOutputBytes(1024).Timeout(5).RunAsync());
        }
        finally
        {
            if (gpid > 0) TryKillPid(gpid);
            if (File.Exists(pidFile)) File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task StartInvokedProcessPoolFastFailAndPipeWork()
    {
        using var invoked = LaraNet.Core.Support.Process.Start(["/bin/sh", "-c", "echo part1; /bin/sleep 0.05; echo part2"]);
        Assert.True(invoked.Id > 0);
        var res = await invoked.WaitAsync();
        Assert.Equal("part1\npart2\n", res.Output);
        Assert.False(invoked.Running);

        var pool = await LaraNet.Core.Support.Process.Pool(p =>
        {
            p.As("one").Command(["/bin/echo", "first"]);
            p.As("two").Command(["/bin/echo", "second"]);
        }).RunAsync();
        Assert.True(pool.Successful);
        Assert.Equal("first\n", pool["one"].Output);
        Assert.Equal("second\n", pool["two"].Output);

        // Pool fast-fail cancels sibling processes promptly (P8)
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
            LaraNet.Core.Support.Process.ConcurrentlyAsync(p =>
            {
                p.As("slow").Command(["/bin/sleep", "8"]).Timeout(30);
                p.As("fast").Command(["/bin/sleep", "5"]).Timeout(0.25);
            }));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Pool fast-fail took {sw.Elapsed}");

        // Regression for N1: children must NOT inherit sibling pipe descriptors (no leaks, no hangs)
        var baseFdCheck = await LaraNet.Core.Support.Process.RunAsync(["/bin/sh", "-c", "ls /dev/fd | wc -l"]);
        Assert.True(baseFdCheck.Successful);
        var baseFdCount = int.Parse(baseFdCheck.Output.Trim());
        var holders = Enumerable.Range(0, 4).Select(_ => LaraNet.Core.Support.Process.Start(["/bin/sleep", "2"])).ToArray();
        try
        {
            var fdCheck = await LaraNet.Core.Support.Process.RunAsync(["/bin/sh", "-c", "ls /dev/fd | wc -l"]);
            Assert.True(fdCheck.Successful);
            var fdCount = int.Parse(fdCheck.Output.Trim());
            Assert.True(fdCount <= baseFdCount, $"Child inherited extra file descriptors while 4 siblings were live (baseline {baseFdCount}, saw {fdCount} in /dev/fd)");
        }
        finally
        {
            foreach (var holder in holders)
            {
                holder.Stop();
                holder.Dispose();
            }
        }

        // Concurrent short echo runs alongside long sleepers must never block on inherited pipes
        var slowTask = LaraNet.Core.Support.Process.RunAsync(["/bin/sleep", "1.5"]);
        var echoTasks = Enumerable.Range(0, 16).Select(async i =>
        {
            var swEcho = Stopwatch.StartNew();
            var r = await LaraNet.Core.Support.Process.RunAsync(["/bin/echo", $"hi-{i}"]);
            swEcho.Stop();
            return (r.Output.Trim(), swEcho.ElapsedMilliseconds);
        }).ToArray();
        var echoResults = await Task.WhenAll(echoTasks);
        Assert.All(echoResults, r => Assert.True(r.ElapsedMilliseconds < 900, $"Short echo hung on sibling pipe ({r.ElapsedMilliseconds} ms)"));
        await slowTask;

        // Regression for N2: grandchild that leaves the process group (setsid) must NOT hold the call for 6 s
        var swEscape1 = Stopwatch.StartNew();
        var esc1 = await LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "perl -MPOSIX -e 'POSIX::setsid(); sleep 6' & echo started"]).Timeout(1).RunAsync();
        swEscape1.Stop();
        Assert.True(esc1.Successful);
        Assert.Equal("started", esc1.Output.Trim());
        Assert.True(swEscape1.ElapsedMilliseconds < 1500, $"Escaped grandchild held call for {swEscape1.ElapsedMilliseconds} ms");

        var swEscape2 = Stopwatch.StartNew();
        var esc2 = await LaraNet.Core.Support.Process.Command(["/bin/sh", "-c", "perl -MPOSIX -e 'POSIX::setsid(); sleep 6' & echo started"]).RunAsync();
        swEscape2.Stop();
        Assert.True(esc2.Successful);
        Assert.Equal("started", esc2.Output.Trim());
        Assert.True(swEscape2.ElapsedMilliseconds < 1500, $"Escaped grandchild (no timeout) held call for {swEscape2.ElapsedMilliseconds} ms");

        var piped = await LaraNet.Core.Support.Process.PipeAsync(p =>
        {
            p.Command(["/bin/echo", "hello world"]);
            p.Command(["/usr/bin/tr", "a-z", "A-Z"]);
        });
        Assert.True(piped.Successful);
        Assert.Equal("HELLO WORLD\n", piped.Output);
    }

    private static string BuildExpected200KPayload()
    {
        var sb = new System.Text.StringBuilder(200_000);
        for (var i = 0; i < 20_000; i++)
            sb.Append(i.ToString("D9", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    [Fact]
    public async Task SlowOutputCallbackReceivesAllStdoutBytesInOrderAfterExit()
    {
        var expected = BuildExpected200KPayload();
        Assert.Equal(200_000, expected.Length);

        var received = new System.Text.StringBuilder(200_000);
        var result = await LaraNet.Core.Support.Process
            .Command(["/usr/bin/env", "perl", "-e", "my $s = join('', map { sprintf \"%09d\\n\", $_ } 0..19999); print STDOUT $s;"])
            .Timeout(10)
            .RunAsync((type, chunk) =>
            {
                if (type == ProcessOutputType.Out)
                {
                    Thread.Sleep(15);
                    received.Append(chunk);
                }
            });

        Assert.True(result.Successful);
        Assert.Equal(expected.Length, received.Length);
        Assert.Equal(expected, received.ToString());
        Assert.Equal(expected, result.Output);
    }

    [Fact]
    public async Task SlowOutputCallbackReceivesAllStderrBytesInOrderAfterExit()
    {
        var expected = BuildExpected200KPayload();
        Assert.Equal(200_000, expected.Length);

        var received = new System.Text.StringBuilder(200_000);
        var result = await LaraNet.Core.Support.Process
            .Command(["/usr/bin/env", "perl", "-e", "my $s = join('', map { sprintf \"%09d\\n\", $_ } 0..19999); print STDERR $s;"])
            .Timeout(10)
            .RunAsync((type, chunk) =>
            {
                if (type == ProcessOutputType.Err)
                {
                    Thread.Sleep(15);
                    received.Append(chunk);
                }
            });

        Assert.True(result.Successful);
        Assert.Equal(expected.Length, received.Length);
        Assert.Equal(expected, received.ToString());
        Assert.Equal(expected, result.ErrorOutput);
    }

    [Fact]
    public async Task EscapedGrandchildHoldingStdoutStillReturnsPromptlyAfterExit()
    {
        var sw = Stopwatch.StartNew();
        var result = await LaraNet.Core.Support.Process
            .Command(["/bin/sh", "-c", "perl -MPOSIX -e 'POSIX::setsid(); sleep 6' & echo started"])
            .Timeout(2)
            .RunAsync();
        sw.Stop();

        Assert.True(result.Successful);
        Assert.Equal("started", result.Output.Trim());
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Escaped grandchild held call for {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ThreadPoolStarvationNeverLosesOutputSyncOrAsync()
    {
        // Regression for F1: saturate the thread pool while running concurrent async (with blocking callbacks)
        // and synchronous Process.Run calls; neither may lose buffered output at exit 0.
        var expectedOut = new System.Text.StringBuilder(20_000);
        var expectedErr = new System.Text.StringBuilder(20_000);
        for (var i = 0; i < 2_000; i++)
        {
            expectedOut.Append('o').Append(i.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            expectedErr.Append('e').Append(i.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        var expOutStr = expectedOut.ToString();
        var expErrStr = expectedErr.ToString();

        var blockers = Enumerable.Range(0, Math.Max(Environment.ProcessorCount * 2, 16))
            .Select(_ => Task.Run(() => Thread.Sleep(400)))
            .ToArray();

        var asyncTasks = Enumerable.Range(0, 16).Select(async _ =>
        {
            var cbOut = new System.Text.StringBuilder(20_000);
            var cbErr = new System.Text.StringBuilder(20_000);
            var res = await LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e",
                    "my $o=join('',map{sprintf \"o%08d\\n\",$_}0..1999); my $e=join('',map{sprintf \"e%08d\\n\",$_}0..1999);" +
                    "my $p=fork(); if($p==0){print STDERR $e; exit 0} print STDOUT $o; waitpid($p,0); exit 0"])
                .Timeout(60)
                .RunAsync((type, chunk) =>
                {
                    Thread.Sleep(50);
                    lock (cbOut)
                    {
                        if (type == ProcessOutputType.Out)
                            cbOut.Append(chunk);
                        else
                            cbErr.Append(chunk);
                    }
                });
            Assert.True(res.Successful);
            Assert.Equal(expOutStr, res.Output);
            Assert.Equal(expErrStr, res.ErrorOutput);
            Assert.Equal(expOutStr, cbOut.ToString());
            Assert.Equal(expErrStr, cbErr.ToString());
        }).ToArray();

        var syncTasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            var res = LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e", "print STDOUT join('',map{sprintf \"o%08d\\n\",$_}0..1999); exit 0"])
                .Timeout(60)
                .Run();
            Assert.True(res.Successful);
            Assert.Equal(expOutStr, res.Output);
        })).ToArray();

        await Task.WhenAll(blockers);
        await Task.WhenAll(asyncTasks);
        await Task.WhenAll(syncTasks);
    }

    [Fact]
    public async Task EscapedSlowWriterGrandchildReturnsPromptlyAndSucceeds()
    {
        // Regression for F2: a detached setsid descendant writing every 100 ms must not hold the call open
        // or turn a successful exit 0 into a ProcessTimedOutException.
        var sw = Stopwatch.StartNew();
        var result = await LaraNet.Core.Support.Process
            .Command(["/usr/bin/env", "perl", "-MPOSIX", "-e",
                "$|=1; print \"started\\n\"; my $p=fork(); if($p==0){POSIX::setsid(); $|=1; for(1..30){print STDOUT 'x'; select(undef,undef,undef,0.1)} exit 0} exit 0"])
            .Timeout(3)
            .RunAsync();
        sw.Stop();

        Assert.True(result.Successful);
        Assert.Equal("started", result.Output.Split('\n')[0]);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"Escaped slow writer held call for {sw.Elapsed}");
    }

    [Fact]
    public async Task IdleTimeoutCountsSlowCallbackTimeMatchingSymfony()
    {
        // Regression for F3: idle timeout measures from output receipt before callback execution (Symfony parity).
        var ex = await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
            LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e", "$|=1; for(1..20){print \"line $_\\n\"; select(undef,undef,undef,0.05)} exit 0"])
                .Timeout(10)
                .IdleTimeout(0.5)
                .RunAsync((_, _) => Thread.Sleep(800)));

        Assert.True(ex.IsIdleTimeout);
    }

    [Fact]
    public async Task IdleTimeoutFiresWhenCallbackExceedsTimeoutWithinWatchdogPollInterval()
    {
        // Even if the watchdog poll does not wake up before the callback returns, the pump must check
        // the idle timeout after the callback before reading the next chunk or hitting EOF.
        var ex = await Assert.ThrowsAsync<ProcessTimedOutException>(() =>
            LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e", "$|=1; for(1..5){print \"line $_\\n\"; select(undef,undef,undef,0.05)} exit 0"])
                .Timeout(10)
                .IdleTimeout(0.25)
                .RunAsync((_, _) => Thread.Sleep(260)));

        Assert.True(ex.IsIdleTimeout);
    }

    [Fact]
    public async Task NoCallbacksRunAfterCancellationThrows()
    {
        // Regression for F4: RunAsync must wait for any in-progress callback to finish before returning/throwing.
        using var cts = new CancellationTokenSource();
        var returned = false;
        var finishedAfterReturn = 0;

        var task = LaraNet.Core.Support.Process
            .Command(["/usr/bin/env", "perl", "-e", "print STDOUT join('',map{sprintf \"o%08d\\n\",$_}0..9999); exit 0"])
            .Timeout(60)
            .RunAsync((_, _) =>
            {
                Thread.Sleep(200);
                if (Volatile.Read(ref returned))
                    Interlocked.Increment(ref finishedAfterReturn);
            }, cts.Token);

        cts.CancelAfter(500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Volatile.Write(ref returned, true);

        await Task.Delay(500);
        Assert.Equal(0, Volatile.Read(ref finishedAfterReturn));
    }

    [Fact]
    public async Task ThrowingCallbackTerminatesProcessAndSurfacesImmediately()
    {
        // Regression for F5: a throwing output callback must terminate the process and rethrow immediately,
        // never blocking until Timeout.
        var sw = Stopwatch.StartNew();
        var calls = 0;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e", "print STDOUT join('',map{sprintf \"o%08d\\n\",$_}0..99999); exit 0"])
                .Timeout(6)
                .RunAsync((_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    throw new InvalidOperationException("callback boom");
                }));
        sw.Stop();

        Assert.Equal("callback boom", ex.Message);
        Assert.Equal(1, calls);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Throwing callback took too long to surface: {sw.Elapsed}");
    }

    [Fact]
    public async Task SplitMultiByteAndInvalidUtf8AcrossReadBoundariesSyncAndAsync()
    {
        // Regression for G1: 4-byte UTF-8 character (😀 = F0 9F 98 80) split across reads at every boundary
        // (1+3, 2+2, 3+1 bytes) followed by 8191 ASCII bytes, plus invalid UTF-8 split, in both sync and async paths.
        var expectedValid = "\U0001F600" + new string('a', 8191);
        var splits = new (string Head, string Tail)[]
        {
            (@"\xF0", @"\x9F\x98\x80"),
            (@"\xF0\x9F", @"\x98\x80"),
            (@"\xF0\x9F\x98", @"\x80"),
        };

        foreach (var (head, tail) in splits)
        {
            string[] cmd = ["/usr/bin/env", "perl", "-e", $"$|=1; binmode STDOUT; print \"{head}\"; select(undef,undef,undef,0.05); print \"{tail}\" . ('a' x 8191); exit 0"];

            var syncRes = LaraNet.Core.Support.Process.Command(cmd).Timeout(10).Run();
            Assert.True(syncRes.Successful);
            Assert.Equal(expectedValid, syncRes.Output);

            var asyncRes = await LaraNet.Core.Support.Process.Command(cmd).Timeout(10).RunAsync();
            Assert.True(asyncRes.Successful);
            Assert.Equal(expectedValid, asyncRes.Output);
        }

        // Invalid 3-byte prefix followed by 8192 ASCII bytes must replace with U+FFFD and never throw.
        var expectedInvalid = "\uFFFD" + new string('a', 8192);
        string[] invalidCmd = ["/usr/bin/env", "perl", "-e", "$|=1; binmode STDOUT; print \"\\xF0\\x9F\\x98\"; select(undef,undef,undef,0.05); print 'a' x 8192; exit 0"];

        var syncInvalid = LaraNet.Core.Support.Process.Command(invalidCmd).Timeout(10).Run();
        Assert.True(syncInvalid.Successful);
        Assert.Equal(expectedInvalid, syncInvalid.Output);

        var asyncInvalid = await LaraNet.Core.Support.Process.Command(invalidCmd).Timeout(10).RunAsync();
        Assert.True(asyncInvalid.Successful);
        Assert.Equal(expectedInvalid, asyncInvalid.Output);
    }

    [Fact]
    public void SyncRunHonorsTimeoutWhenCallbackIsSlowerThanOutput()
    {
        // Regression for G2: sync Run() must check Timeout after every chunk/callback even when output arrives faster than callback.
        var sw = Stopwatch.StartNew();
        Assert.Throws<ProcessTimedOutException>(() =>
            LaraNet.Core.Support.Process
                .Command(["/usr/bin/env", "perl", "-e", "$|=1; for(1..15000){print \"line $_\\n\"; select(undef,undef,undef,0.001)} exit 0"])
                .Timeout(1.5)
                .Run((_, _) => Thread.Sleep(20)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3.5), $"Sync timeout fired too late: {sw.Elapsed}");
    }

    [Fact]
    public async Task EscapedFastAndHighFrequencyWritersReturnPromptlyAndSucceedSyncAndAsync()
    {
        // Regression for G3: escaped setsid descendants writing every 5 ms or flooding 4 KB blocks must not
        // hold Run/RunAsync open past exit, trigger ProcessTimedOutException, or trigger ProcessOutputLimitException.
        string[] writer5ms = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
            "$|=1; print \"started\\n\"; my $p=fork(); if($p==0){POSIX::setsid(); $|=1; for(1..1200){print STDOUT 'x'; select(undef,undef,undef,0.005)} exit 0} exit 0"];
        string[] writer4k = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
            "$|=1; print \"started\\n\"; my $p=fork(); if($p==0){POSIX::setsid(); $|=1; my $b='y' x 4096; my $t=time; while(time-$t<5){print STDOUT $b or exit 0} exit 0} exit 0"];

        var sw1 = Stopwatch.StartNew();
        var async5ms = await LaraNet.Core.Support.Process.Command(writer5ms).Timeout(2).RunAsync();
        sw1.Stop();
        Assert.True(async5ms.Successful);
        Assert.StartsWith("started\n", async5ms.Output, StringComparison.Ordinal);
        Assert.True(sw1.Elapsed < TimeSpan.FromSeconds(1.5), $"Async 5ms escaped writer held for {sw1.Elapsed}");

        var sw2 = Stopwatch.StartNew();
        var sync5ms = LaraNet.Core.Support.Process.Command(writer5ms).Timeout(2).Run();
        sw2.Stop();
        Assert.True(sync5ms.Successful);
        Assert.StartsWith("started\n", sync5ms.Output, StringComparison.Ordinal);
        Assert.True(sw2.Elapsed < TimeSpan.FromSeconds(1.5), $"Sync 5ms escaped writer held for {sw2.Elapsed}");

        var sw3 = Stopwatch.StartNew();
        var async4k = await LaraNet.Core.Support.Process.Command(writer4k).Timeout(2).RunAsync();
        sw3.Stop();
        Assert.True(async4k.Successful);
        Assert.StartsWith("started\n", async4k.Output, StringComparison.Ordinal);
        Assert.True(sw3.Elapsed < TimeSpan.FromSeconds(1.5), $"Async fast escaped writer held for {sw3.Elapsed}");

        var sw4 = Stopwatch.StartNew();
        var sync4k = LaraNet.Core.Support.Process.Command(writer4k).Timeout(2).Run();
        sw4.Stop();
        Assert.True(sync4k.Successful);
        Assert.StartsWith("started\n", sync4k.Output, StringComparison.Ordinal);
        Assert.True(sw4.Elapsed < TimeSpan.FromSeconds(1.5), $"Sync fast escaped writer held for {sw4.Elapsed}");
    }

    [Fact]
    public async Task InvalidUtf8AndFourByteChars200KWithSlowCallbackDeliverEveryByteSyncAndAsync()
    {
        // Regression for H1: raw pipe bytes (not decoded/re-encoded UTF-8 bytes) must be counted against the
        // post-exit snapshot so 200,000 invalid UTF-8 bytes (0xE9 -> U+FFFD, 3x UTF-8 expansion) and 200,000 bytes
        // of 4-byte emoji are delivered completely with exit 0 on both sync and async paths.
        string[] latin1Cmd = ["/usr/bin/env", "perl", "-e", "binmode STDOUT; print \"\\xE9\" x 200000; exit 0"];
        string[] emojiCmd = ["/usr/bin/env", "perl", "-e", "binmode STDOUT; print \"\\xF0\\x9F\\x98\\x80\" x 50000; exit 0"];

        var cbAsyncLatin1 = 0;
        var resAsyncLatin1 = await LaraNet.Core.Support.Process.Command(latin1Cmd).Timeout(60).RunAsync((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(15);
                Interlocked.Add(ref cbAsyncLatin1, c.Length);
            }
        });
        Assert.True(resAsyncLatin1.Successful);
        Assert.Equal(200_000, resAsyncLatin1.Output.Length);
        Assert.Equal(200_000, cbAsyncLatin1);
        Assert.All(resAsyncLatin1.Output, ch => Assert.Equal('\uFFFD', ch));

        var cbSyncLatin1 = 0;
        var resSyncLatin1 = LaraNet.Core.Support.Process.Command(latin1Cmd).Timeout(60).Run((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(15);
                cbSyncLatin1 += c.Length;
            }
        });
        Assert.True(resSyncLatin1.Successful);
        Assert.Equal(200_000, resSyncLatin1.Output.Length);
        Assert.Equal(200_000, cbSyncLatin1);
        Assert.All(resSyncLatin1.Output, ch => Assert.Equal('\uFFFD', ch));

        var cbAsyncEmoji = new System.Text.StringBuilder(100_000);
        var resAsyncEmoji = await LaraNet.Core.Support.Process.Command(emojiCmd).Timeout(60).RunAsync((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(15);
                cbAsyncEmoji.Append(c);
            }
        });
        Assert.True(resAsyncEmoji.Successful);
        Assert.Equal(100_000, resAsyncEmoji.Output.Length);
        Assert.Equal(resAsyncEmoji.Output, cbAsyncEmoji.ToString());

        var cbSyncEmoji = new System.Text.StringBuilder(100_000);
        var resSyncEmoji = LaraNet.Core.Support.Process.Command(emojiCmd).Timeout(60).Run((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(15);
                cbSyncEmoji.Append(c);
            }
        });
        Assert.True(resSyncEmoji.Successful);
        Assert.Equal(100_000, resSyncEmoji.Output.Length);
        Assert.Equal(resSyncEmoji.Output, cbSyncEmoji.ToString());
    }

    [Fact]
    public async Task PostExitSnapshottedOutputIsNeverCutAtShortTimeoutSyncAndAsync()
    {
        // Regression for H2: once the direct child exits 0, all bytes already buffered in the pipe must be
        // delivered in full even if a slow callback causes total elapsed time to exceed Timeout.
        string[] fillCmd = ["/usr/bin/env", "perl", "-e", "print 'x' x 65536; exit 0"];

        var cbAsync = 0;
        var resAsync = await LaraNet.Core.Support.Process.Command(fillCmd).Timeout(1).RunAsync((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(150);
                Interlocked.Add(ref cbAsync, c.Length);
            }
        });
        Assert.True(resAsync.Successful);
        Assert.Equal(65_536, resAsync.Output.Length);
        Assert.Equal(65_536, cbAsync);

        var cbSync = 0;
        var resSync = LaraNet.Core.Support.Process.Command(fillCmd).Timeout(1).Run((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(150);
                cbSync += c.Length;
            }
        });
        Assert.True(resSync.Successful);
        Assert.Equal(65_536, resSync.Output.Length);
        Assert.Equal(65_536, cbSync);
    }

    [Fact]
    public async Task SharedCancellationTokenDoesNotLeakPipesAcrossRepeatedRunAsync()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // Regression for I1: sequential RunAsync calls sharing a long-lived CancellationToken must dispose the
        // internally owned InvokedProcess, release the external cancellation registration, and close pipe FDs
        // so the process's open pipe count stays flat across forced collections.
        static int CountOpenPipes()
        {
            var count = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                try
                {
                    var target = new FileInfo(entry).LinkTarget ?? string.Empty;
                    if (target.StartsWith("pipe:", StringComparison.Ordinal))
                        count++;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            return count;
        }

        using var sharedCts = new CancellationTokenSource();
        // Warm up once before taking baseline.
        _ = await LaraNet.Core.Support.Process.Command(["/bin/echo", "warmup"]).RunAsync(null, sharedCts.Token);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var baselinePipes = CountOpenPipes();

        for (var i = 0; i < 200; i++)
        {
            var res = await LaraNet.Core.Support.Process.Command(["/bin/echo", "hello"]).RunAsync(null, sharedCts.Token);
            Assert.True(res.Successful);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var afterPipes = CountOpenPipes();
        GC.KeepAlive(sharedCts);

        // Allow modest slack for sibling xUnit test classes running concurrently in the same test host;
        // on 33d3146 this loop leaks ~400 pipe FDs (2 per call).
        Assert.True(afterPipes <= baselinePipes + 64, $"Shared cancellation token leaked pipe FDs: baseline={baselinePipes}, after={afterPipes}");
    }

    [Fact]
    public async Task BufferedOutputAtExitEnforcesMaxOutputBytesSyncAndAsync()
    {
        // Regression for I2: direct child output buffered at exit must enforce MaxOutputBytes on both sync and
        // async paths — exactly at the limit succeeds, one byte over throws ProcessOutputLimitException.
        const int limit = 8192;
        string[] exactCmd = ["/usr/bin/env", "perl", "-e", $"print 'x' x {limit}; exit 0"];
        string[] overByOneCmd = ["/usr/bin/env", "perl", "-e", $"print 'x' x {limit + 1}; exit 0"];
        string[] bigOverCmd = ["/usr/bin/env", "perl", "-e", "print 'x' x 49152; exit 0"];

        var syncExact = LaraNet.Core.Support.Process.Command(exactCmd).MaxOutputBytes(limit).Timeout(10).Run((_, _) => Thread.Sleep(50));
        Assert.True(syncExact.Successful);
        Assert.Equal(limit, syncExact.Output.Length);

        var asyncExact = await LaraNet.Core.Support.Process.Command(exactCmd).MaxOutputBytes(limit).Timeout(10).RunAsync((_, _) => Thread.Sleep(50));
        Assert.True(asyncExact.Successful);
        Assert.Equal(limit, asyncExact.Output.Length);

        Assert.Throws<ProcessOutputLimitException>(() =>
            LaraNet.Core.Support.Process.Command(overByOneCmd).MaxOutputBytes(limit).Timeout(10).Run((_, _) => Thread.Sleep(200)));

        await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
            LaraNet.Core.Support.Process.Command(overByOneCmd).MaxOutputBytes(limit).Timeout(10).RunAsync((_, _) => Thread.Sleep(200)));

        Assert.Throws<ProcessOutputLimitException>(() =>
            LaraNet.Core.Support.Process.Command(bigOverCmd).MaxOutputBytes(limit).Timeout(10).Run((_, _) => Thread.Sleep(200)));

        await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
            LaraNet.Core.Support.Process.Command(bigOverCmd).MaxOutputBytes(limit).Timeout(10).RunAsync((_, _) => Thread.Sleep(200)));
    }

    [Fact]
    public async Task EscapedWriterOnOneStreamDoesNotCutOffSiblingSnapshotAsync()
    {
        // Regression for I3: when an escaped writer floods one stream past its post-exit cap, only that stream
        // is closed so the sibling stream finishes delivering its entire buffered exit snapshot.
        string[] stderrEscapesCmd = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
            "binmode STDOUT; print STDOUT 'o' x 49152; my $p=fork(); if($p==0){POSIX::setsid(); select(undef,undef,undef,0.12); print STDERR 'e' x 32768; exit 0} exit 0"];
        string[] stdoutEscapesCmd = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
            "binmode STDERR; print STDERR 'e' x 49152; my $p=fork(); if($p==0){POSIX::setsid(); select(undef,undef,undef,0.12); print STDOUT 'o' x 32768; exit 0} exit 0"];

        var cbOut = 0;
        var res1 = await LaraNet.Core.Support.Process.Command(stderrEscapesCmd).Timeout(10).RunAsync((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                Thread.Sleep(80);
                Interlocked.Add(ref cbOut, c.Length);
            }
        });
        Assert.True(res1.Successful);
        Assert.Equal(49_152, res1.Output.Length);
        Assert.Equal(49_152, cbOut);

        var cbErr = 0;
        var res2 = await LaraNet.Core.Support.Process.Command(stdoutEscapesCmd).Timeout(10).RunAsync((t, c) =>
        {
            if (t == ProcessOutputType.Err)
            {
                Thread.Sleep(80);
                Interlocked.Add(ref cbErr, c.Length);
            }
        });
        Assert.True(res2.Successful);
        Assert.Equal(49_152, res2.ErrorOutput.Length);
        Assert.Equal(49_152, cbErr);
    }

    [Fact]
    public async Task AsyncBoundedCloseFlushesIncompleteUtf8TailMatchingSync()
    {
        // Regression: when a child writes an incomplete UTF-8 sequence and an escaped child silently holds the pipe,
        // async bounded drain close must flush the decoder once to emit U+FFFD just like sync.
        string[] cmd = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
            "binmode STDOUT; print \"a\\xF0\\x9F\"; my $p=fork(); if($p==0){POSIX::setsid(); sleep 2; exit 0} exit 0"];

        var syncRes = LaraNet.Core.Support.Process.Command(cmd).Timeout(5).Run();
        Assert.True(syncRes.Successful);
        Assert.Equal("a\uFFFD", syncRes.Output);

        var asyncRes = await LaraNet.Core.Support.Process.Command(cmd).Timeout(5).RunAsync();
        Assert.True(asyncRes.Successful);
        Assert.Equal("a\uFFFD", asyncRes.Output);
    }

    [Fact]
    public async Task DefaultMaxOutputBytesNoCallbackEnforcesExactAndPlusOneAsync()
    {
        // Regression for J1: with default MaxOutputBytes (16 MiB) and no callback, exactly at the limit succeeds
        // and one byte over always throws ProcessOutputLimitException.
        var exactFile = Path.GetTempFileName();
        var overFile = Path.GetTempFileName();
        try
        {
            var chunk = new byte[65_536];
            Array.Fill(chunk, (byte)'x');
            using (var fs = File.Create(exactFile))
            {
                for (var i = 0; i < LaraNet.Core.Support.Process.DefaultMaxOutputBytes / chunk.Length; i++)
                    fs.Write(chunk);
            }
            File.Copy(exactFile, overFile, overwrite: true);
            using (var fs = new FileStream(overFile, FileMode.Append, FileAccess.Write))
                fs.WriteByte((byte)'x');

            var exactRes = await LaraNet.Core.Support.Process.Command(["/bin/cat", exactFile]).RunAsync();
            Assert.True(exactRes.Successful);
            Assert.Equal(LaraNet.Core.Support.Process.DefaultMaxOutputBytes, exactRes.Output.Length);

            await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
                LaraNet.Core.Support.Process.Command(["/bin/cat", overFile]).RunAsync());
        }
        finally
        {
            File.Delete(exactFile);
            File.Delete(overFile);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadCompletedBeforeExitSnapshotStillEnforcesMaxOutputBytesOnBothStreamsAsync(bool useStderr)
    {
        // Regression for J1: deterministically pause the pump between ReadAsync returning 4,096 bytes and
        // acquiring _outLock so the direct child exits and the exit snapshot sees FIONREAD == 0 (snap=0).
        // The over-limit read (4,096 > 1,024) must still raise ProcessOutputLimitException on both streams.
        var file = Path.GetTempFileName();
        try
        {
            var data = new byte[4096];
            Array.Fill(data, (byte)0xE9);
            File.WriteAllBytes(file, data);

            var targetStream = useStderr ? ProcessOutputType.Err : ProcessOutputType.Out;
            var paused = 0;
            LaraNet.Core.Support.Process.TestAfterReadBeforeAccounting.Value = (type, _) =>
            {
                if (type == targetStream && Interlocked.Exchange(ref paused, 1) == 0)
                    Thread.Sleep(200);
            };
            try
            {
                string[] cmd = useStderr
                    ? ["/bin/sh", "-c", "exec /bin/cat \"$1\" >&2", "probe", file]
                    : ["/bin/cat", file];
                await Assert.ThrowsAsync<ProcessOutputLimitException>(() =>
                    LaraNet.Core.Support.Process.Command(cmd).MaxOutputBytes(1024).RunAsync());
            }
            finally
            {
                LaraNet.Core.Support.Process.TestAfterReadBeforeAccounting.Value = null;
            }
            Assert.Equal(1, Volatile.Read(ref paused));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ReadStraddlingExitSnapshotDeliversOwedPrefixWithoutDroppingItAsync()
    {
        // Regression for J2 (and J1 boundary): direct child writes 4,219 'x' bytes, then a detached writer
        // writes 4,096 'e' bytes AFTER the exit snapshot is taken and BEFORE the first callback returns.
        // At max=4218 and max=4219, async must throw ProcessOutputLimitException; at max=10000, async must
        // deliver all 4,219 owed 'x' bytes and zero 'e' bytes.
        var tempDir = Path.Combine(Path.GetTempPath(), $"laranet-j2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var goFile = Path.Combine(tempDir, "go");
            var doneFile = Path.Combine(tempDir, "done");
            string[] cmd = ["/usr/bin/env", "perl", "-MPOSIX", "-e",
                "$|=1; my ($go, $done) = @ARGV; print 'x' x 4219; if (!fork()) { POSIX::setsid(); my $t = 0; while (!-e $go && $t++ < 500) { select(undef,undef,undef,0.01); } print 'e' x 4096; open my $fh, '>', $done; close $fh; exit 0 } exit 0",
                goFile, doneFile];

            static void WaitForSnapshotThenTriggerDetached(ref InvokedProcess? handle, string goPath, string donePath)
            {
                var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                while (Volatile.Read(ref handle) is not { TestSnapshotTaken: true } && Stopwatch.GetTimestamp() < deadline)
                    Thread.Sleep(5);
                Assert.True(Volatile.Read(ref handle)?.TestSnapshotTaken == true, "Exit snapshot was not taken in time.");
                File.WriteAllText(goPath, "1");
                while (!File.Exists(donePath) && Stopwatch.GetTimestamp() < deadline)
                    Thread.Sleep(5);
                Assert.True(File.Exists(donePath), "Detached writer did not finish writing in time.");
            }

            foreach (var max in new[] { 4218, 4219 })
            {
                File.Delete(goFile);
                File.Delete(doneFile);
                var n = 0;
                InvokedProcess? handle = null;
                var started = LaraNet.Core.Support.Process.Command(cmd).MaxOutputBytes(max).Start((_, s) =>
                {
                    if (n == 0)
                        WaitForSnapshotThenTriggerDetached(ref handle, goFile, doneFile);
                    n += s.Length;
                });
                Volatile.Write(ref handle, started);
                using (started)
                {
                    await Assert.ThrowsAsync<ProcessOutputLimitException>(() => started.WaitAsync());
                }
            }

            File.Delete(goFile);
            File.Delete(doneFile);
            var cbChars = 0;
            InvokedProcess? okHandle = null;
            var okStarted = LaraNet.Core.Support.Process.Command(cmd).MaxOutputBytes(10_000).Start((_, s) =>
            {
                if (cbChars == 0)
                    WaitForSnapshotThenTriggerDetached(ref okHandle, goFile, doneFile);
                cbChars += s.Length;
            });
            Volatile.Write(ref okHandle, okStarted);
            using (okStarted)
            {
                var ok = await okStarted.WaitAsync();
                Assert.True(ok.Successful);
                Assert.Equal(4219, ok.Output.Count(c => c == 'x'));
                Assert.Equal(0, ok.Output.Count(c => c == 'e'));
                Assert.Equal(4219, cbChars);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SyncCallbackCrossingTimeoutAfterChildExitDoesNotThrow()
    {
        // Regression: when a sync callback runs past Timeout after the direct child and its group have already exited,
        // Run() must recheck exit state before throwing total ProcessTimedOutException (matching async F2 semantics).
        string[] cmd = ["/usr/bin/env", "perl", "-e", "$|=1; print 'ok'; exit 0"];
        var seen = new System.Text.StringBuilder();
        var res = LaraNet.Core.Support.Process.Command(cmd).Timeout(0.25).Run((t, c) =>
        {
            if (t == ProcessOutputType.Out)
            {
                seen.Append(c);
                Thread.Sleep(450);
            }
        });
        Assert.True(res.Successful);
        Assert.Equal("ok", res.Output);
        Assert.Equal("ok", seen.ToString());
    }

    [Fact]
    public async Task ProcessFakeReachesAcrossAsyncHelpersAndIntegratesWithTestApplication()
    {
        // Regression for M3 (probe F1): fake started inside an async helper must still intercept caller!
        static async Task<ProcessFake> StartFakeAsync()
        {
            await Task.Yield();
            return ProcessFake.Start().PreventStrayProcesses();
        }

        using (var asyncFake = await StartFakeAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LaraNet.Core.Support.Process.RunAsync(["/bin/echo", "REAL PROCESS MUST NOT RUN"]));
            asyncFake.AssertNothingRan();
        }

        // ProcessFake.Fake(TestApplication) tracks and disposes with the app
        await using (var app = TestApplication.Create(new ApplicationBuilder()))
        {
            var appFake = ProcessFake.Fake(app).PreventStrayProcesses().Stub("git*", ProcessFake.Result("main\n"));
            var branch = await LaraNet.Core.Support.Process.RunAsync("git branch --show-current");
            Assert.Equal("main\n", branch.Output);
            appFake.AssertRan("git*");
        }

        // Regression for N5: out-of-order disposal (A, B, dispose A, dispose B) must restore real execution
        var fakeA = ProcessFake.Start().PreventStrayProcesses();
        var fakeB = ProcessFake.Start();
        fakeA.Dispose();
        fakeB.Dispose();
        var realAfterOrder = await LaraNet.Core.Support.Process.RunAsync(["/bin/echo", "real-after-order"]);
        Assert.Equal("real-after-order", realAfterOrder.Output.Trim());

        // Stubs, sequences, descriptions and assertions
        var chunks = new List<(ProcessOutputType Type, string Data)>();
        using var fake = ProcessFake.Start()
            .PreventStrayProcesses()
            .Stub("git status*", ProcessFake.Result("clean\n"))
            .Stub("deploy*", ProcessFake.Sequence()
                .Push("step1\n")
                .Push(ProcessFake.Describe().Output("step2\n").ErrorOutput("warn\n").ExitCode(1)));

        var r1 = await LaraNet.Core.Support.Process.RunAsync("git status --short");
        Assert.Equal("clean\n", r1.Output);

        var d1 = await LaraNet.Core.Support.Process.RunAsync("deploy prod", (t, s) => chunks.Add((t, s)));
        Assert.Equal("step1\n", d1.Output);

        var d2 = await LaraNet.Core.Support.Process.RunAsync("deploy prod", (t, s) => chunks.Add((t, s)));
        Assert.True(d2.Failed);
        Assert.Equal("step2\n", d2.Output);
        Assert.Equal("warn\n", d2.ErrorOutput);
        Assert.Single(chunks, c => c.Type == ProcessOutputType.Err && c.Data == "warn\n");
        Assert.Single(chunks, c => c.Type == ProcessOutputType.Out && c.Data == "step2\n");

        await Assert.ThrowsAsync<InvalidOperationException>(() => LaraNet.Core.Support.Process.RunAsync("unregistered cmd"));

        fake.AssertRan("git status*");
        fake.AssertRanTimes("deploy*", 2);
        fake.AssertDidntRun("rm*");
    }

    [Fact]
    public async Task ConcurrencyRunsInOrderAndDeferRunsAfterScopeAndReportsErrors()
    {
        var results = await Concurrency.RunAsync(() => 1, () => 2, () => 3);
        Assert.Equal([1, 2, 3], results);

        var sync = Concurrency.Sync(() => "a", () => "b");
        Assert.Equal(["a", "b"], sync);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Concurrency.RunAsync<int>(() => 1, () => throw new InvalidOperationException("boom")));

        // Regression for M11:
        // 1. Inside BeginScope, deferred callbacks do NOT run until FlushAsync/DisposeAsync,
        //    and they do NOT capture the caller's AsyncLocal ExecutionContext.
        var asyncLocal = new AsyncLocal<string?> { Value = "request-scoped" };
        string? observedAsyncLocal = "not-run";
        var ran = 0;

        await using (var scope = Concurrency.BeginScope())
        {
            Concurrency.Defer(() =>
            {
                observedAsyncLocal = asyncLocal.Value;
                Interlocked.Increment(ref ran);
            });
            // Must NOT have started concurrently while the scope is still open
            Assert.Equal(0, ran);
            Assert.Equal(1, scope.PendingCount);
        }
        Assert.Equal(1, ran);
        Assert.Null(observedAsyncLocal);

        // 2. Unhandled exceptions are NEVER swallowed: reported to ExceptionHandler / UnhandledException event
        var reported = new List<Exception>();
        void OnUnhandled(Exception ex) => reported.Add(ex);
        Concurrency.UnhandledException += OnUnhandled;
        try
        {
            await using (Concurrency.BeginScope())
            {
                Concurrency.Defer(() => throw new InvalidOperationException("unhandled-defer"));
            }
        }
        finally
        {
            Concurrency.UnhandledException -= OnUnhandled;
        }
        Assert.Contains(reported, e => e is InvalidOperationException && e.Message == "unhandled-defer");

        // 3. Explicit onError callback receives the exception
        Exception? captured = null;
        Concurrency.Defer(() => throw new InvalidOperationException("handled-defer"), ex => captured = ex);
        await Concurrency.DrainAsync();
        Assert.IsType<InvalidOperationException>(captured);

        // 4. Defer(HttpResponse, ...) registers via OnCompleted
        var httpContext = new DefaultHttpContext();
        var onCompletedRan = false;
        var completedFeature = new RecordingResponseFeature();
        httpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(completedFeature);
        Concurrency.Defer(httpContext.Response, () => onCompletedRan = true);
        Assert.False(onCompletedRan);
        await completedFeature.FireOnCompletedAsync();
        Assert.True(onCompletedRan);

        // 5. DrainOnShutdown hooks IHostApplicationLifetime.ApplicationStopping
        using var lifetime = new TestHostLifetime();
        using var reg = Concurrency.DrainOnShutdown(lifetime);
        var shutdownRan = false;
        Concurrency.Defer(async () =>
        {
            await Task.Delay(30);
            shutdownRan = true;
        });
        lifetime.TriggerStopping();
        Assert.True(shutdownRan);
    }

    private sealed class RecordingResponseFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _callbacks = [];
        public override void OnCompleted(Func<object, Task> callback, object state) => _callbacks.Add((callback, state));
        public async Task FireOnCompletedAsync()
        {
            foreach (var (cb, state) in _callbacks)
                await cb(state);
        }
    }

    private sealed class TestHostLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void TriggerStopping() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }
}
