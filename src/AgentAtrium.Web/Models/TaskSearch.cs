using System.Globalization;
using System.Text;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Web.Models;

/// <summary>Why a task matched: the board sorts prefix hits before title hits before field hits.</summary>
public enum TaskSearchMatch
{
    /// <summary>The normalized title starts with the normalized query.</summary>
    TitlePrefix,

    /// <summary>Every query term is in the title, but the title does not start with the query.</summary>
    Title,

    /// <summary>The terms matched at least one of the other searchable fields.</summary>
    Other
}

/// <summary>One suggestion: the task and the reason it is ranked where it is.</summary>
public sealed record TaskSearchResult(TaskCard Task, TaskSearchMatch Match);

/// <summary>A piece of text with the query terms already located for rendering.</summary>
public sealed record SearchTextSegment(string Text, bool Highlighted);

/// <summary>
/// Pure, in-memory search over the board snapshot. It never reads the database: the dialog only
/// ranks the open-work pool of Queued, In progress and Failed tasks, including the steps of an
/// unfinished goal. Matching is case- and diacritics-insensitive and every whitespace-separated
/// term must match (AND) across title, description, acceptance criteria, role, agent name or
/// parent goal title.
/// </summary>
public static class TaskSearch
{
    /// <summary>
    /// The union of the Queued, In progress and Failed tabs: top-level work that is not
    /// Done/Cancelled (so Blocked/Failed rows and open goals, including a Backlog goal projected to
    /// In progress by an active child, stay searchable), plus the non-terminal children of those
    /// goals so a step can be found without expanding the row first. The search follows the
    /// persisted open statuses and never derives a second lifecycle state. Done and Cancelled rows
    /// never enter the set; the Done tab has its own list.
    /// </summary>
    public static IReadOnlyList<TaskCard> ActiveTasks(IEnumerable<TaskCard> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var all = tasks.ToList();
        var activeTopLevel = all
            .Where(task => task.ParentTaskId is null && IsActive(task))
            .Select(task => task.Id)
            .ToHashSet();

        return all
            .Where(task => task.ParentTaskId is null
                ? activeTopLevel.Contains(task.Id)
                : task.ParentTaskId is { } parentId &&
                    activeTopLevel.Contains(parentId) &&
                    IsActive(task))
            .ToList();
    }

    /// <summary>
    /// Filters and ranks the open-work tasks (Queued, In progress and Failed). An empty query
    /// returns no suggestions (the dialog shows its hint). Otherwise the order is title prefix,
    /// title contains, other fields, then the board tie-break: priority, creation time and id for a
    /// deterministic result.
    /// </summary>
    public static IReadOnlyList<TaskSearchResult> Search(IEnumerable<TaskCard> tasks, string? query)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var terms = SplitTerms(query);
        if (terms.Count == 0)
        {
            return [];
        }

        return ActiveTasks(tasks)
            .Where(task => Matches(task, terms))
            .Select(task => new TaskSearchResult(task, Rank(task, terms, query)))
            .OrderBy(result => (int)result.Match)
            .ThenBy(result => result.Task.Priority)
            .ThenBy(result => result.Task.CreatedAt)
            .ThenBy(result => result.Task.Id)
            .ToList();
    }

    /// <summary>
    /// Splits <paramref name="text"/> into highlighted and plain segments for every query term. The
    /// returned text concatenates back to the original; diacritics are matched on the folded form
    /// while the rendered segment keeps the original characters.
    /// </summary>
    public static IReadOnlyList<SearchTextSegment> Highlight(string? text, string? query)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var terms = SplitTerms(query);
        if (terms.Count == 0)
        {
            return [new SearchTextSegment(text, false)];
        }

        var (normalized, map) = NormalizeWithMap(text);
        var spans = new List<(int Start, int End)>();

        foreach (var term in terms)
        {
            var searchFrom = 0;
            while (term.Length > 0 && searchFrom <= normalized.Length - term.Length)
            {
                var found = normalized.IndexOf(term, searchFrom, StringComparison.Ordinal);
                if (found < 0)
                {
                    break;
                }

                var originalStart = map[found];
                var originalEnd = map[found + term.Length - 1] + 1;
                spans.Add((originalStart, originalEnd));
                searchFrom = found + term.Length;
            }
        }

        if (spans.Count == 0)
        {
            return [new SearchTextSegment(text, false)];
        }

        spans.Sort((left, right) => left.Start.CompareTo(right.Start));
        var merged = new List<(int Start, int End)>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, span.End));
            }
            else
            {
                merged.Add(span);
            }
        }

        var segments = new List<SearchTextSegment>(merged.Count * 2 + 1);
        var cursor = 0;
        foreach (var (start, end) in merged)
        {
            if (start > cursor)
            {
                segments.Add(new SearchTextSegment(text[cursor..start], false));
            }

            segments.Add(new SearchTextSegment(text[start..end], true));
            cursor = end;
        }

        if (cursor < text.Length)
        {
            segments.Add(new SearchTextSegment(text[cursor..], false));
        }

        return segments;
    }

    /// <summary>Case- and diacritics-insensitive fold used by matching, ranking and highlighting.</summary>
    public static string Normalize(string? value) => Fold(value ?? string.Empty);

    /// <summary>Open work: everything except Done/Cancelled, including Blocked/Failed rows.</summary>
    private static bool IsActive(TaskCard task) =>
        task.Status is not WorkItemStatus.Done and not WorkItemStatus.Cancelled;

    private static bool Matches(TaskCard task, IReadOnlyList<string> terms)
    {
        var haystack = string.Join(
            '\n',
            Fold(task.Title),
            Fold(task.Description),
            Fold(task.AcceptanceCriteria),
            Fold(task.Role),
            Fold(task.AgentName),
            Fold(task.ParentTitle));

        return terms.All(term => haystack.Contains(term, StringComparison.Ordinal));
    }

    private static TaskSearchMatch Rank(TaskCard task, IReadOnlyList<string> terms, string? query)
    {
        var title = Fold(task.Title);
        var collapsedQuery = string.Join(' ', terms);
        if (collapsedQuery.Length > 0 && title.StartsWith(collapsedQuery, StringComparison.Ordinal))
        {
            return TaskSearchMatch.TitlePrefix;
        }

        return terms.All(term => title.Contains(term, StringComparison.Ordinal))
            ? TaskSearchMatch.Title
            : TaskSearchMatch.Other;
    }

    private static IReadOnlyList<string> SplitTerms(string? query) =>
        Fold(query ?? string.Empty)
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private static (string Normalized, int[] Map) NormalizeWithMap(string text)
    {
        var builder = new StringBuilder(text.Length);
        var map = new List<int>(text.Length);

        for (var index = 0; index < text.Length; index++)
        {
            var folded = Fold(text[index].ToString());
            foreach (var character in folded)
            {
                builder.Append(character);
                map.Add(index);
            }
        }

        return (builder.ToString(), map.ToArray());
    }

    private static string Fold(string? value)
    {
        var text = value ?? string.Empty;
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            switch (character)
            {
                case 'ł' or 'Ł':
                    builder.Append('l');
                    break;
                case 'đ' or 'Đ':
                    builder.Append('d');
                    break;
                case 'ø' or 'Ø':
                    builder.Append('o');
                    break;
                case 'æ' or 'Æ':
                    builder.Append("ae");
                    break;
                case 'œ' or 'Œ':
                    builder.Append("oe");
                    break;
                case 'ß':
                    builder.Append("ss");
                    break;
                default:
                    builder.Append(char.ToLowerInvariant(character));
                    break;
            }
        }

        return builder.ToString();
    }
}
