using System.Runtime.InteropServices;

namespace RecBox.Core.Transcription;

/// <summary>
/// Tells a speech worker that was ended from outside (a Windows restart or sign-out, RecBox closing) from one that
/// failed. The first is "interrupted": it says nothing about the graphics card, so nothing is retried on the processor
/// and the transcript resumes at the next start.
/// </summary>
public static class WorkerStop
{
    private const int SmShuttingDown = 0x2000;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static volatile bool _closing;

    /// <summary>True while Windows ends this session (restart, shutdown, sign-out). Tests swap it.</summary>
    internal static Func<bool> WindowsEnding { get; set; } = () => GetSystemMetrics(SmShuttingDown) != 0;

    /// <summary>RecBox is closing (or, with false, stays open after all): a worker that ends from now on was interrupted.</summary>
    public static void AppClosing(bool closing = true) => _closing = closing;

    /// <summary>RecBox is closing or Windows ends the session: no worker is started or blamed any more.</summary>
    public static bool Ending => _closing || WindowsEnding();

    /// <summary>
    /// The exit codes Windows leaves when a process is ended from outside: 0x40010004 (ended with its session), 0x40010005 and
    /// 0xC000013A (its console closed), 0xC000026B (started while Windows shuts down); and the worker's own "RecBox closed".
    /// </summary>
    public static bool FromOutside(int? exitCode) =>
        exitCode is { } c && (c == WorkerExit.ParentGone || (uint)c is 0x40010004 or 0x40010005 or 0xC000013A or 0xC000026B);

    /// <summary>The worker never came to life (-1, or 0xC0000142: Windows could not start it), so it never touched the graphics card.</summary>
    public static bool NeverStarted(int? exitCode) => exitCode is { } c && (c == -1 || (uint)c == 0xC0000142);

    /// <summary>A worker that did not finish was interrupted, not broken.</summary>
    public static bool Interrupted(int? exitCode) => FromOutside(exitCode) || Ending;
}
