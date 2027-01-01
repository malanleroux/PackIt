using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using PackIt.Core;
using ZipEncryptionMethod = PackIt.Core.ZipEncryptionMethod;

namespace PackIt.Tests;

/// <summary>Passwords with letters that programs turn into different bytes.</summary>
public sealed class PasswordTests : ArchiveTests
{
    private const string Accented = "Grüße für 5€", Japanese = "日本語 ж";

    [Theory]
    [InlineData(Accented, ZipEncryptionMethod.Aes256, PackMethod.Deflate)]
    [InlineData(Accented, ZipEncryptionMethod.ZipCrypto, PackMethod.Deflate)]
    [InlineData(Accented, ZipEncryptionMethod.Aes256, PackMethod.Zstandard)]
    [InlineData(Japanese, ZipEncryptionMethod.Aes256, PackMethod.Deflate)]
    [InlineData(Japanese, ZipEncryptionMethod.ZipCrypto, PackMethod.Zstandard)]
    public void Any_letter_can_be_in_a_password(string password, ZipEncryptionMethod encryption, PackMethod method)
    {
        ZipBuilder.Create(At("a.packit"), [_data], new ZipOptions(Password: password, Encryption: encryption, Method: method));
        var result = ArchiveReader.Extract(At("a.packit"), At("out"), password);
        Assert.Empty(result.Errors);
        AssertSameAsData(At("out/data"));
        foreach (var wrong in new[] { "Grusse fur 5", "Grüße für 6€", "secret" })
            Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Test(At("a.packit"), wrong));
        Assert.Throws<ArchivePasswordException>(() => ArchiveReader.Test(At("a.packit")));
    }

    [SevenZipTheory]
    [InlineData("-mem=AES256", ZipEncryptionMethod.Aes256)]
    [InlineData("-mem=ZipCrypto", ZipEncryptionMethod.ZipCrypto)]
    public void SevenZip_reads_an_accented_password(string _, ZipEncryptionMethod encryption)
    {
        ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(Password: "Grüße", Encryption: encryption));
        SevenZipOk("t", "a.zip", "-pGrüße");
    }

    /// <summary>Other programs write these in other ways. The library encrypts with the bytes that it gets here.</summary>
    [Theory]
    [InlineData("utf-8")]
    [InlineData("windows")]
    [InlineData("ms-dos")]
    public void Passwords_of_other_programs(string way)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var characters = way switch { "utf-8" => Encoding.UTF8, "windows" => Encoding.GetEncoding(0), _ => Encoding.GetEncoding(437) };
        var codec = StringCodec.FromEncoding(Encoding.UTF8).WithZipCryptoEncoding(characters);
        // A wrong way passes the check of a file once in 256 times, so with this many files that happens too.
        using (var zip = new ZipOutputStream(File.Create(At("a.zip")), codec) { Password = "Grüße" })
            for (var i = 0; i < 600; i++)
            {
                zip.PutNextEntry(new ZipEntry($"{i}.txt") { CompressionMethod = i % 2 == 0 ? CompressionMethod.Deflated : CompressionMethod.Stored, AESKeySize = 0 });
                zip.Write(Encoding.UTF8.GetBytes($"This is file {i}"));
            }
        var result = ArchiveReader.Test(At("a.zip"), "Grüße");
        Assert.Empty(result.Errors);
        Assert.Equal(600, result.Processed);
    }

    [Fact]
    public void A_damaged_file_is_still_noticed()
    {
        ZipBuilder.Create(At("a.zip"), [_data], new ZipOptions(Password: Accented));
        var bytes = File.ReadAllBytes(At("a.zip"));
        bytes[bytes.Length / 2] ^= 1;
        File.WriteAllBytes(At("a.zip"), bytes);
        Assert.Single(ArchiveReader.Test(At("a.zip"), Accented).Errors);
    }
}
