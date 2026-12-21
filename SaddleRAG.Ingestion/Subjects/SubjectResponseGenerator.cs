// SubjectResponseGenerator.cs
// Copyright © 2012–Present Jackalope Technologies, Inc. and Doug Gerard.
// SPDX-License-Identifier: MIT
// Licensed under the MIT License. See the LICENSE file in the repo root.

using System.Text.Json;
using SaddleRAG.Ingestion.Classification;

namespace SaddleRAG.Ingestion.Subjects;

/// <summary>Generates one validated structured subject response with a single bounded retry.</summary>
internal static class SubjectResponseGenerator
{
    public static Task<T> GenerateAsync<T>(IClassifierTextGenerator generator,
                                           string prompt,
                                           CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrEmpty(prompt);

        Task<T> result = GenerateValidatedAsync<T, T>(generator,
                                                       prompt,
                                                       static response => response,
                                                       ct);
        return result;
    }

    public static async Task<TResult> GenerateValidatedAsync<TResponse, TResult>(
        IClassifierTextGenerator generator,
        string prompt,
        Func<TResponse, TResult> validate,
        CancellationToken ct = default,
        JsonElement? responseSchema = null,
        SubjectDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrEmpty(prompt);
        ArgumentNullException.ThrowIfNull(validate);

        int summarySourceCount = 0;
        if (descriptor != null && descriptor.Summary.Length > 0 && generator is ISubjectPromptGenerator)
            summarySourceCount = SubjectEvidence.Sources(descriptor with { StratifiedSections = [] }).Count;

        TResult result;
        try
        {
            string response = await GenerateReplyAsync(generator, prompt, responseSchema, summarySourceCount, ct);
            TResponse parsed = SubjectJson.Deserialize<TResponse>(response);
            result = validate(parsed);
        }
        catch(InvalidDataException ex)
        {
            string retryPrompt = string.Concat(RetryInstruction, ValidationFailurePrefix, ex.Message, RetryPromptSeparator, prompt);
            string response = await GenerateReplyAsync(generator, retryPrompt, responseSchema, summarySourceCount, ct);
            TResponse parsed = DeserializeCapturingRaw<TResponse>(response);
            result = validate(parsed);
        }

        return result;
    }

    private static Task<string> GenerateReplyAsync(IClassifierTextGenerator generator,
                                                    string prompt,
                                                    JsonElement? responseSchema,
                                                    int summarySourceCount,
                                                    CancellationToken ct) =>
        (generator, responseSchema) switch
        {
            (ISubjectPromptGenerator bounded, JsonElement schema) when summarySourceCount > 0 =>
                bounded.GenerateSubjectAsync(prompt, schema, summarySourceCount, ct),
            (IStructuredClassifierTextGenerator structured, JsonElement schema) =>
                structured.GenerateAsync(prompt, schema, ct),
            _ => generator.GenerateAsync(prompt, ct)
        };

    /// <summary>
    ///     Parses the terminal reply, converting an unparseable result into a
    ///     <see cref="SubjectClassificationException" /> that carries the raw text.
    ///     A semantic validation failure downstream stays a sanitized
    ///     <see cref="InvalidDataException" />.
    /// </summary>
    private static TResponse DeserializeCapturingRaw<TResponse>(string response)
    {
        TResponse parsed;
        try
        {
            parsed = SubjectJson.Deserialize<TResponse>(response);
        }
        catch(InvalidDataException ex)
        {
            throw new SubjectClassificationException(response, ex);
        }

        return parsed;
    }

    internal const string RetryInstruction =
        """
        Your previous response could not be accepted. Retry the complete task below.
        Return exactly one complete JSON object that matches the requested schema.
        Follow every validation rule and use only identifiers explicitly allowed by the task.
        Do not use Markdown fences, XML wrappers, comments, or explanatory prose.

        """;
    private const string ValidationFailurePrefix = "Validation failure to correct: ";
    private const string RetryPromptSeparator = "\n\n";
}
