/// <summary>
/// FB-11 UI-wiring tests: the pure status-to-label mapper that backs the
/// MainWindow model-fetch status dot. Guards the never-silent contract —
/// every one of the SIX typed states produces a non-empty label, and every
/// failure state is distinguishable from Success.
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App.Services;
using Xunit;

public sealed class ModelFetchStatusUiTests
{
    [Fact]
    public void Success_Is_Recognized()
    {
        Assert.True(ModelFetchStatusUi.IsSuccess(ModelsFetchStatus.Success));
        Assert.Equal("Models loaded", ModelFetchStatusUi.Describe(ModelsFetchStatus.Success, null));
    }

    [Fact]
    public void All_Failure_States_Are_Not_Success()
    {
        var failures = new[]
        {
            ModelsFetchStatus.NotConfigured,
            ModelsFetchStatus.Timeout,
            ModelsFetchStatus.HttpError,
            ModelsFetchStatus.NetworkError,
            ModelsFetchStatus.UnexpectedError,
        };
        Assert.All(failures, s => Assert.False(ModelFetchStatusUi.IsSuccess(s)));
    }

    [Theory]
    [InlineData(ModelsFetchStatus.NotConfigured, "no url")]
    [InlineData(ModelsFetchStatus.Timeout, "timed out")]
    [InlineData(ModelsFetchStatus.HttpError, "500")]
    [InlineData(ModelsFetchStatus.NetworkError, "unreachable")]
    [InlineData(ModelsFetchStatus.UnexpectedError, "bad json")]
    public void Every_Failure_State_Surfaces_Its_Message(ModelsFetchStatus status, string message)
    {
        var label = ModelFetchStatusUi.Describe(status, message);
        Assert.False(string.IsNullOrWhiteSpace(label));
        Assert.Contains(message, label);
    }

    [Theory]
    [InlineData(ModelsFetchStatus.NotConfigured)]
    [InlineData(ModelsFetchStatus.Timeout)]
    [InlineData(ModelsFetchStatus.HttpError)]
    [InlineData(ModelsFetchStatus.NetworkError)]
    [InlineData(ModelsFetchStatus.UnexpectedError)]
    public void Every_Failure_State_Has_A_Fallback_When_Message_Empty(ModelsFetchStatus status)
    {
        foreach (var message in new[] { null, "", "   " })
        {
            var label = ModelFetchStatusUi.Describe(status, message);
            Assert.False(string.IsNullOrWhiteSpace(label),
                $"{status} with empty message must still produce a user-visible label (never-silent).");
        }
    }

    [Fact]
    public void HttpError_401_ReturnsActionableMessage()
    {
        // 401 Unauthorized should surface actionable guidance instead of bare status code
        var label = ModelFetchStatusUi.Describe(ModelsFetchStatus.HttpError, "Server returned 401 (Unauthorized)");
        Assert.Contains("rejected the API key", label);
        Assert.Contains("Settings > API Key", label);
    }

    [Fact]
    public void HttpError_401_CaseInsensitive()
    {
        var label = ModelFetchStatusUi.Describe(ModelsFetchStatus.HttpError, "server returned 401 unauthorized");
        Assert.Contains("rejected the API key", label);
    }

    [Fact]
    public void HttpError_Non401_StillShowsOriginalMessage()
    {
        // Other HTTP errors (403, 500, etc.) should still show the original message
        var label = ModelFetchStatusUi.Describe(ModelsFetchStatus.HttpError, "Server returned 403 (Forbidden)");
        Assert.Contains("403", label);
        Assert.DoesNotContain("rejected the API key", label);
    }
}
