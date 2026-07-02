using System;
using System.Text.RegularExpressions;

namespace AkashAI;

internal static class QuestionDetector
{
    private static readonly string[] TechnicalPatterns =
    {
        "what is",
        "what are",
        "how do",
        "how would",
        "why do",
        "can you explain",
        "could you explain",
        "tell me about",
        "walk me through",
        "describe",
        "difference between",
        "when would you use"
    };

    private static readonly string[] BehavioralPatterns =
    {
        "tell me about a time",
        "describe a situation",
        "how did you handle",
        "biggest challenge",
        "conflict",
        "failure",
        "leadership"
    };

    internal static QuestionDetectionResult? Detect(string transcriptSegment)
    {
        if (string.IsNullOrWhiteSpace(transcriptSegment))
        {
            return null;
        }

        var normalized = Normalize(transcriptSegment);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (ContainsAny(normalized, BehavioralPatterns))
        {
            return new QuestionDetectionResult(transcriptSegment.Trim(), "Behavioral");
        }

        if (ContainsAny(normalized, TechnicalPatterns))
        {
            return new QuestionDetectionResult(transcriptSegment.Trim(), "Technical");
        }

        if (LooksLikeQuestion(normalized))
        {
            return new QuestionDetectionResult(transcriptSegment.Trim(), "Unknown");
        }

        return null;
    }

    private static bool ContainsAny(string value, string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            if (value.Contains(pattern, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeQuestion(string value)
    {
        return value.Contains('?')
            || value.StartsWith("what ", StringComparison.Ordinal)
            || value.StartsWith("how ", StringComparison.Ordinal)
            || value.StartsWith("why ", StringComparison.Ordinal)
            || value.StartsWith("when ", StringComparison.Ordinal)
            || value.StartsWith("can ", StringComparison.Ordinal)
            || value.StartsWith("could ", StringComparison.Ordinal)
            || value.StartsWith("would ", StringComparison.Ordinal)
            || value.StartsWith("do ", StringComparison.Ordinal)
            || value.StartsWith("tell me ", StringComparison.Ordinal)
            || value.StartsWith("describe ", StringComparison.Ordinal);
    }

    private static string Normalize(string value)
    {
        var lowered = value.Trim().ToLowerInvariant();
        return Regex.Replace(lowered, @"\s+", " ");
    }
}

internal sealed record QuestionDetectionResult(string QuestionText, string QuestionType);
