using RecBox.Core.Audio;
using RecBox.Core.Session;
using RecBox.Core.Transcription;
using Xunit;

namespace RecBox.Tests;

/// <summary>
/// A save holds saving.lock open in its folder. Another RecBox process must then leave the folder's .tmp files alone
/// and must not resume its interim "interrupted" transcript; a marker a crash left behind does not count.
/// </summary>
public sealed class SavingMarkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recbox-tests", "mark-" + Guid.NewGuid().ToString("N"));
    private readonly string _dir;

    public SavingMarkerTests()
    {
        _dir = Path.Combine(_root, "2026-12-17_10-00-00");
        Directory.CreateDirectory(_dir);
        new SessionManifest { Transcript = new TranscriptInfo { Status = "interrupted" } }.Save(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "mic.opus.tmp"), new byte[] { 1, 2, 3 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private FileStream HoldMarker() => new(Path.Combine(_dir, SessionFinalizer.SavingMarkerName), FileMode.Create,
        FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    [Fact]
    public void AFolderSavedElsewhere_KeepsItsTmp_AndIsNotResumed()
    {
        using (HoldMarker())
        {
            Assert.True(SessionFinalizer.IsBeingSaved(_dir));
            Assert.Empty(SessionFinalizer.RemoveStrayTemp(_dir));
            Assert.True(File.Exists(Path.Combine(_dir, "mic.opus.tmp")));
            Assert.DoesNotContain(_dir, TranscriptionService.InterruptedSessions(_root));
        }
        Assert.False(File.Exists(Path.Combine(_dir, SessionFinalizer.SavingMarkerName)));
        Assert.False(SessionFinalizer.IsBeingSaved(_dir));
        Assert.Contains(_dir, TranscriptionService.InterruptedSessions(_root));
        Assert.Equal(new[] { "mic.opus.tmp" }, SessionFinalizer.RemoveStrayTemp(_dir));
    }

    [Fact]
    public void AMarkerLeftByACrash_DoesNotCount_AndIsRemoved()
    {
        var marker = Path.Combine(_dir, SessionFinalizer.SavingMarkerName);
        File.WriteAllText(marker, "");
        Assert.False(SessionFinalizer.IsBeingSaved(_dir));
        Assert.False(File.Exists(marker));
        Assert.Contains(_dir, TranscriptionService.InterruptedSessions(_root));
    }
    [Fact]
    public void AMarkerHeldBriefly_ByAnotherCheck_IsTakenAfterIt()
    {
        var marker = Path.Combine(_dir, SessionFinalizer.SavingMarkerName);
        File.WriteAllText(marker, "");
        var check = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(150); check.Dispose(); });
        var hold = typeof(SessionFinalizer).GetMethod("HoldSavingMarker", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        using var held = (FileStream?)hold.Invoke(null, new object[] { _dir });
        release.Wait();
        Assert.NotNull(held);
        Assert.True(SessionFinalizer.IsBeingSaved(_dir));
    }
}
