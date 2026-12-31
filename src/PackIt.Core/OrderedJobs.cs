namespace PackIt.Core;

/// <summary>
/// Does work on all processor cores, and hands over the results one by one in the order in which the work was added. Only a
/// limited number of jobs exist at a time, so that memory use does not grow with the size of the files.
/// </summary>
internal sealed class OrderedJobs<T>(int workers, Action<T> consume) : IDisposable
{
    private readonly Queue<Task<T>> _running = new();

    /// <summary>Leaves one core for the rest of the computer.</summary>
    public static int AllCores => Math.Max(1, Environment.ProcessorCount - 1);

    public void Add(Func<T> job)
    {
        while (_running.Count >= workers) TakeOne();
        _running.Enqueue(Task.Run(job));
    }

    /// <summary>Waits for everything and hands over the last results.</summary>
    public void Complete()
    {
        while (_running.Count > 0) TakeOne();
    }

    private void TakeOne() => consume(_running.Dequeue().GetAwaiter().GetResult());

    /// <summary>After a failure or cancel, waits for jobs that still run, because they are using files.</summary>
    public void Dispose()
    {
        foreach (var job in _running) ((IAsyncResult)job).AsyncWaitHandle.WaitOne();
        _running.Clear();
    }
}
