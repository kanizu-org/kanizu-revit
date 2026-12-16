using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Credentials;
using Xunit;

namespace RevitGeoSuite.Core.Tests.Credentials;

public sealed class CesiumIonTokenStoreTests : IDisposable
{
    private const string Token = "synthetic.ion-token_0123456789";

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "kanizu-ion-token-tests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_scratch, "KanizuRevit", "cesium-ion-token.json");

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Fact]
    public void Nothing_is_saved_until_a_token_is_saved()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());

        Assert.Null(store.Load());
        store.Clear();
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void A_saved_token_reads_back_trimmed_and_is_never_written_in_clear()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());

        store.Save("  " + Token + "\r\n");

        Assert.Equal(Token, store.Load());
        string file = File.ReadAllText(FilePath);
        Assert.DoesNotContain(Token, file);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Token)), file);
        Assert.Contains("\"Scheme\": \"test-reverse\"", file);
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public void A_new_token_replaces_the_old_one_and_clear_removes_it()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());
        store.Save(Token);

        store.Save("synthetic-replacement");
        Assert.Equal("synthetic-replacement", store.Load());

        store.Clear();
        Assert.Null(store.Load());
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Moving_an_old_token_in_saves_it_only_when_none_is_saved()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());

        Assert.True(store.SaveIfAbsent("  " + Token + "\n"));
        Assert.Equal(Token, store.Load());

        Assert.False(store.SaveIfAbsent("synthetic-stale-page-token"));
        Assert.Equal(Token, store.Load());
        Assert.Throws<ArgumentException>(() => store.SaveIfAbsent("two words"));
    }

    [Fact]
    public void Moving_an_old_token_in_never_replaces_a_saved_token_it_cannot_read_this_time()
    {
        new CesiumIonTokenStore(FilePath, new ReversingProtector()).Save(Token);
        byte[] saved = File.ReadAllBytes(FilePath);
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector(failUnprotectOnce: true));

        Assert.ThrowsAny<IOException>(() => store.SaveIfAbsent("synthetic-stale-page-token"));
        Assert.Equal(saved, File.ReadAllBytes(FilePath));

        Assert.False(store.SaveIfAbsent("synthetic-stale-page-token"));
        Assert.Equal(Token, store.Load());
    }

    [Fact]
    public async Task Moves_racing_each_other_save_exactly_one_token()
    {
        string[] tokens = Enumerable.Range(0, 16).Select(i => "synthetic-racer-" + i).ToArray();
        using var start = new ManualResetEventSlim();

        Task<bool>[] racers = tokens
            .Select(token => Task.Run(() =>
            {
                start.Wait();
                return new CesiumIonTokenStore(FilePath, new ReversingProtector()).SaveIfAbsent(token);
            }))
            .ToArray();
        start.Set();
        bool[] saved = await Task.WhenAll(racers);

        int winner = Assert.Single(Enumerable.Range(0, saved.Length), i => saved[i]);
        Assert.Equal(tokens[winner], new CesiumIonTokenStore(FilePath, new ReversingProtector()).Load());
    }

    [Fact]
    public void A_store_another_writer_holds_reports_an_IO_failure_and_keeps_the_saved_token()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());
        store.Save(Token);

        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Save("synthetic-replacement"));
        }

        Assert.Equal(Token, store.Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    [InlineData("tab\there")]
    [InlineData("bell\u0007")]
    public void Text_that_is_not_one_token_is_refused_and_the_saved_token_kept(string token)
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());
        store.Save(Token);

        Assert.Throws<ArgumentException>(() => store.Save(token));
        Assert.Equal(Token, store.Load());
    }

    [Fact]
    public void A_token_longer_than_the_limit_is_refused()
    {
        var store = new CesiumIonTokenStore(FilePath, new ReversingProtector());

        store.Save(new string('a', CesiumIonTokenStore.MaxTokenLength));
        Assert.Throws<ArgumentException>(() => store.Save(new string('a', CesiumIonTokenStore.MaxTokenLength + 1)));
        Assert.Equal(CesiumIonTokenStore.MaxTokenLength, store.Load()!.Length);
    }

    [Fact]
    public void A_file_protected_another_way_or_damaged_reads_as_no_token()
    {
        new CesiumIonTokenStore(FilePath, new ReversingProtector()).Save(Token);

        Assert.Null(new CesiumIonTokenStore(FilePath, new ReversingProtector("other-scheme")).Load());
        Assert.Null(new CesiumIonTokenStore(FilePath, new ReversingProtector(failUnprotect: true)).Load());

        File.WriteAllText(FilePath, "{ not json");
        Assert.Null(new CesiumIonTokenStore(FilePath, new ReversingProtector()).Load());

        File.WriteAllText(FilePath, "{\"Scheme\":\"test-reverse\",\"ProtectedToken\":\"%%%\"}");
        Assert.Null(new CesiumIonTokenStore(FilePath, new ReversingProtector()).Load());
    }

    [Fact]
    public void Windows_protects_the_token_for_the_current_user_only()
    {
        var protector = new WindowsUserSecretProtector();
        byte[] plaintext = Encoding.UTF8.GetBytes(Token);
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
        {
            Assert.Throws<PlatformNotSupportedException>(() => protector.Protect(plaintext));
            Assert.Null(new CesiumIonTokenStore(FilePath, protector).Load());
            return;
        }

        var store = new CesiumIonTokenStore(FilePath, protector);
        store.Save(Token);
        Assert.Equal(Token, store.Load());
        Assert.DoesNotContain(Token, File.ReadAllText(FilePath));

        byte[] sealedBytes = protector.Protect(plaintext);
        Assert.False(sealedBytes.SequenceEqual(plaintext));
        Assert.Equal(plaintext, protector.Unprotect(sealedBytes));
        sealedBytes[sealedBytes.Length - 1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => protector.Unprotect(sealedBytes));
    }

    /// <summary>A stand-in for DPAPI: reversible, scheme-tagged, and never the plain bytes.</summary>
    private sealed class ReversingProtector : ISecretProtector
    {
        private readonly bool _failUnprotect;
        private bool _failUnprotectOnce;

        public ReversingProtector(string scheme = "test-reverse", bool failUnprotect = false, bool failUnprotectOnce = false)
        {
            Scheme = scheme;
            _failUnprotect = failUnprotect;
            _failUnprotectOnce = failUnprotectOnce;
        }

        public string Scheme { get; }

        public byte[] Protect(byte[] plaintext) => plaintext.Reverse().Select(b => (byte)(b ^ 0x5A)).ToArray();

        public byte[] Unprotect(byte[] protectedData)
        {
            if (_failUnprotect || _failUnprotectOnce)
            {
                _failUnprotectOnce = false;
                throw new CryptographicException("Synthetic: protected for another user.");
            }

            return protectedData.Select(b => (byte)(b ^ 0x5A)).Reverse().ToArray();
        }
    }
}
