using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Encoder = SevenZip.Compression.LZMA.Encoder;

namespace PackIt.Core;

/// <summary>
/// Writes a .7z file with LZMA2, on all processor cores. Small files are compressed together, which makes them much smaller, and
/// a large file in blocks. With a password, the names of the files are hidden too.
/// </summary>
internal static class SevenZipWriter
{
    // The parts of the header, as 7zFormat.txt in the LZMA SDK calls them.
    private const byte End = 0x00, Header = 0x01, MainStreams = 0x04, FilesInfo = 0x05, PackInfo = 0x06, UnpackInfo = 0x07, SubStreams = 0x08,
        Size = 0x09, Crc = 0x0A, FolderId = 0x0B, UnpackSize = 0x0C, StreamCount = 0x0D, EmptyStream = 0x0E, EmptyFile = 0x0F, Names = 0x11,
        CreationTime = 0x12, AccessTime = 0x13, ModifiedTime = 0x14, Attributes = 0x15, EncodedHeader = 0x17;

    /// <summary>What 7-Zip calls a folder: data that is compressed as one stream, from one or more files.</summary>
    private sealed class Pack(bool isCompressed)
    {
        public bool IsCompressed { get; } = isCompressed;
        public List<InputFile> Inputs { get; } = [];
        public List<Content> Files { get; } = [];
        public long Listed, Length, Compressed, Written;
        public byte[]? Vector;
    }

    private readonly record struct Content(SevenZipFile File, long Length, uint Crc);

    /// <summary>What stays when an archive is changed.</summary>
    /// <param name="Folders">Those that are copied as they are, packed.</param>
    /// <param name="Empty">Files without data, and folders.</param>
    /// <param name="Unpack">Hands over the other files, one after another, to be compressed again.</param>
    /// <param name="Unpacked">How large those are together.</param>
    /// <param name="HideNames">Whether the names were only visible with the password.</param>
    public sealed record Kept(Stream File, IReadOnlyList<SevenZipFolder> Folders, IReadOnlyList<SevenZipFile> Empty,
        Action<Action<SevenZipFile, long, Stream>> Unpack, long Unpacked, bool HideNames);

    /// <param name="Files">The files that end in this block.</param>
    private readonly record struct Block(Pack Pack, ArraySegment<byte> Data, int Length, List<Content> Files, bool IsLast);

