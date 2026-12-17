using Xunit;
using CloudJump.Core.Logging;

namespace CloudJump.Core.Tests;

public class RedactionTests
{
    [Fact]
    public void Sanitize_QueryString_MasksKeyAndToken()
    {
        string input = "api_key=sk-abc123&token=***&page=2";
        string result = Redaction.Sanitize(input);
        Assert.Equal("api_key=***&token=***&page=2", result);
        Assert.DoesNotContain("sk-abc123", result);
        Assert.DoesNotContain("def456", result);
        Assert.Contains("page=2", result);
    }

    [Fact]
    public void Sanitize_EqualsLine_MasksSecret()
    {
        string input = "api_key=sk-live-xyz";
        string result = Redaction.Sanitize(input);
        Assert.Equal("api_key=***", result);
    }

    [Fact]
    public void Sanitize_ColoredLine_MasksPassword()
    {
        string input = "password=hunter2 and x=1";
        string result = Redaction.Sanitize(input);
        Assert.Contains("password=***", result);
        Assert.DoesNotContain("hunter2", result);
        Assert.Contains("x=1", result);
    }

    [Fact]
    public void Sanitize_QuotedJsonValue_Masks()
    {
        string input = """{"api_key":"abc","name":"kept"}""";
        string result = Redaction.Sanitize(input);
        // The secret value "abc" must not appear in the output.
        Assert.DoesNotContain("abc", result);
        // The non-secret value is kept.
        Assert.Contains("kept", result);
    }

    [Fact]
    public void Sanitize_BearerToken_MasksCredential()
    {
        string input = "Authorization: Bearer sk-cred-secret";
        string result = Redaction.Sanitize(input);
        Assert.Contains("Authorization: Bearer ***", result);
        Assert.DoesNotContain("sk-cred-secret", result);
    }

    [Fact]
    public void Sanitize_NonSecretNames_LeftAlone()
    {
        string input = "model=qwen4-35b&endpoint=http://localhost&count=3";
        string result = Redaction.Sanitize(input);
        Assert.Equal(input, result);
    }

    [Fact]
    public void IsSecretName_CoversEveryMarker_CaseInsensitive()
    {
        Assert.True(Redaction.IsSecretName("api_key"));
        Assert.True(Redaction.IsSecretName("X-Api-Key"));
        Assert.True(Redaction.IsSecretName("TOKEN"));
        Assert.True(Redaction.IsSecretName("accessToken"));
        Assert.True(Redaction.IsSecretName("my_secret"));
        Assert.True(Redaction.IsSecretName("PASSWORD"));
        Assert.True(Redaction.IsSecretName("credentials"));
        Assert.False(Redaction.IsSecretName("model"));
        Assert.False(Redaction.IsSecretName("endpoint"));
        Assert.False(Redaction.IsSecretName("count"));
    }

    [Fact]
    public void MaskDictionary_MasksOnlySecretEntries()
    {
        IReadOnlyDictionary<string, string?> values = new Dictionary<string, string?>
        {
            ["api_key"] = "secret-value",
            ["db_password"] = "hunter2",
            ["model"] = "qwen4-35b",
            ["timeout"] = "60",
        };

        var masked = Redaction.MaskDictionary(values);

        Assert.Equal(Redaction.Mask, masked["api_key"]);
        Assert.Equal(Redaction.Mask, masked["db_password"]);
        Assert.Equal("qwen4-35b", masked["model"]);
        Assert.Equal("60", masked["timeout"]);
    }
}
