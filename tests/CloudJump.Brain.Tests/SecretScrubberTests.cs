using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

public sealed class SecretScrubberTests
{
    [Fact]
    public void Scrub_NullOrEmpty_ReturnsInput()
    {
        Assert.Equal("", SecretScrubbber.Scrub(null));
        Assert.Equal("", SecretScrubbber.Scrub(""));
    }

    [Fact]
    public void Scrub_BearerTokenInAuthorizationHeader_MasksIt()
    {
        var input = "Authorization: Bearer mysecrettoken123";

        var result = SecretScrubbber.Scrub(input);

        Assert.Equal("Authorization: Bearer <scrubbed>", result);
    }

    [Fact]
    public void Scrub_BearerTokenCaseInsensitive_MasksIt()
    {
        var input = "authorization: bearer mysecrettoken456";

        var result = SecretScrubbber.Scrub(input);

        Assert.Equal("Authorization: Bearer <scrubbed>", result);
    }

    [Fact]
    public void Scrub_skPrefixKey_MasksIt()
    {
        var input = "Error: invalid api key sk-1234567890abcdefgHIJKLMNOPQRSTU provided";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("<scrubbed>", result);
        Assert.DoesNotContain("sk-1234567890abcdefgHIJKLMNOPQRSTU", result);
    }

    [Fact]
    public void Scrub_MultipleSkKeys_MasksAll()
    {
        var input = "Key1: sk-1234567890abcdefgHIJKLMNOPQRSTU Key2: sk-abcdef1234567890ABCDEFGHIJK";

        var result = SecretScrubbber.Scrub(input);

        Assert.DoesNotContain("sk-1234567890abcdefgHIJKLMNOPQRSTU", result);
        Assert.DoesNotContain("sk-abcdef1234567890ABCDEFGHIJK", result);
        Assert.Equal(2, result.Split("<scrubbed>").Length - 1);
    }

    [Fact]
    public void Scrub_QueryStringApiKey_MasksValue()
    {
        var input = "GET /v1/models?api_key=sk-1234567890abcdefgHIJKLMNOPQRSTU HTTP/1.1";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("api_key=<scrubbed>", result);
        Assert.DoesNotContain("sk-1234567890abcdefgHIJKLMNOPQRSTU", result);
    }

    [Fact]
    public void Scrub_QueryStringAuthToken_MasksValue()
    {
        var input = "https://api.example.com/?auth=mysecretauth12345";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("auth=<scrubbed>", result);
        Assert.DoesNotContain("mysecretauth12345", result);
    }

    [Fact]
    public void Scrub_QueryStringToken_MasksValue()
    {
        var input = "POST /chat?token=abcdef1234567890 HTTP/1.1";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("token=<scrubbed>", result);
        Assert.DoesNotContain("abcdef1234567890", result);
    }

    [Fact]
    public void Scrub_QueryStringSecret_MasksValue()
    {
        var input = "secret=supersecretvalue123";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("secret=<scrubbed>", result);
        Assert.DoesNotContain("supersecretvalue123", result);
    }

    [Fact]
    public void Scrub_QueryStringPassword_MasksValue()
    {
        var input = "password=hunter2";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("password=<scrubbed>", result);
        Assert.DoesNotContain("hunter2", result);
    }

    [Fact]
    public void Scrub_ShortKeyNotSkPrefix_NotMasked()
    {
        var input = "key=short";

        var result = SecretScrubbber.Scrub(input);

        Assert.Equal("key=short", result); // 'key' is not in the scrub list, so not masked
    }

    [Fact]
    public void Scrub_SkKeyTooShort_NotMasked()
    {
        var input = "sk-short"; // Too short to be a valid sk- key (requires 20+ chars after sk-)

        var result = SecretScrubbber.Scrub(input);

        Assert.Equal("sk-short", result); // Not matched by the sk- regex
    }

    [Fact]
    public void Scrub_CombinedSecrets_AllMasked()
    {
        var input = "GET http://host/v1/models?api_key=sk-1234567890abcdefgHIJKLMNOPQRSTU Authorization: Bearer tokeNSECRETabc12345";

        var result = SecretScrubbber.Scrub(input);

        Assert.Contains("Authorization: Bearer <scrubbed>", result);
        Assert.Contains("api_key=<scrubbed>", result);
        Assert.DoesNotContain("sk-1234567890abcdefgHIJKLMNOPQRSTU", result);
        Assert.DoesNotContain("tokeNSECRETabc12345", result);
    }

    [Fact]
    public void Scrub_AuthorizationHeaderVariations_MasksAll()
    {
        var input = "authorization: bearer token123\nAuthorization: Bearer token456";

        var result = SecretScrubbber.Scrub(input);

        Assert.Equal(2, result.Split("<scrubbed>").Length - 1);
    }
}