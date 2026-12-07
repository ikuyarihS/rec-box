using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>The echo check before decode when live text is behind: a piece older than the history is Unchecked, never "not an echo".</summary>
public class EchoHistoryTests
{
    private const int Rate = 16000;

    // speech-like system audio: 100 ms blocks of noise at varying loudness, some silent
    private static float[] Speaker(int seconds)
    {
        var rnd = new Random(1);
        var s = new float[seconds * Rate];
        for (var i = 0; i < s.Length; i++)
        {
            var block = i / 1600;
            var amp = block % 3 == 0 ? 0f : 0.05f + 0.3f * (block % 5) / 5f;
            s[i] = amp * (float)(rnd.NextDouble() * 2 - 1);
        }
        return s;
    }

    // the mic hears the speakers 0.1 s later, quieter
    private static float[] MicEcho(float[] speaker, double startSeconds, double seconds)
    {
        var at = (int)(startSeconds * Rate);
        var mic = new float[(int)(seconds * Rate)];
        for (var i = 0; i < mic.Length; i++) mic[i] = 0.3f * speaker[at + i - 1600];
        return mic;
    }

    [Fact]
    public void Echo_IsFound_WhileTheHistoryCoversThePiece()
    {
        var h = new AudioHistory(30);
        var sys = Speaker(10);
        h.Write(0, sys);
        Assert.Equal(EchoVerdict.Echo, EchoGate.Check(h, 5.0, MicEcho(sys, 5.0, 2.0), out _));
    }

    [Fact]
    public void Piece_OlderThanTheHistory_IsUnchecked_NotReadAsSilence()
    {
        var h = new AudioHistory(30);
        var sys = Speaker(10);
        h.Write(0, sys);
        var mic = MicEcho(sys, 5.0, 2.0);
        h.Write(sys.Length, new float[40 * Rate]); // live text 40 s behind: the piece's system audio was overwritten
        Assert.Equal(EchoVerdict.Unchecked, EchoGate.Check(h, 5.0, mic, out var score));
        Assert.Equal(0, score);
    }

    [Fact]
    public void Piece_WhoseSystemAudioIsNotWrittenYet_IsPending()
    {
        var h = new AudioHistory(30);
        var sys = Speaker(10);
        h.Write(0, sys[..(6 * Rate)]);
        Assert.Equal(EchoVerdict.Pending, EchoGate.Check(h, 5.0, MicEcho(sys, 5.0, 2.0), out _));
    }

    [Fact]
    public void LiveHistory_CoversTwoMinutesBehind()
    {
        Assert.True(EchoGate.HistorySeconds >= 120);
        var h = new AudioHistory(EchoGate.HistorySeconds);
        var sys = Speaker(10);
        h.Write(0, sys);
        var mic = MicEcho(sys, 5.0, 2.0);
        h.Write(sys.Length, new float[100 * Rate]); // 100 s behind: still covered
        Assert.Equal(EchoVerdict.Echo, EchoGate.Check(h, 5.0, mic, out _));
    }
}
