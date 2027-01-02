using System.Diagnostics;
using Anthropic.Models.Beta.Messages;

namespace CoinOp.Intake.Worker;

/// <summary>
/// Spans for the Claude API calls (#52), in the same trace as the upload, the message and the answer: one trace in the Aspire
/// dashboard shows the whole path. A span holds the model, the step and the token counts only: never a prompt, a reply, a
/// file name or anything a document says. The SDK's own spans are turned off (see Program.cs) so nothing else can add content.
/// </summary>
public static class IntakeTelemetry
{
    /// <summary>The ActivitySource name; ServiceDefaults adds it to the tracer.</summary>
    public const string SourceName = "CoinOp.Intake";

    public static readonly ActivitySource Source = new(SourceName);

    public const string ModelTag = "gen_ai.request.model";
    public const string ResponseModelTag = "gen_ai.response.model";
    public const string InputTokensTag = "gen_ai.usage.input_tokens";
    public const string OutputTokensTag = "gen_ai.usage.output_tokens";
    public const string StepTag = "coinop.intake.step";
    public const string ErrorTypeTag = "error.type";

    /// <summary>Starts the span for one call. <paramref name="step"/> is a fixed word, such as "classify" or "read-receipt".</summary>
    public static Activity? StartClaudeCall(string step, string model)
    {
        var activity = Source.StartActivity($"claude {step}", ActivityKind.Client);
        activity?.SetTag("gen_ai.system", "anthropic");
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag(ModelTag, model);
        activity?.SetTag(StepTag, step);
        return activity;
    }

    /// <summary>Adds the model that answered and the token counts.</summary>
    public static void Answered(Activity? activity, BetaMessage response)
    {
        if (activity is null) return;
        activity.SetTag(ResponseModelTag, response.Model.Raw());
        activity.SetTag(InputTokensTag, response.Usage.InputTokens);
        activity.SetTag(OutputTokensTag, response.Usage.OutputTokens);
    }

    /// <summary>Marks the span failed with the exception's type only (a message could carry request details).</summary>
    public static void Failed(Activity? activity, Exception e)
    {
        if (activity is null) return;
        activity.SetTag(ErrorTypeTag, e.GetType().Name);
        activity.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
    }
}
