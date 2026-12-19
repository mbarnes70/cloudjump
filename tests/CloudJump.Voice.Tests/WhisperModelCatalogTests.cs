using System.Security.Cryptography;

namespace CloudJump.Voice.Tests;

public class WhisperModelCatalogTests
{
    [Fact]
    public void ExactlyTwoModels_SmallIsDefault()
    {
        Assert.Equal(2, WhisperModelCatalog.All.Count);
        Assert.True(WhisperModelCatalog.Small.IsDefault);
        Assert.False(WhisperModelCatalog.Turbo.IsDefault);
        Assert.Equal("small", WhisperModelCatalog.Small.Key);
        Assert.Equal("turbo", WhisperModelCatalog.Turbo.Key);
    }

    [Fact]
    public void CatalogUrls_ArePinnedToAnImmutableRevision()
    {
        foreach (var model in WhisperModelCatalog.All)
        {
            Assert.Contains($"/resolve/{WhisperModelCatalog.PinnedRevision}/", model.DownloadUrl);
            Assert.StartsWith("https://huggingface.co/", model.DownloadUrl);
        }
    }

    [Fact]
    public void CatalogSha256s_AreWellFormed64Hex()
    {
        foreach (var model in WhisperModelCatalog.All)
        {
            Assert.Matches("^[0-9a-f]{64}$", model.Sha256);
            Assert.True(model.SizeBytes > 0);
        }
    }

    [Fact]
    public void Get_UnknownKey_Throws()
    {
        Assert.Throws<KeyNotFoundException>(() => WhisperModelCatalog.Get("giant"));
    }

    [Fact]
    public void HashHex_MatchesSha256OfKnownData()
    {
        byte[] data = "cloudjump"u8.ToArray();
        string expected = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        Assert.Equal(expected, WhisperModelCatalog.HashHex(data));
    }
}
