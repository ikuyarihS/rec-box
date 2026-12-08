namespace RecBox.Core.Transcription;

/// <summary>
/// Files a replay replaces in its copy folder (1.3.4 round d, r2 NOTE 7): an earlier replay's kit file is removed even
/// when it is read-only, and a file that cannot be removed never crashes the replay.
/// </summary>
public static class ReplayFiles
{
    /// <summary>Removes <paramref name="path"/> (read-only too). Null when it is gone (or never was), else why it stays.</summary>
    public static string? TryRemove(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.IsReadOnly) info.IsReadOnly = false;
            info.Delete();
            return null;
        }
        catch (IOException ex) { return ex.Message; }
        catch (UnauthorizedAccessException ex) { return ex.Message; }
        catch (System.Security.SecurityException ex) { return ex.Message; }
    }
}
