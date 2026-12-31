using System.Diagnostics;

namespace PackIt.Core;

/// <summary>Counts bytes, throttles progress reports, and is the point where cancellation is noticed. Works from any thread.</summary>
internal sealed class ProgressTracker(IProgress<ProgressInfo>? progress, long total, CancellationToken token)
{
    private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
    private long _done;
    private volatile string _file = "";

    public void StartFile(string file)
    {
        token.ThrowIfCancellationRequested();
        _file = file;
        ReportIfDue();
    }

    public void Add(int bytes)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Add(ref _done, bytes);
        ReportIfDue();
    }

    private void ReportIfDue()
    {
        if (progress is null || _sinceReport.ElapsedMilliseconds < 80) return;
        lock (_sinceReport)
        {
            if (_sinceReport.ElapsedMilliseconds < 80) return;
            _sinceReport.Restart();
            progress.Report(new ProgressInfo(_file, Interlocked.Read(ref _done), total));
        }
    }
}

/// <summary>Read-only pass-through stream that reports what is read to a <see cref="ProgressTracker"/>.</summary>
internal sealed class TrackedReadStream(Stream inner, ProgressTracker tracker) : Stream
{
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(buffer);
        tracker.Add(n);
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
