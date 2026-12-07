using System.Diagnostics;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>1.3.3 round 3: the live audio context per piece, the run-hidden GPU guard's busy list, the worker priority.</summary>
public class GpuLoadTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(4.0)]
    [InlineData(8.0)]
    [InlineData(20.0)]
    public void AudioContext_CoversPieceWithMargin_BelowFullWindow(double seconds)
    {
        var ctx = LiveAudioContext.For(seconds);
        Assert.True(ctx >= seconds * LiveAudioContext.FramesPerSecond, $"{seconds} s -> {ctx}");
        Assert.True(ctx < LiveAudioContext.Full, $"{seconds} s -> {ctx}");
    }

    [Fact]
    public void AudioContext_FourSecondPiece_IsNotA30SecondEncode()
    {
        Assert.True(LiveAudioContext.For(4) <= LiveAudioContext.Full / 4);
    }

    [Theory]
    [InlineData(30.0)]
    [InlineData(45.0)]
    public void AudioContext_LongPiece_KeepsFullWindow(double seconds) =>
        Assert.Equal(LiveAudioContext.Full, LiveAudioContext.For(seconds));

    [Fact]
    public void AudioContext_Guard_EmptyOrNoSpeech_DecodesAgain()
    {
        Assert.True(LiveAudioContext.NeedsFullWindow(new List<WorkerSegment>()));
        Assert.True(LiveAudioContext.NeedsFullWindow(new List<WorkerSegment> { new() { Text = "  " } }));
        Assert.True(LiveAudioContext.NeedsFullWindow(new List<WorkerSegment> { new() { Text = "xin chao", NoSpeech = 0.9f } }));
        Assert.False(LiveAudioContext.NeedsFullWindow(new List<WorkerSegment> { new() { Text = "xin chao", NoSpeech = 0.05f } }));
    }

    [Fact]
    public void Priority_LiveWorkerNormal_TranscriptWorkerBelowNormal()
    {
        Assert.Equal(ProcessPriorityClass.Normal, WorkerPriority.For(live: true));
        Assert.Equal(ProcessPriorityClass.BelowNormal, WorkerPriority.For(live: false));
    }

    [Theory]
    [InlineData("RecBox.exe", "\"C:\\x\\RecBox.exe\" --live-worker --model m", true)]
    [InlineData("RecBox.exe", "RecBox.exe --replay D:\\copy --speed 1", true)]
    [InlineData("python.exe", "python live.py --vad --lang auto", true)]
    [InlineData("RecBox.exe", "\"C:\\x\\RecBox.exe\"", false)]
    [InlineData("brave.exe", "brave.exe --type=gpu-process", false)]
    [InlineData("llama-server.exe", "llama-server.exe -m model.gguf", false)]
    [InlineData("python.exe", "python other.py", false)]
    public void GpuGuard_BusyOnlyForSpeechJobs(string name, string commandLine, bool busy)
    {
        var script = Path.Combine(RepoRoot(), "tools", "run-hidden.ps1");
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-BusyTestName", name, "-BusyTestCommandLine", commandLine })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(30000));
        Assert.Equal(0, p.ExitCode);
        Assert.Equal(busy, output.Contains("busy: ", StringComparison.Ordinal));
    }

    [Fact]
    public void GpuGuard_DoesNotCountNvidiaComputeApps()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "run-hidden.ps1"));
        Assert.DoesNotContain("--query-compute-apps", text);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
