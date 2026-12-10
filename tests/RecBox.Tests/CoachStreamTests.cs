using RecBox.Core.Coaching;
using Xunit;

namespace RecBox.Tests;

/// <summary>1.3.5: the coach's Claude Code session kept warm with a spare, and the replay's cue delay numbers.</summary>
public sealed class CoachStreamTests
{
    private sealed class FakePipe(int id, bool broken) : ICoachPipe
    {
        private readonly Queue<string> _out = new();
        public int Id { get; } = id;
        public int Turns;
        public volatile bool Dead;
        public volatile bool Disposed;
        public bool Alive => !Dead && !Disposed;

        public Task SendAsync(string line, CancellationToken ct)
        {
            Assert.Contains("\"type\":\"user\"", line);
            Turns++;
            if (!broken)
            {
                _out.Enqueue("{\"type\":\"system\",\"subtype\":\"init\"}");
                _out.Enqueue("{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"LOG: pipe " + Id + " turn " + Turns +
                             "\",\"usage\":{\"input_tokens\":100,\"output_tokens\":5}}");
            }
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct) => Task.FromResult(_out.Count > 0 ? _out.Dequeue() : null);
        public void Dispose() => Disposed = true;
    }

    /// <summary>A session that holds its answer until cancelled (a CLI that waits for stdin EOF in stream-json mode).</summary>
    private sealed class HangPipe : ICoachPipe
    {
        public volatile bool Disposed;
        public bool Alive => !Disposed;
        public Task SendAsync(string line, CancellationToken ct) => Task.CompletedTask;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task SessionThatHoldsItsAnswer_TurnTimeoutIsAFailure_WakeGoesAsOnePlainCall_InsideTheWakesDeadline()
    {
        var once = new OnceFake();
        using var p = new ClaudeStreamProvider(once, _ => new HangPipe())
        {
            TurnTimeout = TimeSpan.FromMilliseconds(300), RespawnBase = TimeSpan.FromMilliseconds(10), RespawnMax = TimeSpan.FromMilliseconds(40),
        };
        p.Warm("sys");
        for (var i = 0; i < 4; i++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await p.CompleteAsync("sys", $"wake {i}", deadline.Token);
            Assert.Equal("LOG: once", r.Text);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"wake took {sw.Elapsed.TotalSeconds:0.0} s");
        }
        Assert.Equal(4, once.Calls);
        Assert.Equal(4, p.Fallbacks);
        Assert.True(p.SessionTurns >= 1, $"session turns: {p.SessionTurns}");
        Assert.Equal(p.SessionTurns, p.FailedCalls); // every turn ran out of time, every plain call answered
        Assert.Equal(p.SessionTurns + 4, p.ModelCalls);
    }

    [Fact]
    public async Task WakeDeadlineSpentInTheSession_NoPlainCallWithASecondDeadline()
    {
        var once = new OnceFake();
        using var p = new ClaudeStreamProvider(once, _ => new HangPipe()); // turn limit 30 s: longer than this wake's deadline
        p.Warm("sys");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.CompleteAsync("sys", "wake", deadline.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"the wake held the coach {sw.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(0, once.Calls);
        Assert.Equal(0, p.Fallbacks);
        Assert.Equal(1, p.FailedCalls);
        Assert.Equal(1, p.SessionFailures);
    }

    /// <summary>A session whose kill takes 2 s (a Claude Code tree that is slow to end).</summary>
    private sealed class SlowKillPipe(FakePipe inner) : ICoachPipe
    {
        public volatile bool Disposed;
        public bool Alive => !Disposed && inner.Alive;
        public Task SendAsync(string line, CancellationToken ct) => inner.SendAsync(line, ct);
        public Task<string?> ReadLineAsync(CancellationToken ct) => inner.ReadLineAsync(ct);
        public void Dispose() { Thread.Sleep(2000); Disposed = true; }
    }

    [Fact]
    public async Task Dispose_KillsOffTheCallersThread_AndOutOfTheLock()
    {
        var pipes = new List<SlowKillPipe>();
        var p = new ClaudeStreamProvider(new OnceFake(), _ => { lock (pipes) { var s = new SlowKillPipe(new FakePipe(pipes.Count + 1, false)); pipes.Add(s); return s; } });
        p.Warm("sys");
        await p.CompleteAsync("sys", "wake", CancellationToken.None); // the live session plus a spare
        WaitFor(() => p.SessionsStarted == 2);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        p.Dispose(); // what pause does on the UI thread
        Assert.True(sw.ElapsedMilliseconds < 500, $"Dispose blocked {sw.ElapsedMilliseconds} ms");
        sw.Restart();
        _ = p.SessionFailures; // takes the provider lock: free while the kills run
        Assert.True(sw.ElapsedMilliseconds < 500, $"the lock was held {sw.ElapsedMilliseconds} ms");
        WaitFor(() => { lock (pipes) return pipes.All(x => x.Disposed); });
    }

    [Fact]
    public async Task ClosedThenCancelled_IsNotAFailure_NoPlainCall()
    {
        var once = new OnceFake();
        using var p = new ClaudeStreamProvider(once, _ => new HangPipe());
        p.Warm("sys");
        using var cts = new CancellationTokenSource();
        var call = p.CompleteAsync("sys", "wake", cts.Token);
        await Task.Delay(300);
        p.Dispose(); // pause or Stop: the coach closes the provider, then cancels the call
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, once.Calls);
        Assert.Equal(0, p.Fallbacks);
        Assert.Equal(0, p.FailedCalls);
        Assert.Equal(0, p.SessionFailures);
    }

