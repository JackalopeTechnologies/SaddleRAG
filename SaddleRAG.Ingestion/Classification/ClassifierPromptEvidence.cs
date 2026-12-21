// ClassifierPromptEvidence.cs
// Copyright © 2012–Present Jackalope Technologies, Inc. and Doug Gerard.
// SPDX-License-Identifier: MIT
// Licensed under the MIT License. See the LICENSE file in the repo root.

using System.Text.Json;

namespace SaddleRAG.Ingestion.Classification;

/// <summary>
///     Marks structured classifier evidence so context-budget compaction can
///     preserve the prompt instructions and a complete JSON value.
/// </summary>
internal static class ClassifierPromptEvidence
{
    internal static string Compose(string instructions, string evidence)
    {
        ArgumentException.ThrowIfNullOrEmpty(instructions);
        ArgumentException.ThrowIfNullOrEmpty(evidence);
        string result = string.Concat(instructions, StartMarker, evidence, EndMarker);
        return result;
    }

    internal static bool TrySplit(string prompt,
                                  out string prefix,
                                  out string evidence,
                                  out string suffix)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        int start = prompt.IndexOf(StartMarker, StringComparison.Ordinal);
        int evidenceStart = start < 0 ? -1 : start + StartMarker.Length;
        int end = evidenceStart < 0
                      ? -1
                      : prompt.IndexOf(EndMarker, evidenceStart, StringComparison.Ordinal);
        bool result = start >= 0 && end >= evidenceStart;
        prefix = result ? prompt[..evidenceStart] : string.Empty;
        evidence = result ? prompt[evidenceStart..end] : string.Empty;
        suffix = result ? prompt[end..] : string.Empty;
        return result;
    }

    /// <summary>
    ///     Keep complete excerpts in document order. Titles, paths, headings and summary
    ///     precede the samples from later sections. Never renumber sources or cut a key.
    /// </summary>
    internal static string FitSources(string prefix,
                                      string evidence,
                                      string suffix,
                                      int maxPromptTokens,
                                      Func<string, int> countChatTokens,
                                      int summarySourceCount)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        ArgumentException.ThrowIfNullOrEmpty(evidence);
        ArgumentException.ThrowIfNullOrEmpty(suffix);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPromptTokens);
        ArgumentNullException.ThrowIfNull(countChatTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(summarySourceCount);

        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(evidence);
        if (fields == null || !fields.TryGetValue(EvidenceSources, out JsonElement sources) ||
            sources.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(MissingSourcesMessage);

        JsonProperty[] ordered = sources.EnumerateObject().ToArray();
        string originalKeys = JsonSerializer.Serialize(ordered.Select(source => source.Name));
        int lower = 1;
        // The summary is built from the sampled sections. On overflow, prefer it to
        // repeating the same material, then remove whole sources if still necessary.
        int upper = Math.Min(summarySourceCount, ordered.Length);
        string? result = null;
        while (lower <= upper)
        {
            int count = lower + (upper - lower) / 2;
            var kept = ordered.Take(count).ToDictionary(source => source.Name, source => source.Value);
            fields[EvidenceSources] = JsonSerializer.SerializeToElement(kept);
            // A spelling correction can list the allowed keys. It must match the excerpts shown.
            string instructions = prefix.Replace(originalKeys, JsonSerializer.Serialize(kept.Keys), StringComparison.Ordinal);
            string candidate = string.Concat(instructions, JsonSerializer.Serialize(fields), suffix);
            if (countChatTokens(candidate) <= maxPromptTokens)
            {
                result = candidate;
                lower = count + 1;
            }
            else
                upper = count - 1;
        }

        return result ?? throw new InvalidOperationException(InsufficientBudgetMessage);
    }

    private const string EvidenceSources = "evidenceSources";
    private const string MissingSourcesMessage = "The subject prompt must include evidence sources.";
    private const string InsufficientBudgetMessage =
        "The classifier input limit cannot fit the instructions, descriptor, catalog and one complete source.";

    // Phi-3 copies product names from these boundaries into unrelated labels.
    // Keep them neutral. Product names supplied by the document stay intact.
    private const string StartMarker = "\n--- BEGIN STRUCTURED EVIDENCE ---\n";
    private const string EndMarker = "\n--- END STRUCTURED EVIDENCE ---";
}
