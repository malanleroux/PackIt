using System.Security.Cryptography;
using System.Text;

namespace PackIt.Core;

/// <summary>
/// Lets one PackIt at a time change a zip. Without it, two that add to the same zip would each start from the same old one, and
/// the last to finish would throw away what the other added.
/// </summary>
public sealed class ZipTurn : IDisposable
{
    private readonly Mutex _mutex;

    private ZipTurn(Mutex mutex) => _mutex = mutex;

    /// <summary>Waits until it is this one's turn. The same thread may take it again, and must also be the one that ends it.</summary>
    public static ZipTurn Take(string zipPath, IProgress<ProgressInfo>? progress = null, CancellationToken token = default)
    {
        var id = SHA256.HashData(Encoding.Unicode.GetBytes(Path.GetFullPath(zipPath).ToUpperInvariant()));
        var mutex = new Mutex(false, "PackIt-" + Convert.ToHexString(id));
        try
        {
            if (!Wait(mutex, 0, token))
            {
                progress?.Report(new ProgressInfo(T("Waiting for another PackIt window that uses this zip..."), 0, 0));
                Wait(mutex, Timeout.Infinite, token);
            }
            return new ZipTurn(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private static bool Wait(Mutex mutex, int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var which = WaitHandle.WaitAny([mutex, token.WaitHandle], milliseconds);
            if (which == 1) throw new OperationCanceledException(token);
            return which == 0;
        }
        catch (AbandonedMutexException) { return true; } // the other one was ended halfway, which leaves the zip as it was
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
