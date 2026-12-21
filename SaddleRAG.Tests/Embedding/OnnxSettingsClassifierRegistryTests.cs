// OnnxSettingsClassifierRegistryTests.cs
// Copyright © 2012–Present Jackalope Technologies, Inc. and Doug Gerard.
// SPDX-License-Identifier: MIT
// Licensed under the MIT License. See the LICENSE file in the repo root.

#region Usings

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SaddleRAG.Core.Models;
using SaddleRAG.Ingestion.Embedding;

#endregion

namespace SaddleRAG.Tests.Embedding;

/// <summary>
///     Covers the <c>ClassifierModels</c> registry and
///     <c>ActiveClassifierModel</c> selector on <see cref="OnnxSettings" />,
///     including the default-to-first fallback and invalid-name rejection,
///     mirroring the embedding and reranker registry tests.
/// </summary>
public sealed class OnnxSettingsClassifierRegistryTests
{
    #region OnnxSettings.GetActiveClassifierModel tests

    [Fact]
    public void GetActiveClassifierModelReturnsFirstEntryWhenSelectorEmpty()
    {
        var settings = BuildSettingsWithClassifierRegistry();
        settings.ActiveClassifierModel = string.Empty;

        var active = settings.GetActiveClassifierModel();

        Assert.Equal(OnnxSettings.Phi3MiniDirectMlName, active.Name);
    }

    [Fact]
    public void GetActiveClassifierModelReturnsNamedEntry()
    {
        var settings = BuildSettingsWithClassifierRegistry();
        settings.ActiveClassifierModel = OnnxSettings.Phi3MiniCudaName;

        var active = settings.GetActiveClassifierModel();

        Assert.Equal(OnnxSettings.Phi3MiniCudaName, active.Name);
    }

    [Fact]
    public void GetActiveClassifierModelThrowsForInvalidName()
    {
        var settings = BuildSettingsWithClassifierRegistry();
        settings.ActiveClassifierModel = "does-not-exist";

        var ex = Assert.Throws<InvalidOperationException>(settings.GetActiveClassifierModel);
        Assert.Contains("does-not-exist", ex.Message);
    }

    [Fact]
    public void GetActiveClassifierModelThrowsForEmptyRegistry()
    {
        var settings = new OnnxSettings { ClassifierModels = [] };

        Assert.Throws<InvalidOperationException>(settings.GetActiveClassifierModel);
    }

    #endregion

    #region OnnxSettingsValidator classifier tests

    [Fact]
    public void Phi3LimitsBindIndependentlyOfTheModelRegistry()
    {
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?>
                                                       {
                                                           ["Onnx:Phi3MaxInputTokens"] = "1850",
                                                           ["Onnx:Phi3MaxRetryInputTokens"] = "1150"
                                                       })
                            .Build();

        var settings = configuration.GetSection(OnnxSettings.SectionName).Get<OnnxSettings>();

