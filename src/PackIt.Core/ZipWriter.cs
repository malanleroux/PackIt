using System.Text;

namespace PackIt.Core;

/// <summary>
/// Writes a zip, compressing on all processor cores. Small files are compressed several at a time, and a large file in parts.
/// </summary>
internal static class ZipWriter
{
    private const uint Local = 0x04034b50, Central = 0x02014b50, Descriptor = 0x08074b50;
    private const ushort Stored = 0, Deflated = 8, Zstandard = 93, WinZipAes = 99, EncryptedFlag = 1, DescriptorFlag = 8, Utf8Flag = 0x800;

    /// <summary>From this size on, sizes get 8 bytes. It is below 4 GB, because data that cannot be compressed grows a little.</summary>
    private const long Huge = 0xF0000000;

    private sealed class Entry(InputFile input, ushort method)
    {
        public InputFile Input { get; } = input;
        public byte[] Name { get; } = Encoding.UTF8.GetBytes(input.EntryName);
        public ushort Method = method, Flags;
        public uint Crc;
        public long Offset, Packed, Length;
        public bool IsHuge;
        public EntryCipher? Cipher;
    }

    private readonly record struct Piece(Entry Entry, ArraySegment<byte> Data, uint Crc, int Length, bool IsFirst, bool IsLast);

    public static void Write(Stream output, IReadOnlyList<InputFile> inputs, ZipOptions options, ProgressTracker tracker)
    {
        var password = string.IsNullOrEmpty(options.Password) ? null : options.Password;
        var isAes = password is not null && options.Encryption == ZipEncryptionMethod.Aes256;
        var key = password is null ? null : ZipPassword.ForNew(password);
        var method = options.Level == ZipLevel.Store ? Stored : options.Method == PackMethod.Zstandard ? Zstandard : Deflated;
        var entries = new List<Entry>(inputs.Count);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        using var compressor = new PartCompressor(options.Method, options.Level, tracker.Check);
        Entry? unfinished = null;
        try
        {
            using var jobs = new OrderedJobs<Piece>(OrderedJobs<Piece>.AllCores * 2, WritePiece);
            foreach (var input in inputs)
            {
                if (input.IsDirectory) jobs.Add(() => new Piece(new Entry(input, Stored), default, 0, 0, true, true));
                else if (input.Size <= compressor.PartSize) jobs.Add(() => WholeFile(input));
                else AddParts(jobs, input);
            }
            jobs.Complete();
        }
        finally { unfinished?.Cipher?.Dispose(); }
        WriteDirectory();

        Piece WholeFile(InputFile input)
        {
            using var file = input.Open();
            var entry = new Entry(input, method);
            var packed = new MemoryStream();
            var buffer = PartCompressor.Rent(compressor.PartSize);
            // The file is taken as it is now. It usually fits in one part, but it may have grown since the list was made.
            var total = file.Length;
            for (var isLast = false; !isLast;)
            {
                var read = (int)Math.Min(compressor.PartSize, total - entry.Length);
                input.Read(file, buffer, 0, read);
                isLast = entry.Length + read == total;
                var part = compressor.Compress(buffer, read, isLast);
                entry.Crc = Checksum.Join(entry.Crc, part.Crc, read);
                entry.Length += read;
                if (isLast && entry.Length == read && part.Data.Count >= read)
                {
                    entry.Method = Stored; // it would only grow
                    packed.Write(buffer, 0, read);
                }
                else packed.Write(part.Data);
                tracker.Add(read);
            }
            PartCompressor.Return(buffer);

            var data = new ArraySegment<byte>(packed.GetBuffer(), 0, (int)packed.Length);
            if (password is not null)
            {
                using var cipher = MakeCipher((byte)(entry.Crc >> 24));
                var start = cipher.Start();
                cipher.Encrypt(data);
                data = (byte[])[.. start, .. data, .. cipher.End()];
            }
            entry.Packed = data.Count;
            return new Piece(entry, data, entry.Crc, (int)Math.Min(entry.Length, int.MaxValue), true, true);
        }

        void AddParts(OrderedJobs<Piece> jobs, InputFile input)
        {
            using var file = input.Open();
            var total = file.Length;
            var entry = new Entry(input, method) { IsHuge = total >= Huge };
            // Its checksum is not known yet, so the time takes its place, and the checksum follows the data.
            if (password is not null) entry.Cipher = MakeCipher((byte)(DosTime(input.Modified) >> 8));
            if (password is not null && !isAes) entry.Flags = DescriptorFlag;
            long done = 0;
            for (bool isFirst = true, isLast = false; !isLast; isFirst = false)
            {
                var buffer = PartCompressor.Rent(compressor.PartSize);
                var read = (int)Math.Min(compressor.PartSize, total - done);
                input.Read(file, buffer, 0, read);
                done += read;
                var (first, last) = (isFirst, isLast = done == total);
                jobs.Add(() =>
                {
                    var part = compressor.Compress(buffer, read, last);
                    PartCompressor.Return(buffer);
                    tracker.Add(read);
                    return new Piece(entry, part.Data, part.Crc, read, first, last);
                });
            }
        }

        EntryCipher MakeCipher(byte check) => isAes ? new AesCipher(key!) : new ZipCryptoCipher(key!, check);

        void WritePiece(Piece piece)
        {
            var entry = piece.Entry;
            if (piece.IsFirst)
            {
                tracker.StartFile(entry.Input.EntryName);
                entries.Add(entry);
                entry.Offset = output.Position;
                if (entry.Name.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)127)) entry.Flags |= Utf8Flag;
                if (password is not null && !entry.Input.IsDirectory) entry.Flags |= EncryptedFlag;
                WriteLocalHeader(entry);
            }
            if (piece.IsFirst && piece.IsLast)
            {
                output.Write(piece.Data);
                return;
            }