    public static void Write(Stream output, IReadOnlyList<InputFile> inputs, ZipLevel level, string? password, ProgressTracker tracker, Kept? kept = null)
    {
        // The dictionary is how far back repeated data is found. Nothing refers to another block, so larger would not help.
        var (mostBits, fastBytes) = level switch { ZipLevel.Fast => (22, 24), ZipLevel.Maximum => (26, 64), _ => (24, 32) };
        var files = inputs.Where(i => i is { IsDirectory: false, Size: > 0 }).ToList();
        var packs = level == ZipLevel.Store ? Group(files, 1 << mostBits, isCompressed: false) : Sort(files, 1 << mostBits, tracker);
        var bits = 16;
        while (bits < mostBits && (kept?.Unpacked > 1L << bits || packs.Any(p => p.IsCompressed && p.Listed > 1L << bits))) bits++;
        var blockSize = 1 << bits;

        const int signatureSize = SevenZipContents.SignatureSize;
        output.Write(new byte[signatureSize]); // comes last
        var copied = kept?.Folders.Select(f => Copy(kept.File, f, output, tracker)).ToList() ?? [];
        List<Pack> again = [];
        using var ownKey = password is null ? null : new SevenZipKey(password);
        var key = ownKey;
        var encoders = new ConcurrentBag<Encoder>();
        CryptoStream? encrypted = null;
        try
        {
            using var jobs = new OrderedJobs<Block>(Workers(blockSize), WriteBlock);
            if (kept is not null) PackAgain(kept);
            foreach (var pack in packs)
            {
                if (pack.Inputs.Count == 1) AddLargeFile(pack);
                else jobs.Add(() => Together(pack));
            }
            jobs.Complete();

            // Reads files that are compressed as one.
            Block Together(Pack pack)
            {
                var data = new byte[pack.Listed];
                var used = 0;
                var contents = new List<Content>(pack.Inputs.Count);
                foreach (var input in pack.Inputs)
                {
                    tracker.Check(); // opening thousands of small files takes longer than compressing them
                    using var file = input.Open();
                    // Not more than in the list, even if another program has added something since.
                    var read = (int)Math.Min(input.Size, file.Length);
                    input.Read(file, data, used, read);
                    contents.Add(new Content(SevenZipFile.From(input, hasData: true), read, Checksum.Of(data, used, read)));
                    used += read;
                }
                return Compress(pack, data, used, contents, isLast: true);
            }

            void PackAgain(Kept rest)
            {
                // Small files come together in a block, in the order that they have in the archive. The one that made it put similar ones together.
                var (open, data, used, contents) = (new Pack(isCompressed: true), Array.Empty<byte>(), 0, new List<Content>());
                rest.Unpack((file, size, stream) =>
                {
                    tracker.StartFile(file.Name);
                    if (size <= blockSize)
                    {
                        if (used + size > blockSize) Finish();
                        if (data.Length == 0) data = new byte[blockSize];
                        stream.ReadExactly(data, used, (int)size);
                        contents.Add(new Content(file, size, Checksum.Of(data, used, (int)size)));
                        used += (int)size;
                        return;
                    }
                    var (pack, crc) = (new Pack(isCompressed: true), 0u);
                    again.Add(pack);
                    for (var done = 0L; done < size;)
                    {
                        var part = new byte[(int)Math.Min(blockSize, size - done)];
                        stream.ReadExactly(part);
                        crc = Checksum.Join(crc, Checksum.Of(part, 0, part.Length), part.Length);
                        done += part.Length;
                        var isLast = done == size;
                        List<Content> end = isLast ? [new Content(file, size, crc)] : [];
                        jobs.Add(() => Compress(pack, part, part.Length, end, isLast));
                    }
                });
                Finish();

                void Finish()
                {
                    if (used == 0) return;
                    var (pack, block, length, files) = (open, data, used, contents);
                    again.Add(pack);
                    jobs.Add(() => Compress(pack, block, length, files, isLast: true));
                    (open, data, used, contents) = (new Pack(isCompressed: true), [], 0, []);
                }
            }

            void AddLargeFile(Pack pack)
            {
                var input = pack.Inputs[0];
                using var file = input.Open();
                var total = Math.Min(input.Size, file.Length);
                uint crc = 0;
                long done = 0;
                for (var isLast = false; !isLast;)
                {
                    var read = (int)Math.Min(blockSize, total - done);
                    var data = new byte[read];
                    input.Read(file, data, 0, read);
                    crc = Checksum.Join(crc, Checksum.Of(data, 0, read), read);
                    done += read;
                    var last = isLast = done == total;
                    List<Content> contents = last ? [new Content(SevenZipFile.From(input, hasData: true), done, crc)] : [];
                    jobs.Add(() => Compress(pack, data, read, contents, last));
                }
            }
        }
        catch
        {
            encrypted = null; // ending it here would hide the reason, such as a cancel
            throw;
        }

        // Where a file turned out to be empty, there is no data to refer to.
        packs.RemoveAll(p => p.Length == 0);
        List<SevenZipFolder> folders = [.. copied, .. again.Concat(packs).Select(p => Describe(p, bits, key is not null, null))];
        var withData = packs.SelectMany(p => p.Files).Select(f => f.File.Name).ToHashSet(StringComparer.Ordinal);
        var header = WriteHeader(folders, [.. kept?.Empty ?? [], .. inputs.Where(i => !withData.Contains(i.EntryName)).Select(i => SevenZipFile.From(i, hasData: false))]);
        // Names that everyone could see stay visible. The program that made the archive may not be able to hide them.
        if (kept is { HideNames: false }) key = null;
        var headerPack = new Pack(isCompressed: true);
        WriteBlockNow(headerPack, header);
        var final = new MemoryStream();
        var end = new BinaryWriter(final);
        end.Write(EncodedHeader);
        WriteStreams(end, output.Position - signatureSize - headerPack.Written, [Describe(headerPack, bits, key is not null, Checksum.Of(header, 0, header.Length))]);
        end.Write(End);
        WriteSignature(output, final.ToArray(), signatureSize);

        Block Compress(Pack pack, byte[] data, int length, List<Content> contents, bool isLast)
        {
            if (!pack.IsCompressed)
            {
                tracker.Add(length);
                return new Block(pack, new ArraySegment<byte>(data, 0, length), length, contents, isLast);
            }
            if (!encoders.TryTake(out var encoder))
            {
                encoder = new Encoder();
                encoder.Set(bits, fastBytes);
            }
            var packed = new MemoryStream(length / 4 + 64);
            encoder.WriteLzma2(data, length, packed, tracker.Add);
            encoders.Add(encoder);
            if (isLast) packed.WriteByte(0); // the end of LZMA2 data
            return new Block(pack, new ArraySegment<byte>(packed.GetBuffer(), 0, (int)packed.Length), length, contents, isLast);
        }

        void WriteBlock(Block block)
        {
            var pack = block.Pack;
            if (pack.Length + block.Length == 0) return; // the file has become empty
            tracker.StartFile(pack.Inputs.Count > 0 ? pack.Inputs[^1].EntryName : "");
            var start = output.Position;
            if (key is null) output.Write(block.Data);
            else
            {
                encrypted ??= key.Encrypt(output, pack.Vector ??= RandomNumberGenerator.GetBytes(16));
                encrypted.Write(block.Data);
                if (block.IsLast)
                {
                    encrypted.FlushFinalBlock();
                    encrypted = null;
                }
            }
            pack.Length += block.Length;
            pack.Compressed += block.Data.Count;
            pack.Written += output.Position - start;
            pack.Files.AddRange(block.Files.Where(f => f.Length > 0));
        }

        void WriteBlockNow(Pack pack, byte[] data)
        {
            var packed = new MemoryStream();
            var encoder = new Encoder();
            encoder.Set(bits, fastBytes);
            encoder.WriteLzma2(data, data.Length, packed, _ => { });
            packed.WriteByte(0);
            WriteBlock(new Block(pack, packed.ToArray(), data.Length, [], true));
        }
    }