        Assert.NotNull(settings);
        Assert.Equal(1850, settings.Phi3MaxInputTokens);
        Assert.Equal(1150, settings.Phi3MaxRetryInputTokens);
        Assert.Equal(OnnxSettings.Phi3MiniDirectMlName, settings.GetActiveClassifierModel().Name);
    }

    [Theory]
    [InlineData(0, 1, "Phi3MaxInputTokens")]
    [InlineData(2000, 0, "Phi3MaxRetryInputTokens")]
    [InlineData(1500, 1501, "Phi3MaxRetryInputTokens")]
    public void ValidatorRejectsInvalidPhi3Limits(int initial, int retry, string invalidField)
    {
        var settings = new OnnxSettings
                           {
                               Enabled = true,
                               Phi3MaxInputTokens = initial,
                               Phi3MaxRetryInputTokens = retry
                           };

        ValidateOptionsResult result = new OnnxSettingsValidator().Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains(invalidField, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorRejectsActiveClassifierModelNotInRegistry()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings
                           {
                               Enabled = true,
                               ActiveClassifierModel = "typo-classifier",
                               ClassifierModels = []
                           };
        settings.ClassifierModels.Add(MakeDirectMlEntry(OnnxSettings.Phi3MiniDirectMlName));

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("typo-classifier", result.FailureMessage);
        Assert.Contains("ActiveClassifierModel", result.FailureMessage);
    }

    [Fact]
    public void ValidatorAcceptsEmptyActiveClassifierModelWithNonEmptyRegistry()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        settings.ClassifierModels.Add(MakeDirectMlEntry(OnnxSettings.Phi3MiniDirectMlName));
        settings.EmbeddingModels.Add(MinimalEmbeddingEntry());

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void ValidatorRejectsClassifierEntryWithEmptyName()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true };
        settings.ClassifierModels.Add(new ClassifierModelEntry
                                          {
                                              Name = string.Empty,
                                              RepoId = OnnxSettings.Phi3MiniRepoId,
                                              ModelFolder = OnnxSettings.Phi3MiniCpuFolder
                                          });

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("empty Name", result.FailureMessage);
    }

    [Fact]
    public void ValidatorRejectsClassifierEntryWithEmptyRepoId()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        settings.ClassifierModels.Add(new ClassifierModelEntry
                                          {
                                              Name = OnnxSettings.Phi3MiniCpuName,
                                              RepoId = string.Empty,
                                              ModelFolder = OnnxSettings.Phi3MiniCpuFolder
                                          });

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("RepoId", result.FailureMessage);
        Assert.Contains(OnnxSettings.Phi3MiniCpuName, result.FailureMessage);
    }

    [Fact]
    public void ValidatorRejectsClassifierEntryWithEmptyModelFolder()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        settings.ClassifierModels.Add(new ClassifierModelEntry
                                          {
                                              Name = OnnxSettings.Phi3MiniCpuName,
                                              RepoId = OnnxSettings.Phi3MiniRepoId,
                                              ModelFolder = string.Empty
                                          });

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("ModelFolder", result.FailureMessage);
        Assert.Contains(OnnxSettings.Phi3MiniCpuName, result.FailureMessage);
    }

    [Fact]
    public void ValidatorRejectsDuplicateClassifierNames()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        settings.ClassifierModels.Add(MakeDirectMlEntry("duplicate-classifier"));
        settings.ClassifierModels.Add(MakeDirectMlEntry("duplicate-classifier"));

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("duplicate-classifier", result.FailureMessage);
        Assert.Contains("ClassifierModels", result.FailureMessage);
    }

    [Theory]
    [InlineData(0, 256, "MaxContextLength")]
    [InlineData(4096, 0, "MaxOutputTokens")]
    [InlineData(4096, 4096, "MaxOutputTokens")]
    [InlineData(4096, 8192, "MaxOutputTokens")]
    public void ValidatorRejectsClassifierTokenBudgetsThatCannotReservePromptAndOutput(
        int maxContextLength,
        int maxOutputTokens,
        string expectedDiagnostic)
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        ClassifierModelEntry entry = MakeCpuEntry(OnnxSettings.Phi3MiniCpuName);
        entry.MaxContextLength = maxContextLength;
        entry.MaxOutputTokens = maxOutputTokens;
        settings.ClassifierModels.Add(entry);

        ValidateOptionsResult result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains(expectedDiagnostic, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorRejectsEmptyClassifierStopToken()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        ClassifierModelEntry entry = MakeCpuEntry(OnnxSettings.Phi3MiniCpuName);
        entry.Stop = " ";
        settings.ClassifierModels.Add(entry);

        ValidateOptionsResult result = validator.Validate(name: null, settings);

        Assert.True(result.Failed);
        Assert.Contains("Stop token", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorAcceptsWellFormedClassifierRegistryWithoutActiveSelector()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings { Enabled = true, ClassifierModels = [] };
        settings.ClassifierModels.Add(MakeDirectMlEntry(OnnxSettings.Phi3MiniDirectMlName));
        settings.ClassifierModels.Add(MakeGpuEntry(OnnxSettings.Phi3MiniCudaName));
        settings.ClassifierModels.Add(MakeCpuEntry(OnnxSettings.Phi3MiniCpuName));
        settings.EmbeddingModels.Add(MinimalEmbeddingEntry());

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void ValidatorAcceptsWellFormedClassifierRegistryWithMatchingActiveSelector()
    {
        var validator = new OnnxSettingsValidator();
        var settings = new OnnxSettings
                           {
                               Enabled = true,
                               ActiveClassifierModel = OnnxSettings.Phi3MiniCudaName,
                               ClassifierModels = []
                           };
        settings.ClassifierModels.Add(MakeDirectMlEntry(OnnxSettings.Phi3MiniDirectMlName));
        settings.ClassifierModels.Add(MakeGpuEntry(OnnxSettings.Phi3MiniCudaName));
        settings.ClassifierModels.Add(MakeCpuEntry(OnnxSettings.Phi3MiniCpuName));
        settings.EmbeddingModels.Add(MinimalEmbeddingEntry());

        var result = validator.Validate(name: null, settings);

        Assert.True(result.Succeeded);
    }

    #endregion

    #region ClassifierModelEntry defaults tests

    [Fact]
    public void ClassifierModelEntryDefaultsMatchExpected()
    {
        var entry = new ClassifierModelEntry();

        Assert.Equal(string.Empty, entry.Name);
        Assert.Equal(string.Empty, entry.Description);
        Assert.Equal(string.Empty, entry.RepoId);
        Assert.Equal(string.Empty, entry.ModelFolder);
        Assert.Equal(DefaultMaxContextLength, entry.MaxContextLength);
        Assert.Equal(DefaultMaxOutputTokens, entry.MaxOutputTokens);
        Assert.Equal(DefaultTemperature, entry.Temperature);
        Assert.Equal(DefaultStop, entry.Stop);
    }

    #endregion

    #region OnnxSettings defaults test

    [Fact]
    public void OnnxSettingsClassifierDefaultsMatchExpected()
    {
        var settings = new OnnxSettings();

        Assert.Equal(string.Empty, settings.ActiveClassifierModel);
        Assert.Equal(expected: 3, settings.ClassifierModels.Count);
        Assert.Equal(OnnxSettings.Phi3MiniDirectMlName, settings.ClassifierModels[index: 0].Name);
        Assert.Equal(OnnxSettings.Phi3MiniCudaName, settings.ClassifierModels[index: 1].Name);
        Assert.Equal(OnnxSettings.Phi3MiniCpuName, settings.ClassifierModels[index: 2].Name);
    }

    #endregion

    #region Helpers

    private static OnnxSettings BuildSettingsWithClassifierRegistry()
    {
        var settings = new OnnxSettings { ClassifierModels = [] };
        settings.ClassifierModels.Add(MakeDirectMlEntry(OnnxSettings.Phi3MiniDirectMlName));
        settings.ClassifierModels.Add(MakeGpuEntry(OnnxSettings.Phi3MiniCudaName));
        settings.ClassifierModels.Add(MakeCpuEntry(OnnxSettings.Phi3MiniCpuName));
        return settings;
    }

    private static ClassifierModelEntry MakeDirectMlEntry(string name) =>
        new()
        {
            Name = name,
            RepoId = OnnxSettings.Phi3MiniRepoId,
            ModelFolder = OnnxSettings.Phi3MiniDirectMlFolder
        };

    private static ClassifierModelEntry MakeCpuEntry(string name) =>
        new()
        {
            Name = name,
            RepoId = OnnxSettings.Phi3MiniRepoId,
            ModelFolder = OnnxSettings.Phi3MiniCpuFolder
        };

    private static ClassifierModelEntry MakeGpuEntry(string name) =>
        new()
        {
            Name = name,
            RepoId = OnnxSettings.Phi3MiniRepoId,
            ModelFolder = OnnxSettings.Phi3MiniCudaFolder
        };

    private static EmbeddingModelEntry MinimalEmbeddingEntry() =>
        new()
        {
            Name = "nomic",
            RepoId = "nomic-ai/nomic-embed-text-v1.5",
            ModelFile = "onnx/model.onnx",
            TokenizerFamily = SaddleRAG.Core.Enums.TokenizerFamily.Bert,
            VocabFile = "vocab.txt"
        };

    private const int DefaultMaxContextLength = 4096;
    private const int DefaultMaxOutputTokens = 256;
    private const float DefaultTemperature = 0.0f;
    private const string DefaultStop = "<|end|>";

    #endregion
}
