using SharpLabNext.Catalog;

namespace SharpLabNext.UnitTests;

public sealed class CatalogTests
{
    private static readonly string[] FrameworkManagedReferenceSetIds =
    [
        "netfx20-managed-ref",
        "netfx30-managed-ref",
        "netfx35-managed-ref",
        "netfx40-managed-ref",
        "netfx45-managed-ref",
        "netfx451-managed-ref",
        "netfx452-managed-ref",
        "netfx46-managed-ref",
        "netfx461-managed-ref",
        "netfx462-managed-ref",
        "netfx47-managed-ref",
        "netfx471-managed-ref",
        "netfx472-managed-ref",
        "netfx48-managed-ref"
    ];

    [Fact]
    public async Task InitialCatalogLoadsAndContainsStableIds()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "catalog.json");

        var catalog = await CatalogLoader.LoadCatalogAsync(path, TestContext.Current.CancellationToken);

        Assert.StartsWith("catalog-", catalog.Revision, StringComparison.Ordinal);
        Assert.Equal("content", catalog.ReleaseId);
        Assert.Contains(catalog.Languages, static language => language.Id == "csharp" && language.DefaultToolchainId == "roslyn-main");
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "roslyn-main" && toolchain.DefaultReferenceSetId == "net11-preview-ref");
        Assert.Contains(catalog.Presets, static preset => preset.Id == "csharp-roslyn-main-net11-preview" && preset.LanguageId == "csharp" && preset.ToolchainId == "roslyn-main" && preset.ReferenceSetId == "net11-preview-ref" && preset.DefaultOutputId == "decompiled-csharp" && preset.DefaultRuntimeId == "dotnet-11-preview-linux-x64");
        Assert.Contains(catalog.Languages, static language => language.Id == "gsharp" && language.DefaultToolchainId == "gsharp-stable" && language.Extensions.SequenceEqual([".gs"], StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "roslyn-stable");
        Assert.Contains(catalog.Toolchains, static toolchain =>
            toolchain.Id == "roslyn-stable-netfx48" &&
            toolchain.DisplayName == "Roslyn Stable 5.6.0 / .NET Framework" &&
            toolchain.WorkerId == "roslyn-stable-netfx48" &&
            toolchain.ResolvedVersion == "5.6.0" &&
            toolchain.SupportedLanguageIds.SequenceEqual(["csharp", "visual-basic"], StringComparer.Ordinal) &&
            toolchain.AllowedReferenceSetIds.SequenceEqual(FrameworkManagedReferenceSetIds, StringComparer.Ordinal) &&
            toolchain.ProducesArtifactFormats.SequenceEqual(["dotnet-framework-managed-pe-v1"], StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "gsharp-stable" && toolchain.DisplayName == "0.3.33" && toolchain.ResolvedVersion == "0.3.33" && toolchain.AllowedReferenceSetIds.SequenceEqual(["net10-ref"], StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "gsharp-legacy-0.3.8" && toolchain.DisplayName == "0.3.8" && toolchain.ResolvedVersion == "0.3.8" && toolchain.WorkerId == "gsharp-stable" && toolchain.AllowedReferenceSetIds.SequenceEqual(["net10-ref"], StringComparer.Ordinal));
        Assert.All(catalog.Compatibility.Where(static rule => rule.Kind == CompatibilityRuleKind.ToolchainReferenceSet && rule.FromId is "fsharp-stable" or "gsharp-stable" or "gsharp-legacy-0.3.8"), static rule => Assert.True(rule.Allowed, $"{rule.FromId} -> {rule.ToId} must be selectable."));
        Assert.Contains(catalog.Languages, static language => language.Id == "php" && language.DefaultFileName == "index.php" && language.DefaultToolchainId == "peachpie-stable" && language.Capabilities.SequenceEqual(["diagnostics", "multi-file"], StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "peachpie-stable" && toolchain.WorkerId == "peachpie-stable" && toolchain.ResolvedVersion == "1.1.13" && toolchain.AllowedReferenceSetIds.SequenceEqual(["net10-ref"], StringComparer.Ordinal) && !toolchain.Capabilities.Contains("lsp", StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "mobius-ilasm-stable" && toolchain.ResolvedVersion == "0.1.0" && toolchain.Capabilities.Contains("code-actions", StringComparer.Ordinal) && toolchain.Availability.Installed);
        Assert.Contains(catalog.Languages, static language => language.Id == "il" && language.Capabilities.Contains("code-actions", StringComparer.Ordinal));
        Assert.Contains(catalog.Runtimes, static runtime => runtime.Id == "dotnet-10-linux-x64" && runtime.DisplayName == ".NET 10.0.10 / Linux x64" && runtime.ResolvedVersion == "10.0.10");
        Assert.Contains(catalog.Runtimes, static runtime => runtime.Id == "dotnet-11-preview-linux-x64" && runtime.DisplayName == ".NET 11.0.0-preview.6.26359.118 / Linux x64" && runtime.ResolvedVersion == "11.0.0-preview.6.26359.118");
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "net10-ref" && reference.DisplayName == "10.0.10" && reference.TargetFramework == "net10.0" && reference.Availability.Installed);
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "net11-preview-ref" && reference.DisplayName == "11.0.0-preview.6.26359.118" && reference.Availability.Installed);
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "const-generics-ref" && reference.DisplayName == "Const Generics" && reference.Availability.Installed);
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "netfx48-ref" && reference.DisplayName == ".NET Framework 4.8" && reference.Availability.Installed);
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "netfx48-managed-ref" && reference.TargetFramework == "net48" && reference.RuntimeFamily == "netfx-clr-wine" && reference.Digest == "sha512-XWKgyeNadNcTQaIVvQB8BrdCNrEar6fo/de1OdQRZ9HFy0jcBSaM8IV5q64ZampsSnC8AlTsACaGZUuoFw41RA==" && reference.RequiredRuntimeFeatureTags.Count == 0);
        // One preset per toolchain, language and allowed reference set, defaulting to the set's native runtime.
        Assert.Equal(catalog.Toolchains.Sum(static toolchain => toolchain.SupportedLanguageIds.Count * toolchain.AllowedReferenceSetIds.Count), catalog.Presets.Count);
        Assert.All(catalog.Presets, static preset => Assert.True(preset.Availability.IsSelectable, preset.Id));
        // Only a release knows image IDs; a committed value would never match the image ID the Supervisor reports.
        Assert.All(catalog.Runtimes, static runtime => Assert.Null(runtime.RuntimeImageId));
        Assert.Contains(catalog.Presets, static preset => preset.Id == "csharp-roslyn-stable-netfx48-netfx48-managed" && preset.DefaultRuntimeId == "wine-netfx48-linux-x64");
        Assert.Contains(catalog.Presets, static preset => preset.Id == "csharp-roslyn-const-generics-const-generics" && preset.DefaultRuntimeId == "const-generics-linux-x64" && preset.LegacyAliases.SequenceEqual(["const-generics"], StringComparer.Ordinal));
        Assert.All(catalog.Presets, static preset => Assert.Equal("decompiled-csharp", preset.DefaultOutputId));
        Assert.Contains(catalog.Outputs, static output => output.Id == "compile-check");
        Assert.Contains(catalog.Outputs, static output => output.Id == "il-verify");
        Assert.Contains(catalog.Outputs, static output => output.Id == "javascript" && output.Renderer == "javascript" && output.DisplayName == "JavaScript (JSIL)" && output.OutputArtifactFormat == "javascript-v1");
        Assert.Contains(catalog.ArtifactProcessors, static processor => processor.Id == "artifacts-jsil" && processor.WorkerId == "artifacts-jsil" && processor.AcceptsArtifactFormats.SequenceEqual(["dotnet-managed-pe-v1"], StringComparer.Ordinal) && processor.ProducesArtifactFormats.SequenceEqual(["javascript-v1"], StringComparer.Ordinal) && processor.Capabilities.SequenceEqual(["javascript"], StringComparer.Ordinal));
        Assert.Contains(catalog.Outputs, static output => output.Id == "execution-flow" && output.RequiredCapabilities.Contains("portable-pdb", StringComparer.Ordinal));
        Assert.Contains(catalog.Presets, static preset => preset.Id == "php-peachpie-stable-net10" && preset.DefaultOutputId == "decompiled-csharp" && preset.DefaultRuntimeId == "dotnet-10-linux-x64");
        Assert.Contains(catalog.Languages, static language => language.Id == "minilang" && language.MonacoLanguageId == "minilang");
        Assert.Contains(catalog.ArtifactProcessors, static processor => processor.Id == "il-assembler" && processor.Transformations.Any(transformation => transformation.Id == "assemble-il" && transformation.InputArtifactFormat == "cil-text-v1" && transformation.OutputArtifactFormat == "dotnet-managed-pe-v1"));
        Assert.Contains(catalog.Languages, static language => language.Id == "cppcli" && language.DefaultToolchainId == "msvc-cppcli-netfx48" && language.DefaultFileName == "Program.cpp");
        Assert.Contains(catalog.Toolchains, static toolchain => toolchain.Id == "msvc-cppcli-netfx48" && toolchain.DefaultReferenceSetId == "netfx48-ref" && toolchain.ProducesArtifactFormats.SequenceEqual(["dotnet-framework-mixed-pe-v1"], StringComparer.Ordinal));
        Assert.Contains(catalog.Runtimes, static runtime => runtime.Id == "wine-netfx48-linux-x64" && runtime.Family == "netfx-clr-wine" && runtime.Capabilities.SequenceEqual(["run", "jit-asm"], StringComparer.Ordinal) && runtime.AcceptedArtifactFormats.SequenceEqual(["dotnet-framework-managed-pe-v1", "dotnet-framework-mixed-pe-v1"], StringComparer.Ordinal));
        Assert.Contains(catalog.Languages, static language => language.Id == "jsharp" && language.DisplayName == "J#" && language.DefaultToolchainId == "vjc-jsharp20" && language.DefaultFileName == "Program.jsl" && language.Extensions.SequenceEqual([".jsl"], StringComparer.Ordinal) && language.Capabilities.SequenceEqual(["diagnostics"], StringComparer.Ordinal));
        Assert.Contains(catalog.Toolchains, static toolchain =>
            toolchain.Id == "vjc-jsharp20" &&
            toolchain.DisplayName == "Visual J# 2.0 Second Edition" &&
            toolchain.WorkerId == "vjc-jsharp20" &&
            toolchain.ResolvedVersion == "2.0.50727.937" &&
            toolchain.SupportedLanguageIds.SequenceEqual(["jsharp"], StringComparer.Ordinal) &&
            toolchain.AllowedReferenceSetIds.SequenceEqual(["jsharp20-ref"], StringComparer.Ordinal) &&
            toolchain.ProducesArtifactFormats.SequenceEqual(["dotnet-framework-managed-pe-v1"], StringComparer.Ordinal) &&
            toolchain.Capabilities.SequenceEqual(["diagnostics", "compile-check", "managed-pe"], StringComparer.Ordinal));
        Assert.Contains(catalog.ReferenceSets, static reference => reference.Id == "jsharp20-ref" && reference.DisplayName == "Visual J# 2.0 / CLR 2.0 Reference Assemblies" && reference.TargetFramework == "net20" && reference.Digest == "sha256:25288dc53b3190f14a65ebf96258601a262ebd4a8fa68e4881c897258b122013" && reference.RuntimeFamily == "netfx-clr-wine" && reference.RequiredRuntimeFeatureTags.SequenceEqual(["runtime.jsharp20-wine"], StringComparer.Ordinal));
        Assert.Contains(catalog.Runtimes, static runtime =>
            runtime.Id == "wine-jsharp20-linux-x64" &&
            runtime.DisplayName == "Visual J# 2.0 / CLR 2.0 / Wine 9.0" &&
            runtime.Family == "netfx-clr-wine" &&
            runtime.Rid == "linux-x64" &&
            runtime.Architecture == "x64" &&
            runtime.AcceptedArtifactFormats.SequenceEqual(["dotnet-framework-managed-pe-v1"], StringComparer.Ordinal) &&
            runtime.Capabilities.SequenceEqual(["run"], StringComparer.Ordinal) &&
            runtime.AcceptedFrameworks.Count == 1 &&
            runtime.AcceptedFrameworks[0].Name == ".NETFramework" &&
            runtime.AcceptedFrameworks[0].ExactVersion == "2.0" &&
            runtime.ProvidedRuntimeFeatureTags.SequenceEqual(["runtime.jsharp20-wine"], StringComparer.Ordinal));
        Assert.Contains(catalog.Presets, static preset => preset.Id == "jsharp-vjc-jsharp20-jsharp20" && preset.LegacyAliases.SequenceEqual(["jsharp"], StringComparer.Ordinal) && preset.LanguageId == "jsharp" && preset.ToolchainId == "vjc-jsharp20" && preset.ReferenceSetId == "jsharp20-ref" && preset.DefaultOutputId == "decompiled-csharp" && preset.DefaultRuntimeId == "wine-jsharp20-linux-x64");
    }

    [Fact]
    public void DuplicateLanguageIdsAreRejected()
    {
        var language = new LanguageManifest { Id = "csharp", DisplayName = "C#", MonacoLanguageId = "csharp", Extensions = [".cs"], DefaultFileName = "Program.cs", DefaultSource = "", DefaultToolchainId = "missing", Capabilities = [] };
        var catalog = new CatalogDocument { SchemaVersion = 1, Revision = "test", ReleaseId = "test", Languages = [language, language], Toolchains = [], ReferenceSets = [], Runtimes = [], ArtifactProcessors = [], Outputs = [], Compatibility = [], Presets = [] };

        var errors = CatalogValidator.Validate(catalog);

        Assert.Contains(errors, static error => error.Contains("Duplicate language id", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessorTransformationMustUseDeclaredFormats()
    {
        var processor = new ArtifactProcessorManifest
        {
            Id = "processor",
            DisplayName = "Processor",
            ResolvedVersion = "1.0.0",
            WorkerId = "processor",
            AcceptsArtifactFormats = ["input-v1"],
            ProducesArtifactFormats = ["output-v1"],
            Capabilities = ["convert"],
            Transformations =
            [
                new ArtifactTransformationManifest { Id = "convert", InputArtifactFormat = "wrong-input-v1", OutputArtifactFormat = "wrong-output-v1" }
            ],
            Availability = new ComponentAvailability { Installed = true, Health = "healthy" }
        };
        var catalog = new CatalogDocument { SchemaVersion = 1, Revision = "test", ReleaseId = "test", Languages = [], Toolchains = [], ReferenceSets = [], Runtimes = [], ArtifactProcessors = [processor], Outputs = [], Compatibility = [], Presets = [] };

        var errors = CatalogValidator.Validate(catalog);

        Assert.Contains(errors, static error => error.Contains("wrong-input-v1", StringComparison.Ordinal));
        Assert.Contains(errors, static error => error.Contains("wrong-output-v1", StringComparison.Ordinal));
    }

    [Fact]
    public void ArtifactRuntimeRuleMustUseAFormatAcceptedByTheRuntime()
    {
        var runtime = new RuntimeManifest { Id = "wine-netfx48-linux-x64", DisplayName = "Wine", Family = "netfx-clr-wine", ResolvedVersion = "wine-9.0+netfx48", Rid = "linux-x64", Architecture = "x64", AcceptedArtifactFormats = ["dotnet-framework-mixed-pe-v1"], Capabilities = ["run"], SecurityPolicyId = "runtime-job-wine-netfx", Availability = new ComponentAvailability { Installed = true, Health = "healthy" } };
        var catalog = new CatalogDocument
        {
            SchemaVersion = 1,
            Revision = "test",
            ReleaseId = "test",
            Languages = [],
            Toolchains = [],
            ReferenceSets = [],
            Runtimes = [runtime],
            ArtifactProcessors = [],
            Outputs = [],
            Compatibility =
            [
                new CompatibilityRule { Id = "invalid-framework-route", Kind = CompatibilityRuleKind.ArtifactRuntime, FromId = "dotnet-framework-managed-pe-v1", ToId = runtime.Id, Allowed = true }
            ],
            Presets = []
        };

        var errors = CatalogValidator.Validate(catalog);

        Assert.Contains(errors, static error => error.Contains("dotnet-framework-managed-pe-v1", StringComparison.Ordinal) && error.Contains("wine-netfx48-linux-x64", StringComparison.Ordinal));
    }

    [Fact]
    public void LifecycleAllowsExplicitlyVisibleLegacyButRejectsInvalidReplacement()
    {
        var referenceSet = new ReferenceSetManifest { Id = "legacy-ref", DisplayName = "Legacy", TargetFramework = "net20", Digest = "sha512-test", RuntimeFamily = "coreclr", SupportStatus = "legacy", Visibility = "visible", ReplacementReferenceSetId = "legacy-ref", Availability = new ComponentAvailability { Installed = true, Health = "healthy" } };
        var catalog = new CatalogDocument { SchemaVersion = 1, Revision = "test", ReleaseId = "test", Languages = [], Toolchains = [], ReferenceSets = [referenceSet], Runtimes = [], ArtifactProcessors = [], Outputs = [], Compatibility = [], Presets = [] };

        var errors = CatalogValidator.Validate(catalog);

        Assert.DoesNotContain(errors, static error => error.Contains("must be hidden", StringComparison.Ordinal));
        Assert.Contains(errors, static error => error.Contains("cannot replace itself", StringComparison.Ordinal));
    }

}