    /// <summary>Compressing needs about 13 times the block size of memory on each core. Together they take a quarter of what the computer has at most.</summary>
    private static int Workers(int blockSize) =>
        (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4 / (13L * blockSize + (1 << 20)), 1, OrderedJobs<Block>.AllCores);

    /// <summary>Puts files that do not get smaller, such as photos and videos, apart. Compressing them would only take time.</summary>
    private static List<Pack> Sort(List<InputFile> files, int most, ProgressTracker tracker)
    {
        var shrinks = new bool[files.Count];
        try { Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = OrderedJobs<Block>.AllCores }, i => { tracker.Check(); shrinks[i] = GetsSmaller(files[i]); }); }
        catch (AggregateException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]); }
        return [.. Group(files.Where((_, i) => shrinks[i]), most, true), .. Group(files.Where((_, i) => !shrinks[i]), most, false)];
    }

    private static bool GetsSmaller(InputFile input)
    {
        const int sample = 32 * 1024;
        if (input.Size < sample / 2) return true;
        using var file = input.Open();
        var buffer = new byte[sample];
        long read = 0;
        var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            foreach (var part in input.Size > 8 * sample ? new[] { 1, 4, 7 } : [0])
            {
                file.Position = input.Size / 8 * part;
                var n = file.ReadAtLeast(buffer, sample, throwOnEndOfStream: false);
                deflate.Write(buffer, 0, n);
                read += n;
            }
        }
        return output.Length < read * 0.97;
    }

    /// <summary>Puts files together until there is enough for a block. Similar ones come together, because they share the most.</summary>
    private static List<Pack> Group(IEnumerable<InputFile> files, int most, bool isCompressed)
    {
        var packs = new List<Pack>();
        Pack? open = null;
        foreach (var file in files.OrderBy(f => Path.GetExtension(f.EntryName), StringComparer.OrdinalIgnoreCase).ThenBy(f => Path.GetFileName(f.EntryName), StringComparer.OrdinalIgnoreCase))
        {
            if (file.Size > most)
            {
                packs.Add(new Pack(isCompressed) { Inputs = { file }, Listed = file.Size });
                continue;
            }
            if (open is null || open.Listed + file.Size > most) packs.Add(open = new Pack(isCompressed));
            open.Inputs.Add(file);
            open.Listed += file.Size;
        }
        return packs;
    }

    /// <summary>Copies packed data, which then has another place.</summary>
    private static SevenZipFolder Copy(Stream from, SevenZipFolder folder, Stream output, ProgressTracker tracker)
    {
        tracker.StartFile(folder.Files[0].File.Name);
        from.Position = folder.Position;
        var buffer = new byte[128 * 1024];
        for (var left = folder.PackedSizes.Sum(); left > 0;)
        {
            var read = from.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
            if (read == 0) throw Damaged.EndsTooEarly();
            output.Write(buffer, 0, read);
            tracker.Add(read);
            left -= read;
        }
        return folder;
    }

    /// <param name="crc">The checksum of the pack, if there are no files in it that have their own.</param>
    private static SevenZipFolder Describe(Pack pack, int bits, bool isEncrypted, uint? crc)
    {
        var definition = new MemoryStream();
        var w = new BinaryWriter(definition);
        w.Write((byte)(isEncrypted ? 2 : 1)); // steps
        if (isEncrypted) SevenZipKey.WriteStep(w, pack.Vector!);
        if (pack.IsCompressed) w.Write([0x21, 0x21, 1, Encoder.Lzma2Property(bits)]); // one byte of id and one of settings: LZMA2
        else w.Write([0x01, 0x00]); // a copy
        if (isEncrypted) w.Write([1, 0]); // the second step reads what the first one gives
        var folder = new SevenZipFolder { Definition = definition.ToArray(), PackedSizes = [pack.Written], UnpackSizes = isEncrypted ? [pack.Compressed, pack.Length] : [pack.Length], Crc = crc };
        folder.Files.AddRange(pack.Files.Select(f => (f.File, f.Length, (uint?)f.Crc)));
        return folder;
    }

    private static byte[] WriteHeader(List<SevenZipFolder> folders, List<SevenZipFile> empty)
    {
        var result = new MemoryStream();
        var w = new BinaryWriter(result);
        w.Write(Header);
        var contents = folders.SelectMany(f => f.Files).ToList();
        if (folders.Count > 0)
        {
            w.Write(MainStreams);
            WriteStreams(w, 0, folders);
            w.Write(SubStreams);
            w.Write(StreamCount);
            foreach (var folder in folders) WriteNumber(w, (ulong)folder.Files.Count);
            w.Write(Size);
            // The last size follows from the total.
            foreach (var folder in folders)
                foreach (var (_, size, _) in folder.Files.SkipLast(1)) WriteNumber(w, (ulong)size);
            w.Write(Crc);
            WriteOptional(w, contents.Select(c => c.Crc).ToList(), crc => w.Write(crc));
            w.Write(End);
            w.Write(End);
        }

        // Files with data come first, in the order of the data.
        List<SevenZipFile> all = [.. contents.Select(c => c.File), .. empty];
        w.Write(FilesInfo);
        WriteNumber(w, (ulong)all.Count);
        if (empty.Count > 0)
        {
            WriteProperty(EmptyStream, p => WriteBits(p, all.Select((_, i) => i >= contents.Count)));
            WriteProperty(EmptyFile, p => WriteBits(p, empty.Select(f => !f.IsDirectory)));
        }
        WriteProperty(Names, p =>
        {
            p.Write((byte)0);
            foreach (var file in all) p.Write(Encoding.Unicode.GetBytes(file.Name + '\0'));
        });
        WriteValues(CreationTime, f => f.Created, (p, time) => p.Write(time));
        WriteValues(AccessTime, f => f.Accessed, (p, time) => p.Write(time));
        WriteValues(ModifiedTime, f => f.Modified, (p, time) => p.Write(time));
        WriteValues(Attributes, f => f.Attributes, (p, value) => p.Write(value));
        w.Write(End);
        w.Write(End);
        return result.ToArray();

        void WriteValues<T>(byte id, Func<SevenZipFile, T?> get, Action<BinaryWriter, T> write) where T : struct
        {
            var values = all.Select(get).ToList();
            if (!values.Any(v => v is not null)) return;
            WriteProperty(id, p =>
            {
                WriteKnown(p, values);
                p.Write((byte)0); // the values are right here
                foreach (var value in values) if (value is { } v) write(p, v);
            });
        }

        void WriteProperty(byte id, Action<BinaryWriter> write)
        {
            var content = new MemoryStream();
            write(new BinaryWriter(content));
            w.Write(id);
            WriteNumber(w, (ulong)content.Length);
            w.Write(content.ToArray());
        }
    }

    /// <summary>Writes which values there are, and then those.</summary>
    private static void WriteOptional<T>(BinaryWriter w, List<T?> values, Action<T> write) where T : struct
    {
        WriteKnown(w, values);
        foreach (var value in values) if (value is { } v) write(v);
    }

    private static void WriteKnown<T>(BinaryWriter w, List<T?> values) where T : struct
    {
        var all = values.All(v => v is not null);
        w.Write((byte)(all ? 1 : 0));
        if (!all) WriteBits(w, values.Select(v => v is not null));
    }

    /// <summary>Tells where the packed data is and how to unpack it.</summary>
    private static void WriteStreams(BinaryWriter w, long position, List<SevenZipFolder> folders)
    {
        w.Write(PackInfo);
        WriteNumber(w, (ulong)position);
        WriteNumber(w, (ulong)folders.Sum(f => f.PackedSizes.Count));
        w.Write(Size);
        foreach (var size in folders.SelectMany(f => f.PackedSizes)) WriteNumber(w, (ulong)size);
        w.Write(End);

        w.Write(UnpackInfo);
        w.Write(FolderId);
        WriteNumber(w, (ulong)folders.Count);
        w.Write((byte)0);
        foreach (var folder in folders) w.Write(folder.Definition);
        w.Write(UnpackSize);
        foreach (var size in folders.SelectMany(f => f.UnpackSizes)) WriteNumber(w, (ulong)size);
        if (folders is [{ Files.Count: 0, Crc: { } crc }])
        {
            w.Write(Crc);
            w.Write((byte)1);
            w.Write(crc);
        }
        w.Write(End);
    }

    private static void WriteSignature(Stream output, byte[] header, int signatureSize)
    {
        var position = output.Position;
        output.Write(header);
        var start = new MemoryStream();
        var w = new BinaryWriter(start);
        w.Write(position - signatureSize);
        w.Write((long)header.Length);
        w.Write(Checksum.Of(header, 0, header.Length));
        output.Position = 0;
        output.Write([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4]);
        output.Write(BitConverter.GetBytes(Checksum.Of(start.GetBuffer(), 0, (int)start.Length)));
        output.Write(start.GetBuffer(), 0, (int)start.Length);
    }

    /// <summary>The number of ones at the start of the first byte tells how many bytes follow.</summary>
    private static void WriteNumber(BinaryWriter w, ulong value)
    {
        byte first = 0;
        var count = 0;
        for (byte mask = 0x80; count < 8 && value >= 1UL << (7 * (count + 1)); count++, mask >>= 1) first |= mask;
        if (count < 8) first |= (byte)(value >> (8 * count));
        w.Write(first);
        for (var i = 0; i < count; i++) w.Write((byte)(value >> (8 * i)));
    }

    private static void WriteBits(BinaryWriter w, IEnumerable<bool> bits)
    {
        foreach (var eight in bits.Chunk(8))
        {
            var b = 0;
            for (var i = 0; i < eight.Length; i++) if (eight[i]) b |= 0x80 >> i;
            w.Write((byte)b);
        }
    }
}

