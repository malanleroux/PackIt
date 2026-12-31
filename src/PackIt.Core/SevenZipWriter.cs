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
        ModifiedTime = 0x14, Attributes = 0x15, EncodedHeader = 0x17;

    /// <summary>What 7-Zip calls a folder: data that is compressed as one stream, from one or more files.</summary>
    private sealed class Pack(bool isCompressed)
    {
        public bool IsCompressed { get; } = isCompressed;
        public List<InputFile> Inputs { get; } = [];
        public List<Content> Files { get; } = [];
        public long Listed, Length, Compressed, Written;
        public byte[]? Vector;
    }

    private readonly record struct Content(InputFile Input, long Length, uint Crc);

    /// <param name="Files">The files that end in this block.</param>
    private readonly record struct Block(Pack Pack, ArraySegment<byte> Data, int Length, List<Content> Files, bool IsLast);

    public static void Write(Stream output, IReadOnlyList<InputFile> inputs, ZipLevel level, string? password, ProgressTracker tracker)
    {
        // The dictionary is how far back repeated data is found. Nothing refers to another block, so larger would not help.
        var (mostBits, fastBytes) = level switch { ZipLevel.Fast => (22, 24), ZipLevel.Maximum => (26, 64), _ => (24, 32) };
        var files = inputs.Where(i => i is { IsDirectory: false, Size: > 0 }).ToList();
        var packs = level == ZipLevel.Store ? Group(files, 1 << mostBits, isCompressed: false) : Sort(files, 1 << mostBits, tracker);
        var bits = 16;
        while (bits < mostBits && packs.Any(p => p.IsCompressed && p.Listed > 1L << bits)) bits++;
        var blockSize = 1 << bits;

        const int signatureSize = 32;
        output.Write(new byte[signatureSize]); // comes last
        using var key = password is null ? null : new SevenZipKey(password);
        var encoders = new ConcurrentBag<Encoder>();
        CryptoStream? encrypted = null;
        try
        {
            using var jobs = new OrderedJobs<Block>(Workers(blockSize), WriteBlock);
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
                    using var file = input.Open();
                    // Not more than in the list, even if another program has added something since.
                    var read = (int)Math.Min(input.Size, file.Length);
                    input.Read(file, data, used, read);
                    contents.Add(new Content(input, read, Checksum.Of(data, used, read)));
                    used += read;
                }
                return Compress(pack, data, used, contents, isLast: true);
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
                    List<Content> contents = last ? [new Content(input, done, crc)] : [];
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
        var header = WriteHeader(inputs, packs, bits, key is not null);
        var headerPack = new Pack(isCompressed: true);
        WriteBlockNow(headerPack, header);
        var final = new MemoryStream();
        var end = new BinaryWriter(final);
        end.Write(EncodedHeader);
        WritePackInfo(end, output.Position - signatureSize - headerPack.Written, [headerPack], bits, key is not null, Checksum.Of(header, 0, header.Length));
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
        try { Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = OrderedJobs<Block>.AllCores }, i => { tracker.Add(0); shrinks[i] = GetsSmaller(files[i]); }); }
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

    private static byte[] WriteHeader(IReadOnlyList<InputFile> inputs, List<Pack> packs, int bits, bool isEncrypted)
    {
        var result = new MemoryStream();
        var w = new BinaryWriter(result);
        w.Write(Header);
        if (packs.Count > 0)
        {
            w.Write(MainStreams);
            WritePackInfo(w, 0, packs, bits, isEncrypted, null);
            w.Write(SubStreams);
            w.Write(StreamCount);
            foreach (var pack in packs) WriteNumber(w, (ulong)pack.Files.Count);
            w.Write(Size);
            // The last size follows from the total.
            foreach (var pack in packs)
                foreach (var file in pack.Files.SkipLast(1)) WriteNumber(w, (ulong)file.Length);
            w.Write(Crc);
            w.Write((byte)1); // all of them are there
            foreach (var file in packs.SelectMany(p => p.Files)) w.Write(file.Crc);
            w.Write(End);
            w.Write(End);
        }

        // Files with data come first, in the order of the data.
        var withData = packs.SelectMany(p => p.Files).Select(f => f.Input).ToList();
        var known = withData.ToHashSet(ReferenceEqualityComparer.Instance);
        List<InputFile> all = [.. withData, .. inputs.Where(i => !known.Contains(i))];
        w.Write(FilesInfo);
        WriteNumber(w, (ulong)all.Count);
        if (all.Count > withData.Count)
        {
            WriteProperty(EmptyStream, p => WriteBits(p, all.Select((_, i) => i >= withData.Count)));
            WriteProperty(EmptyFile, p => WriteBits(p, all.Skip(withData.Count).Select(f => !f.IsDirectory)));
        }
        WriteProperty(Names, p =>
        {
            p.Write((byte)0);
            foreach (var file in all) p.Write(Encoding.Unicode.GetBytes(file.EntryName.TrimEnd('/') + '\0'));
        });
        WriteProperty(ModifiedTime, p =>
        {
            p.Write((byte)1);
            p.Write((byte)0);
            foreach (var file in all) p.Write(file.Modified.ToFileTimeUtc());
        });
        WriteProperty(Attributes, p =>
        {
            p.Write((byte)1);
            p.Write((byte)0);
            foreach (var file in all) p.Write((uint)(file.IsDirectory ? FileAttributes.Directory : FileAttributes.Archive));
        });
        w.Write(End);
        w.Write(End);
        return result.ToArray();

        void WriteProperty(byte id, Action<BinaryWriter> write)
        {
            var content = new MemoryStream();
            write(new BinaryWriter(content));
            w.Write(id);
            WriteNumber(w, (ulong)content.Length);
            w.Write(content.ToArray());
        }
    }

    /// <summary>Tells where the compressed data is and how to read it.</summary>
    /// <param name="crc">The checksum of the only pack, if the files in it do not have their own.</param>
    private static void WritePackInfo(BinaryWriter w, long position, List<Pack> packs, int bits, bool isEncrypted, uint? crc)
    {
        w.Write(PackInfo);
        WriteNumber(w, (ulong)position);
        WriteNumber(w, (ulong)packs.Count);
        w.Write(Size);
        foreach (var pack in packs) WriteNumber(w, (ulong)pack.Written);
        w.Write(End);

        w.Write(UnpackInfo);
        w.Write(FolderId);
        WriteNumber(w, (ulong)packs.Count);
        w.Write((byte)0);
        foreach (var pack in packs)
        {
            w.Write((byte)(isEncrypted ? 2 : 1)); // steps
            if (isEncrypted) SevenZipKey.WriteStep(w, pack.Vector!);
            if (pack.IsCompressed) w.Write([0x21, 0x21, 1, Encoder.Lzma2Property(bits)]); // one byte of id and one of settings: LZMA2
            else w.Write([0x01, 0x00]); // a copy
            if (isEncrypted) w.Write([1, 0]); // the second step reads what the first one gives
        }
        w.Write(UnpackSize);
        foreach (var pack in packs)
        {
            if (isEncrypted) WriteNumber(w, (ulong)pack.Compressed);
            WriteNumber(w, (ulong)pack.Length);
        }
        if (crc is not null)
        {
            w.Write(Crc);
            w.Write((byte)1);
            w.Write(crc.Value);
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

    public SevenZipKey(string password)
    {
        var text = Encoding.Unicode.GetBytes(password);
        var round = new byte[text.Length + 8];
        text.CopyTo(round, 0);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long i = 0; i < 1L << Power; i++)
        {
            BitConverter.TryWriteBytes(round.AsSpan(text.Length), i);
            hash.AppendData(round);
        }
        _aes.Key = hash.GetHashAndReset();
        _aes.Padding = PaddingMode.Zeros;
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
