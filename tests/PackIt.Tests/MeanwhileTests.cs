using PackIt.Core;

namespace PackIt.Tests;

/// <summary>Things that change while PackIt is working: the zip, the files that go into it, and the user's mind.</summary>
public sealed class MeanwhileTests : ArchiveTests
{
    private string BigFile(string name, int parts = 10)
    {
        // Large enough that work on it is still going on when the first progress is reported.
        var part = System.Security.Cryptography.RandomNumberGenerator.GetBytes(30_000_000);
        using var file = File.Create(At(name));
        for (var i = 0; i < parts; i++) file.Write(part);
        return At(name);
    }

    private string TextFile(string name)
    {
        File.WriteAllText(At(name), name);
        return At(name);
    }

    private string[] Names(string zip) => ArchiveReader.List(At(zip)).Items.Select(i => i.Path).Order(StringComparer.Ordinal).ToArray();

    // The same steps as "Add to <name>.zip" in the right-click menu.
    private void AddOrCreate(string file, IProgress<ProgressInfo>? progress = null)
    {
        using var turn = ZipTurn.Take(At("z.zip"), progress);
        if (File.Exists(At("z.zip"))) ZipBuilder.Add(At("z.zip"), [file], progress: progress);
        else ZipBuilder.Create(At("z.zip"), [file], progress: progress);
    }

    [Fact]
    public async Task Two_that_add_to_the_same_new_zip_keep_each_others_files()
    {
        var (big, small) = (BigFile("big.bin"), TextFile("small.txt"));
        Task? second = null;
        await Task.Run(() => AddOrCreate(big, new OnReport(() => second = Task.Run(() => AddOrCreate(small)))));
        await second!;
        Assert.Equal(["big.bin", "small.txt"], Names("z.zip"));
        AssertClean(ArchiveReader.Test(At("z.zip")));
    }

    [Fact]
    public async Task Many_changes_at_once_are_all_kept()
    {
        ZipBuilder.Create(At("z.zip"), [TextFile("old.txt"), TextFile("gone.txt")]);
        var files = Enumerable.Range(1, 8).Select(i => TextFile($"{i}.txt")).ToArray();
        await Task.WhenAll([.. files.Select(f => Task.Run(() => AddOrCreate(f))), Task.Run(() => ZipBuilder.Delete(At("z.zip"), ["gone.txt"]))]);
        Assert.Equal([.. files.Select(f => Path.GetFileName(f)), "old.txt"], Names("z.zip"));
    }

    [Fact]
    public void Zip_that_another_program_reads_for_a_moment_can_still_be_changed()
    {
        ZipBuilder.Create(At("z.zip"), [TextFile("old.txt")]);
        Others.Hold(At("z.zip"), 400);
        ZipBuilder.Add(At("z.zip"), [TextFile("new.txt")]);
        Assert.Equal(["new.txt", "old.txt"], Names("z.zip"));
    }

    [Fact]
    public void Temporary_file_that_another_program_reads_for_a_moment_is_still_deleted()
    {
        ZipBuilder.Create(At("z.zip"), [TextFile("old.txt")]);
        // Takes the file with the new data as soon as that is possible, which is when it is copied into the zip.
        var (isHeld, isDone) = (false, false);
        var scanner = new Thread(() =>
        {
            while (!isHeld && !isDone)
                foreach (var added in Directory.GetFiles(_root, ".packit-*2"))
                    try { Others.Hold(added, 600, FileShare.ReadWrite); isHeld = true; }
                    catch (IOException) { /* still being written */ }
        }) { Priority = ThreadPriority.Highest };
        scanner.Start();
        ZipBuilder.Add(At("z.zip"), [BigFile("big.bin", 1)]);
        isDone = true;
        scanner.Join();
        Assert.True(isHeld);
        Assert.Equal(["big.bin", "old.txt"], Names("z.zip"));
        Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
    }

    /// <summary>A selection that is cancelled when it is used.</summary>
    private sealed class CancelWhenUsed(CancellationTokenSource cancel, params string[] paths) : IReadOnlyCollection<string>
    {
        public int Count => paths.Length;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public IEnumerator<string> GetEnumerator()
        {
            cancel.Cancel();
            return ((IEnumerable<string>)paths).GetEnumerator();
        }
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.txt", "b.txt")]
    public void Cancelling_a_deletion_deletes_nothing(params string[] paths)
    {
        ZipBuilder.Create(At("z.zip"), [TextFile("a.txt"), TextFile("b.txt")]);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => ZipBuilder.Delete(At("z.zip"), new CancelWhenUsed(cancel, paths), token: cancel.Token));
        Assert.Equal(["a.txt", "b.txt"], Names("z.zip"));
        Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
    }

    [Fact]
    public void New_zip_never_replaces_one_that_appeared_meanwhile()
    {
        var other = new OnReport(() => File.WriteAllText(At("z.zip"), "made by another program"));
        Assert.Throws<ArchiveException>(() => ZipBuilder.Create(At("z.zip"), [BigFile("big.bin")], progress: other));
        Assert.Equal("made by another program", File.ReadAllText(At("z.zip")));
        Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
    }

    [Fact]
    public void Waiting_for_another_one_can_be_cancelled()
    {
        // Not async, because the thread that takes a turn must also end it.
        using var turn = ZipTurn.Take(At("z.zip"));
        using var cancel = new CancellationTokenSource();
        var waiting = Task.Run(() => ZipBuilder.Create(At("Z.ZIP"), [_data], progress: new OnReport(cancel.Cancel), token: cancel.Token));
        SpinWait.SpinUntil(() => waiting.IsCompleted, TimeSpan.FromSeconds(20));
        Assert.IsAssignableFrom<OperationCanceledException>(waiting.IsFaulted ? waiting.Exception.InnerException : waiting.IsCanceled ? new OperationCanceledException() : null);
        Assert.False(File.Exists(At("z.zip")));
    }

