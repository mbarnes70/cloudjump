using System;
using CloudJump.Core.Settings;

namespace CloudJump.App.Onboarding;

/// <summary>
/// State machine for the first-run onboarding flow.
/// Extracted from OnboardingDialog to enable unit testing.
/// </summary>
public enum OnboardingStep
{
    Welcome = 0,
    Provider = 1,
    VoiceModel = 2,
    Modes = 3,
    DryRunPrimer = 4
}

public static class OnboardingStepNames
{
    public static string GetTitle(OnboardingStep step) => step switch
    {
        OnboardingStep.Welcome => "What CloudJump does",
        OnboardingStep.Provider => "Pick a planner",
        OnboardingStep.VoiceModel => "Voice input model",
        OnboardingStep.Modes => "Session modes — what each does",
        OnboardingStep.DryRunPrimer => "Privacy & your first dry-run",
        _ => "?",
    };
}

/// <summary>
/// Validates whether the current state can start a dry-run session immediately.
/// </summary>
public static class DryRunReadiness
{
    /// <summary>
    /// Checks if the current configuration is ready for a dry-run session
    /// with zero additional user edits.
    /// </summary>
    /// <param name="provider">Provider type (e.g., "fake", "openai-compatible").</param>
    /// <param name="endpoint">Planner endpoint URL (for openai-compatible).</param>
    /// <param name="model">Planner model name.</param>
    /// <param name="taskText">The task to run (must be non-empty).</param>
    /// <param name="mode">Session mode (must be DryRun or Guide).</param>
    /// <returns>True if the session can start with zero further steps.</returns>
    public static bool Ready(
        string provider,
        string endpoint,
        string model,
        string taskText,
        SessionMode mode)
    {
        // Task text must be non-empty to run
        if (string.IsNullOrWhiteSpace(taskText))
            return false;

        // Dry-run requires a valid mode (no input sent to apps)
        if (mode != SessionMode.DryRun && mode != SessionMode.Guide)
            return false;

        var p = provider.Trim().ToLowerInvariant();

        if (p == "fake")
        {
            // Fake provider works offline without endpoint/model validation
            return true;
        }

        // For openai-compatible, endpoint must be a valid http(s) URL
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        // Model is required
        return !string.IsNullOrWhiteSpace(model);
    }
}