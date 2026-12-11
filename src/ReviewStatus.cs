using System.Text.Json;

namespace ModUploader;

/// <summary>
/// What the review service says about one upload of a workshop item. The service's answer
/// is untrusted input. It's parsed strictly and none of its text is printed.
/// </summary>
public enum ReviewState
{
    Waiting,
    Approved,
    NotApproved,
    NotSeen,
    Unreadable
}

public readonly record struct ReviewAnswer(ReviewState State, IReadOnlyList<int> Rules, DateTimeOffset? Updated);

public static class ReviewStatus
{
    public const string RulesPage = "https://megacrit.com/sts2-mod-rules/";

    /// <summary>The answer is a few hundred bytes. Anything bigger isn't ours.</summary>
    public const int MaxAnswerBytes = 4096;

    // The headings on the rules page by rule number.
    private static readonly Dictionary<int, string> RuleTitles = new()
    {
        [1] = "code must be in C# or GDScript (no native code)",
        [2] = "no launching other programs",
        [3] = "no code that isn't included in the Workshop submission",
        [4] = "no hiding code",
        [6] = "rate limiting"
    };

    /// <summary>The highest rule number we take from an answer. A number above the ones named here is a rule added since this build.</summary>
    private const int MaxRuleNumber = 99;

    public static ReviewAnswer NotSeen => new(ReviewState.NotSeen, [], null);

    public static ReviewAnswer Unreadable => new(ReviewState.Unreadable, [], null);

    /// <summary>Reads the service's JSON for the item we asked about. Anything unexpected is Unreadable.</summary>
    public static ReviewAnswer Parse(string json, ulong itemId)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("item", out JsonElement item) || item.ValueKind != JsonValueKind.String
                || item.GetString() != itemId.ToString()
                || !root.TryGetProperty("state", out JsonElement state) || state.ValueKind != JsonValueKind.String)
            {
                return Unreadable;
            }

            ReviewState? parsedState = state.GetString() switch
            {
                "waiting" => ReviewState.Waiting,
                "approved" => ReviewState.Approved,
                "not-approved" => ReviewState.NotApproved,
                _ => null
            };

            if (parsedState == null)
            {
                return Unreadable;
            }

            List<int> rules = [];

            if (root.TryGetProperty("rules", out JsonElement rulesElement))
            {
                if (rulesElement.ValueKind != JsonValueKind.Array)
                {
                    return Unreadable;
                }

                foreach (JsonElement rule in rulesElement.EnumerateArray())
                {
                    if (rule.ValueKind != JsonValueKind.Number || !rule.TryGetInt32(out int number) || number < 1 || number > MaxRuleNumber)
                    {
                        return Unreadable;
                    }

                    if (!rules.Contains(number))
                    {
                        rules.Add(number);
                    }
                }
            }

            DateTimeOffset? updated = null;

            if (root.TryGetProperty("updated", out JsonElement updatedElement))
            {
                if (updatedElement.ValueKind != JsonValueKind.String || !updatedElement.TryGetDateTimeOffset(out DateTimeOffset parsedUpdated))
                {
                    return Unreadable;
                }

                updated = parsedUpdated;
            }

            rules.Sort();
            return new ReviewAnswer(parsedState.Value, rules, updated);
        }
        catch (JsonException)
        {
            return Unreadable;
        }
    }

    public static List<string> Describe(ReviewAnswer answer)
    {
        List<string> lines = [];

        switch (answer.State)
        {
            case ReviewState.Waiting:
                lines.Add("Waiting to be checked.");
                break;
            case ReviewState.Approved:
                lines.Add("Approved.");
                break;
            case ReviewState.NotApproved when answer.Rules.Count == 0:
                lines.Add("Not approved.");
                break;
            case ReviewState.NotApproved:
                foreach (int rule in answer.Rules)
                {
                    // A rule this build has no title for still gets its number and the page has the rest.
                    lines.Add(RuleTitles.TryGetValue(rule, out string? title)
                        ? $"Not approved: rule {rule}, {title}."
                        : $"Not approved: rule {rule}.");
                }

                lines.Add($"See {RulesPage}");
                break;
            case ReviewState.NotSeen:
                lines.Add("Not seen yet. Check again later.");
                break;
            default:
                lines.Add("Could not read the answer from the review service.");
                break;
        }

        return lines;
    }

    /// <summary>One exit code per state so a build script can tell them apart.</summary>
    public static int ExitCode(ReviewState state)
    {
        return state switch
        {
            ReviewState.Approved => 0,
            ReviewState.Waiting => 2,
            ReviewState.NotApproved => 3,
            ReviewState.NotSeen => 4,
            _ => 5
        };
    }
}