    [Theory]
    [InlineData(null, ZipEncryptionMethod.Aes256)]
    [InlineData("secret", ZipEncryptionMethod.Aes256)]
    [InlineData("secret", ZipEncryptionMethod.ZipCrypto)]
    public void File_that_grows_is_still_compressed(string? password, ZipEncryptionMethod method)
    {
        var (big, log) = (BigFile("big.bin"), TextFile("log.txt"));
        ZipBuilder.Create(At("z.zip"), [big, log], new ZipOptions(ZipLevel.Fast, password, method), new OnReport(() => File.AppendAllText(log, " and more")));
        AssertClean(ArchiveReader.Extract(At("z.zip"), At("out"), password));
        Assert.Equal("log.txt and more", File.ReadAllText(At("out/log.txt")));
    }

    [Fact]
    public void File_that_grows_or_shrinks_while_it_is_read_gives_a_whole_zip_or_a_clear_message()
    {
        var big = BigFile("big.bin");
        void Resize(long size) { using var f = new FileStream(big, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); f.SetLength(size); }
        var options = new ZipOptions(ZipLevel.Fast, "secret");
        ZipBuilder.Create(At("z.zip"), [big], options, new OnReport(() => Resize(310_000_000)));
        AssertClean(ArchiveReader.Test(At("z.zip"), "secret"));
        var ex = Assert.Throws<ArchiveException>(() => ZipBuilder.Create(At("y.zip"), [big], options, new OnReport(() => Resize(1000))));
        Assert.Contains("big.bin", ex.Message);
        Assert.False(File.Exists(At("y.zip")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public void Cancelling_in_the_middle_of_a_file_is_only_a_cancel(string? password)
    {
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ZipBuilder.Create(At("z.zip"), [BigFile("big.bin")], new ZipOptions(Password: password), new OnReport(cancel.Cancel), cancel.Token));
        Assert.False(File.Exists(At("z.zip")));
        Assert.Empty(Directory.GetFiles(_root, ".packit-*"));
    }

    [SevenZipTheory]
    [InlineData("a.tar.gz")]
    [InlineData("a.tar.bz2")]
    [InlineData("a.tar.xz")]
    public void Opening_a_compressed_tar_can_be_cancelled_inside_one_large_file(string name)
    {
        BigFile("big.bin", parts: 1);
        SevenZipOk("a", "a.tar", "big.bin");
        SevenZipOk("a", name, "a.tar", "-mx=1");
        // With a damaged end, reading everything gives an error. So only stopping before the end counts as cancelled.
        using (var file = File.OpenWrite(At(name)))
        {
            file.Position = file.Length - 1_000_000;
            file.Write(Enumerable.Repeat((byte)0xFF, 1_000_000).ToArray());
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<ArchiveException>(() => ArchiveReader.List(At(name)));
        var everything = watch.Elapsed;
        // On a busy computer the cancel can come too late, which says nothing about PackIt.
        for (var attempt = 1; !StopsWhenCancelled(); attempt++) Assert.True(attempt < 10, "Cancelling did not stop it, or was reported as an error.");
        File.Delete(At(name)); // not left open

        bool StopsWhenCancelled()
        {
            using var cancel = new CancellationTokenSource();
            // Not a timer, because that has to wait for the other tests.
            var user = new Thread(() => { Thread.Sleep(everything / 4); cancel.Cancel(); }) { Priority = ThreadPriority.Highest };
            watch.Restart();
            user.Start();
            try { ArchiveReader.List(At(name), null, cancel.Token); }
            catch (OperationCanceledException) { return true; }
            catch (ArchiveException) when (!cancel.IsCancellationRequested) { everything = watch.Elapsed; }
            catch (ArchiveException) { /* reported as an error */ }
            finally { user.Join(); }
            return false;
        }
    }

    [SevenZipFact]
    public void Cancelling_while_extracting_is_only_a_cancel()
    {
        // Inside a .bz2 file, the library reports a cancel as damaged data.
        BigFile("big.bin", parts: 1);
        SevenZipOk("a", "a.tar", "big.bin");
        SevenZipOk("a", "a.tar.bz2", "a.tar", "-mx=1");
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ArchiveReader.Extract(At("a.tar.bz2"), At("out"), progress: new OnReport(cancel.Cancel), token: cancel.Token));
        Assert.Empty(Directory.GetFiles(At("out")));
    }

    [Theory]
    [InlineData(@"C:\a\Backup 2026.12.31", @"C:\a\Backup 2026.12.31.packit")]
    [InlineData(@"C:\a\Project 1.0", @"C:\a\Project 1.0.packit")]
    [InlineData(@"C:\a\plain", @"C:\a\plain.packit")]
    [InlineData(@"C:\a\b.rar", @"C:\a\b.rar.packit")]
    [InlineData(@"C:\a\b.ZIP", @"C:\a\b.ZIP")]
    [InlineData(@"C:\a\b.jar", @"C:\a\b.jar")]
    [InlineData(@"C:\a\b.packit.", @"C:\a\b.packit")]
    [InlineData(@"C:\a\...", @"C:\a\")]
    [InlineData(@"C:\a\", @"C:\a\")]
    public void Typed_names_get_the_packit_extension_unless_zip_was_chosen(string typed, string expected)
    {
        Assert.Equal(expected, ArchiveNames.WithZipExtension(typed));
        if (!typed.Contains(".packit")) Assert.Equal(expected.Replace(".packit", ".zip"), ArchiveNames.WithZipExtension(typed, ".zip"));
        Assert.Equal(@"C:\a\b.zip", ArchiveNames.WithZipExtension(@"C:\a\b.zip. "));
    }
}
