namespace PackIt.Core;

/// <summary>Other programs, such as virus scanners, can hold a new or changed file open for a moment.</summary>
public static class BusyFile
{
    /// <summary>Does something with a file, and tries again for about a second if another program is using it.</summary>
    public static void Retry(Action action)
    {
        const int accessDenied = 5, sharingViolation = 32, lockViolation = 33;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 12 && (ex.HResult & 0xFFFF) is accessDenied or sharingViolation or lockViolation)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>Deletes a temporary file. Failing is not worth an error, which would also hide why the work itself failed.</summary>
    public static void DeleteTemporary(string path)
    {
        try { Retry(() => File.Delete(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use after all that time */ }
    }
}
