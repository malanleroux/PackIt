using System.Buffers.Binary;
using PackIt.Core;

namespace PackIt.Tests;

public sealed class SelfExtractingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("packit-program-").FullName;

    public SelfExtractingTests() => File.WriteAllText(At("note.txt"), "hello");

    public void Dispose() => Others.DeleteFolder(_root);

    private string At(string path) => Path.Combine(_root, path);

    /// <summary>The start of a real 64-bit program, as far as it matters, with a signature of 100 bytes at the end.</summary>
    private static byte[] FakeProgram()
    {
        var data = new byte[3000];
        "MZ"u8.CopyTo(data);
        data[0x3C] = 0x80;
        "PE\0\0"u8.CopyTo(data.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x98), 0x20B);
        data[0x80 + 0x5C] = 3; // a console
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x80 + 0xA8), 2900);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x80 + 0xAC), 100);
        return data;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("geheim")]
    public void The_program_has_the_archive_behind_it(string? password)
    {
        ZipBuilder.Create(At("a.exe"), [At("note.txt")], new ZipOptions(Password: password, Program: () => new MemoryStream(FakeProgram())));

        var data = File.ReadAllBytes(At("a.exe"));
        Assert.True(SelfExtracting.Is(At("a.exe")));
        Assert.Equal(2, data[0x80 + 0x5C]); // a window now
        Assert.Equal(0L, BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x80 + 0xA8)));
        Assert.True(data.AsSpan(2900).StartsWith("PK"u8)); // in the place of the signature

        var listing = ArchiveReader.List(At("a.exe"));
        Assert.Equal(("ZIP", false), (listing.Format, listing.CanModify));
        Assert.Empty(ArchiveReader.Extract(At("a.exe"), At("out"), password).Errors);
        Assert.Equal("hello", File.ReadAllText(At("out/note.txt")));
        Assert.Throws<ArchiveException>(() => ZipBuilder.Delete(At("a.exe"), ["note.txt"], password: password)); // that would lose the program
        Assert.Equal(data, File.ReadAllBytes(At("a.exe")));
    }

    [Fact]
    public void Nothing_is_made_if_it_cannot_work()
    {
        Assert.Throws<ArgumentException>(() => ZipBuilder.Create(At("a.exe"), [At("note.txt")]));
        Assert.Throws<ArgumentException>(() => ZipBuilder.Create(At("a.exe"), [At("note.txt")], new ZipOptions(PartSize: 100_000, Program: () => new MemoryStream(FakeProgram()))));
        Assert.Throws<ArchiveException>(() => SelfExtracting.ThrowIfTooLarge(1L << 32));
        Assert.Equal([At("note.txt")], Directory.GetFiles(_root));
    }

    [Fact]
    public void Other_programs_do_not_take_themselves_for_one()
    {
        Assert.False(SelfExtracting.Is(At("note.txt")));
        Assert.False(SelfExtracting.Is(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
    }
}