/// <summary>The AES-256 encryption of .7z files.</summary>
internal sealed class SevenZipKey : IDisposable
{
    private const int Power = 19; // the key takes 2^19 rounds, which slows down guessing

    private readonly Aes _aes = Aes.Create();

    public SevenZipKey(string password) : this(password, Power, []) { }

    private SevenZipKey(string password, int power, byte[] salt)
    {
        byte[] round = [.. salt, .. Encoding.Unicode.GetBytes(password), .. new byte[8]];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long i = 0; i < 1L << power; i++)
        {
            BitConverter.TryWriteBytes(round.AsSpan(round.Length - 8), i);
            hash.AppendData(round);
        }
        _aes.Key = hash.GetHashAndReset();
        _aes.Padding = PaddingMode.Zeros;
    }

    /// <param name="settings">From the step that says how the data is encrypted.</param>
    public static byte[] Decrypt(byte[] data, byte[] settings, string password)
    {
        const int most = 24; // as in 7-Zip; more would take minutes
        if (settings.Length < 2 || (settings[0] & 63) > most) throw Damaged.Archive();
        int saltSize = (settings[0] >> 7) + (settings[1] >> 4), vectorSize = (settings[0] >> 6 & 1) + (settings[1] & 15);
        if (settings.Length != 2 + saltSize + vectorSize || vectorSize > 16) throw Damaged.Archive();
        var vector = new byte[16];
        settings.AsSpan(2 + saltSize).CopyTo(vector);
        using var key = new SevenZipKey(password, settings[0] & 63, settings[2..(2 + saltSize)]);
        return key._aes.DecryptCbc(data.AsSpan(0, data.Length & ~15), vector, PaddingMode.None);
    }

    /// <param name="vector">Random, and different for every pack. Otherwise it would show which ones start with the same data.</param>
    public CryptoStream Encrypt(Stream output, byte[] vector) => new(output, _aes.CreateEncryptor(_aes.Key, vector), CryptoStreamMode.Write, leaveOpen: true);

    public static void WriteStep(BinaryWriter w, byte[] vector)
    {
        w.Write((byte)0x24); // four bytes of id, and settings
        w.Write([0x06, 0xF1, 0x07, 0x01]);
        w.Write((byte)18);
        w.Write((byte)(0x40 | Power)); // with a vector, without a salt
        w.Write((byte)0x0F); // of 16 bytes
        w.Write(vector);
    }

    public void Dispose() => _aes.Dispose();
}
