// ISubjectPromptGenerator.cs
// Copyright © 2012–Present Jackalope Technologies, Inc. and Doug Gerard.
// SPDX-License-Identifier: MIT
// Licensed under the MIT License. See the LICENSE file in the repo root.

using System.Text.Json;

namespace SaddleRAG.Ingestion.Classification;

/// <summary>Pass the summary boundary to native generation without putting metadata in the model input.</summary>
internal interface ISubjectPromptGenerator
{
    Task<string> GenerateSubjectAsync(string prompt, JsonElement schema, int summarySourceCount, CancellationToken ct);
}