            if (piece.IsFirst && entry.Cipher is not null)
            {
                unfinished = entry;
                var start = entry.Cipher.Start();
                output.Write(start);
                entry.Packed = start.Length;
            }
            entry.Cipher?.Encrypt(piece.Data);
            output.Write(piece.Data);
            entry.Packed += piece.Data.Count;
            entry.Crc = Checksum.Join(entry.Crc, piece.Crc, piece.Length);
            entry.Length += piece.Length;
            if (!piece.IsLast) return;

            if (entry.Cipher is not null)
            {
                var end = entry.Cipher.End();
                output.Write(end);
                entry.Packed += end.Length;
                entry.Cipher.Dispose();
                unfinished = null;
            }
            if ((entry.Flags & DescriptorFlag) != 0)
            {
                writer.Write(Descriptor);
                writer.Write(entry.Crc);
                if (entry.IsHuge) { writer.Write(entry.Packed); writer.Write(entry.Length); }
                else { writer.Write((uint)entry.Packed); writer.Write((uint)entry.Length); }
            }
            // Now the header can be completed.
            writer.Flush();
            var here = output.Position;
            output.Position = entry.Offset;
            WriteLocalHeader(entry);
            writer.Flush();
            output.Position = here;
        }

        bool IsEncrypted(Entry entry) => (entry.Flags & EncryptedFlag) != 0;

        // What both headers have in common.
        void WriteShared(Entry entry, bool with8Bytes)
        {
            var aes = isAes && IsEncrypted(entry);
            writer.Write((ushort)(entry.Method == Zstandard ? 63 : aes ? 51 : with8Bytes ? 45 : 20)); // the zip version that a program must know
            writer.Write(entry.Flags);
            writer.Write(aes ? WinZipAes : entry.Method);
            writer.Write(DosTime(entry.Input.Modified));
            writer.Write(DosDate(entry.Input.Modified));
            writer.Write(aes && !KeepsCrc(entry) ? 0 : entry.Crc);
        }

        void WriteAesField(Entry entry)
        {
            if (!isAes || !IsEncrypted(entry)) return;
            writer.Write((ushort)0x9901);
            writer.Write((ushort)7);
            writer.Write((ushort)(KeepsCrc(entry) ? 1 : 2));
            writer.Write("AE"u8);
            writer.Write((byte)3); // 256 bits
            writer.Write(entry.Method);
        }

        int AesFieldSize(Entry entry) => isAes && IsEncrypted(entry) ? 11 : 0;

        void WriteLocalHeader(Entry entry)
        {
            writer.Write(Local);
            WriteShared(entry, entry.IsHuge);
            writer.Write(entry.IsHuge ? uint.MaxValue : (uint)entry.Packed);
            writer.Write(entry.IsHuge ? uint.MaxValue : (uint)entry.Length);
            writer.Write(checked((ushort)entry.Name.Length));
            writer.Write((ushort)((entry.IsHuge ? 20 : 0) + AesFieldSize(entry)));
            writer.Write(entry.Name);
            if (entry.IsHuge)
            {
                writer.Write((ushort)1);
                writer.Write((ushort)16);
                writer.Write(entry.Length);
                writer.Write(entry.Packed);
            }
            WriteAesField(entry);
        }

        void WriteDirectory()
        {
            var start = output.Position;
            foreach (var entry in entries)
            {
                var (bigLength, bigPacked, bigOffset) = (entry.IsHuge, entry.IsHuge, entry.Offset >= uint.MaxValue);
                var big = (bigLength ? 8 : 0) + (bigPacked ? 8 : 0) + (bigOffset ? 8 : 0);
                writer.Write(Central);
                writer.Write((ushort)63); // made by a program for zip version 6.3, on Windows
                WriteShared(entry, big > 0);
                writer.Write(bigPacked ? uint.MaxValue : (uint)entry.Packed);
                writer.Write(bigLength ? uint.MaxValue : (uint)entry.Length);
                writer.Write((ushort)entry.Name.Length);
                writer.Write((ushort)((big > 0 ? 4 + big : 0) + AesFieldSize(entry)));
                writer.Write((ushort)0); // no comment
                writer.Write((ushort)0); // first disk
                writer.Write((ushort)0);
                writer.Write(entry.Input.IsDirectory ? (uint)FileAttributes.Directory : 0);
                writer.Write(bigOffset ? uint.MaxValue : (uint)entry.Offset);
                writer.Write(entry.Name);
                if (big > 0)
                {
                    writer.Write((ushort)1);
                    writer.Write((ushort)big);
                    if (bigLength) writer.Write(entry.Length);
                    if (bigPacked) writer.Write(entry.Packed);
                    if (bigOffset) writer.Write(entry.Offset);
                }
                WriteAesField(entry);
            }
            writer.Flush();
            ZipMerger.WriteEnd(output, entries.Count, output.Position - start, start, []);
        }
    }

    /// <summary>
    /// The checksum of an encrypted file can give away what is in a small one, so it is left out where every reader checks the
    /// authentication code instead. For the newer methods, not all of them do.
    /// </summary>
    private static bool KeepsCrc(Entry entry) => entry.Method == Zstandard;

    private static ushort DosTime(DateTime t) => (ushort)(t.Hour << 11 | t.Minute << 5 | t.Second / 2);
    private static ushort DosDate(DateTime t) => (ushort)((t.Year - 1980) << 9 | t.Month << 5 | t.Day);
}