    private sealed class OnceFake : ICoachProvider
    {
        public int Calls;
        public string Name => "Claude Code";
        public string Model => "";
        public bool IsLocal => false;

        public Task<CoachReply> CompleteAsync(string system, string user, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new CoachReply("LOG: once", 1, 1));
        }
    }

    private static (ClaudeStreamProvider p, List<FakePipe> pipes, OnceFake once) Make(bool broken = false)
    {
        var pipes = new List<FakePipe>();
        var once = new OnceFake();
        var p = new ClaudeStreamProvider(once, _ =>
        {
            lock (pipes)
            {
                var f = new FakePipe(pipes.Count + 1, broken);
                pipes.Add(f);
                return f;
            }
        });
        return (p, pipes, once);
    }

    private static void WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < until) Thread.Sleep(10);
        Assert.True(done(), "timed out");
    }

    [Fact]
    public async Task WarmSession_AnswersEveryWake_NoColdStartPerWake()
    {
        var (p, pipes, once) = Make();
        using var _ = p;
        p.Warm("sys");
        var r1 = await p.CompleteAsync("sys", "wake 1", CancellationToken.None);
        var r2 = await p.CompleteAsync("sys", "wake 2", CancellationToken.None);
        Assert.Contains("pipe 1 turn 1", r1.Text);
        Assert.Contains("pipe 1 turn 2", r2.Text);
        Assert.Equal(100, r2.InputTokens);
        Assert.Equal(0, once.Calls);
        WaitFor(() => p.SessionsStarted == 2); // the warm spare
        Assert.False(pipes[1].Disposed);
    }

    [Fact]
    public async Task DeadSession_IsSwappedForTheWarmSpare()
    {
        var (p, pipes, once) = Make();
        using var _ = p;
        p.Warm("sys");
        await p.CompleteAsync("sys", "wake 1", CancellationToken.None);
        WaitFor(() => p.SessionsStarted == 2);
        pipes[0].Dead = true;
        var r = await p.CompleteAsync("sys", "wake 2", CancellationToken.None);
        Assert.Contains("pipe 2 turn 1", r.Text);
        Assert.True(pipes[0].Disposed);
        Assert.Equal(0, once.Calls);
    }

    [Fact]
    public async Task Session_IsRotatedAfterTurnsPerSession()
    {
        var (p, _, _) = Make();
        using var __ = p;
        p.Warm("sys");
        CoachReply last = new("", 0, 0);
        for (var i = 0; i <= ClaudeStreamProvider.TurnsPerSession; i++)
            last = await p.CompleteAsync("sys", $"wake {i}", CancellationToken.None);
        Assert.Contains("pipe 2 turn 1", last.Text);
    }

    [Fact]
    public async Task BrokenSession_WakeGoesAsOnePlainCall()
    {
        var (p, pipes, once) = Make(broken: true);
        using var _ = p;
        p.Warm("sys");
        var r = await p.CompleteAsync("sys", "wake", CancellationToken.None);
        Assert.Equal("LOG: once", r.Text);
        Assert.Equal(1, once.Calls);
        Assert.True(pipes[0].Disposed);
    }

    [Fact]
    public async Task Dispose_ClosesBothSessions()
    {
        var (p, pipes, _) = Make();
        p.Warm("sys");
        await p.CompleteAsync("sys", "wake", CancellationToken.None);
        WaitFor(() => p.SessionsStarted == 2);
        p.Dispose();
        WaitFor(() => pipes.All(x => x.Disposed));
    }

    [Fact]
    public void StreamArguments_KeepTheLeanFlags()
    {
        var a = ClaudeProcessPipe.Arguments("claude-haiku-5-5", "sys.md");
        var s = string.Join(" ", a);
        Assert.Contains("--input-format stream-json", s);
        Assert.Contains("--output-format stream-json", s);
        Assert.Contains("--verbose", a);
        Assert.Contains("--model", a);
        Assert.Equal(string.Join(" ", ClaudeCliProvider.Arguments("claude-haiku-5-5", "sys.md").Skip(3)), string.Join(" ", a.Skip(6)));
    }

    [Theory]
    [InlineData("{\"type\":\"result\",\"result\":\"SKIP\"}", true)]
    [InlineData("{\"type\":\"assistant\"}", false)]
    [InlineData("not json", false)]
    public void IsResult_ReadsTheEndOfATurn(string line, bool expected) => Assert.Equal(expected, ClaudeStreamProvider.IsResult(line));

    [Fact]
    public void Report_GivesWakesCallsAndCueDelayPercentiles()
    {
        var t = new[]
        {
            new CoachWakeTiming(10, 12.5, 2.0, 1),
            new CoachWakeTiming(20, 22.5, 1.5, 0),
            new CoachWakeTiming(30, 33.0, 3.0, 1),
        };
        Assert.Equal(4.5, t[0].Delay, 3);
        var r = CoachDelays.Report(5, 3, 1, 1, "in 300, out 15", t);
        Assert.Contains("5 wake(s), 3 model call(s) (1 failed, 1 plain fallback(s)); ", r);
        Assert.Contains("cue delay (speech end to cue) p50 4.5 s, p95 6.0 s over 2 cue(s)", r);
        Assert.Contains("in 300, out 15", r);
    }

    private sealed class WarmFake : ICoachProvider, ICoachWarm
    {
        public string? Warmed;
        public string Name => "fake";
        public string Model => "";
        public bool IsLocal => true;
        public void Warm(string system) => Warmed = system;
        public Task<CoachReply> CompleteAsync(string system, string user, CancellationToken ct) => Task.FromResult(new CoachReply("SKIP", 1, 1));
    }

    [Fact]
    public async Task Engine_WarmsAtStart_AndTimesEachWakeFromSpeechEnd()
    {
        var now = TimeSpan.Zero;
        var provider = new WarmFake();
        using var engine = new CoachEngine(new CoachOptions
        {
            Provider = provider,
            Setup = CoachSetup.From(new CoachSettings()),
            Clock = () => now,
            AutoPump = false,
        });
        Assert.False(string.IsNullOrEmpty(provider.Warmed));
        now = TimeSpan.FromSeconds(10);
        engine.Post(new CoachLine(now, "Others", "How much does the 300 unit plan cost per month?", SpeechEnd: TimeSpan.FromSeconds(9)));
        var due = engine.DueAt;
        Assert.NotNull(due);
        now = due!.Value;
        engine.Pump();
        await engine.WhenIdleAsync();
        var timing = Assert.Single(engine.Timings);
        Assert.Equal(9, timing.SpeechEnd, 3);
        Assert.Equal(due.Value.TotalSeconds, timing.Started, 3);
        Assert.True(timing.Delay >= due.Value.TotalSeconds - 9);
    }

    [Fact]
    public async Task FailingSessions_AreRespawnedWithBackoff_NeverGivenUp_PlainOnlyForTheFailedWake()
    {
        // the kit's listener: a failed session is respawned with backoff, never given up for the rest of the meeting
        var once = new OnceFake();
        var pipes = new List<FakePipe>();
        using var p = new ClaudeStreamProvider(once, _ =>
        {
            lock (pipes)
            {
                var f = new FakePipe(pipes.Count + 1, pipes.Count < 4); // 4 broken sessions in a row, then healthy ones
                pipes.Add(f);
                return f;
            }
        }) { RespawnBase = TimeSpan.FromMilliseconds(20), RespawnMax = TimeSpan.FromMilliseconds(80) };
        p.Warm("sys");
        string? answered = null;
        var wakes = 0;
        while (answered is null && wakes < 40)
        {
            wakes++;
            var r = await p.CompleteAsync("sys", $"wake {wakes}", CancellationToken.None);
            if (r.Text.Contains("pipe ")) answered = r.Text;
            else Assert.Equal("LOG: once", r.Text);
            await Task.Delay(100);
        }
        Assert.NotNull(answered); // a healthy session answers again after 4 failures in a row
        Assert.Contains("pipe 5 turn 1", answered);
        Assert.Equal(wakes - 1, once.Calls); // each failed wake got one plain call, the answered wake none
        Assert.Equal(4, p.FailedCalls);
        Assert.Equal(0, p.SessionFailures); // the answer reset the run of failures
        var next = await p.CompleteAsync("sys", "after", CancellationToken.None);
        Assert.Contains("pipe 5 turn 2", next.Text);
        Assert.Equal(wakes - 1, once.Calls);
    }

    [Fact]
    public async Task Replay_ReportsRealModelCalls_AFailedTurnPlusItsPlainCallIsTwo()
    {
        var (p, _, once) = Make(broken: true);
        using var _p = p;
        var lines = new List<CoachLine>
        {
            new(TimeSpan.FromSeconds(60), "Others", "How much does the 300 unit plan cost per month?", SpeechEnd: TimeSpan.FromSeconds(59)),
        };
        var said = new List<string>();
        var dir = Path.Combine(Path.GetTempPath(), "recbox-calls-" + Guid.NewGuid().ToString("N"));
        try
        {
            var snap = await CoachReplay.RunAsync(lines, new CoachSettings { Enabled = true }, p, dir, "t", say: said.Add);
            Assert.StartsWith("coach replay: 1 wake(s), 2 model call(s) (1 failed, 1 plain fallback(s)); ", Assert.Single(said));
            Assert.Equal(2, snap.Calls);
            Assert.Equal(1, snap.Failures);
            Assert.Equal(1, once.Calls);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Gate1B3_NeverWarmed_TranslatorCallsArePlain_AndStartNoSession()
    {
        var (p, pipes, once) = Make();
        using var _p = p;
        var r = await p.CompleteAsync("translate", "line", CancellationToken.None);
        Assert.Equal("LOG: once", r.Text);
        await Task.Delay(200);
        Assert.Equal(0, p.SessionsStarted);
        p.Warm("sys");
        await p.CompleteAsync("sys", "wake", CancellationToken.None);
        WaitFor(() => p.SessionsStarted == 2);
        await p.CompleteAsync("translate", "line 2", CancellationToken.None);
        Assert.Equal(2, once.Calls);
        Assert.False(pipes[0].Disposed); // the coach's session stays
    }

    [Fact]
    public void Gate1B2_PausedCoach_KeepsNoSession_OnAgainWarmsBack()
    {
        var (p, pipes, _) = Make();
        using var _p = p;
        using var engine = new CoachEngine(new CoachOptions
        {
            Provider = p,
            Setup = CoachSetup.From(new CoachSettings()),
            Clock = () => TimeSpan.Zero,
            AutoPump = false,
        });
        WaitFor(() => p.SessionsStarted == 1);
        engine.Paused = true;
        WaitFor(() => { lock (pipes) return pipes.All(x => x.Disposed); });
        engine.Paused = false;
        WaitFor(() => p.SessionsStarted == 2);
        lock (pipes) Assert.False(pipes[^1].Disposed);
    }

    [Fact]
    public void Gate1B2_SessionProcess_IsInTheJob_AndInTheKillAtExitList()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "recbox-g1b2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "claude.cmd");
            File.WriteAllText(exe, "@echo off\r\nping -n 30 127.0.0.1 >nul\r\n");
            var pipe = ClaudeProcessPipe.Start(exe, "", "sys");
            var pid = pipe.ProcessId;
            try
            {
                Assert.True(pipe.Alive);
                Assert.True(CliRunner.Tracks(pid));
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                Assert.True(IsProcessInJob(proc.Handle, IntPtr.Zero, out var inJob));
                Assert.True(inJob);
            }
            finally
            {
                pipe.Dispose();
            }
            Assert.False(CliRunner.Tracks(pid));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    [Fact]
    public async Task Gate1B6_LaterTriggerJoiningTheWake_DelayFromTheFirstSpeechEnd()
    {
        var now = TimeSpan.FromSeconds(10);
        var provider = new WarmFake();
        using var engine = new CoachEngine(new CoachOptions
        {
            Provider = provider,
            Setup = CoachSetup.From(new CoachSettings()),
            Clock = () => now,
            AutoPump = false,
        });
        engine.Post(new CoachLine(now, "Others", "How much does the 300 unit plan cost per month?", SpeechEnd: TimeSpan.FromSeconds(9)));
        now = TimeSpan.FromSeconds(12.2);
        engine.Post(new CoachLine(now, "Others", "And when can the 50 devices ship to Hanoi?", SpeechEnd: TimeSpan.FromSeconds(12)));
        now = engine.DueAt!.Value;
        engine.Pump();
        await engine.WhenIdleAsync();
        Assert.Equal(1, engine.Wakes);
        var timing = Assert.Single(engine.Timings);
        Assert.Equal(9, timing.SpeechEnd, 3);
    }
}
