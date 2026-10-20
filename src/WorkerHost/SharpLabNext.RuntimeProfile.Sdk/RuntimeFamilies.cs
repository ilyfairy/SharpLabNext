namespace SharpLabNext.RuntimeProfile.Sdk;

/// <summary>Where a runtime family keeps its Wine prefix.</summary>
public enum RuntimeWinePrefixRule
{
    /// <summary>No Wine prefix (standard container).</summary>
    None,

    /// <summary>Exactly <see cref="RuntimeFamilyDescriptor.WinePrefix"/>.</summary>
    Fixed,

    /// <summary>One prefix per release: <see cref="RuntimeFamilyDescriptor.WinePrefix"/> followed by a lowercase release id.</summary>
    PerRelease,

    /// <summary>A prefix of its own below /opt that no other family uses.</summary>
    Dedicated
}

/// <summary>
/// The fixed facts of one runtime family and the helper that runs it: the container it needs, the artifacts and operations it
/// supports. Generated profiles only vary these by version (profiles/versions.json); the validator checks every profile against
/// the descriptor of its family and Run implementation, so a new family is one entry here and a new version is one data row.
/// </summary>
public sealed record RuntimeFamilyDescriptor(
    string Family,
    string RunImplementationId,
    string RunPathStyle,
    string IsolationKind,
    string EnvironmentKind,
    string ExecutionUser,
    RuntimeWinePrefixRule PrefixRule,
    string? WinePrefix,
    string ArtifactFormat,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> JitImplementationIds)
{
    public string Rid { get; init; } = "linux-x64";

    public string Architecture { get; init; } = "x64";

    /// <summary>Run instrumentation (inspection, execution flow) is available.</summary>
    public bool SupportsInstrumentation { get; init; }

    /// <summary>An additional artifact format the profile may accept when its exact framework is CLR 4 (C++/CLI mixed PE).</summary>
    public string? MixedArtifactFormat { get; init; }

    /// <summary>The runtime is one exact .NET Framework release with no CoreCLR product or JIT identity.</summary>
    public bool ExactFrameworkIdentity { get; init; }

    /// <summary>
    /// The runtime serves only artifacts that ask for it (for example J# on its own CLR 2.0 prefix): it requires the runtime
    /// features it provides from every artifact and never provides metadata features.
    /// </summary>
    public bool Dedicated { get; init; }
}

public static class RuntimeFamilies
{
    private const string ManagedPe = "dotnet-managed-pe-v1";
    private const string FrameworkManagedPe = "dotnet-framework-managed-pe-v1";
    private const string FrameworkMixedPe = "dotnet-framework-mixed-pe-v1";

    public static IReadOnlyList<RuntimeFamilyDescriptor> All { get; } =
    [
        new("coreclr", RuntimeOperationImplementationIds.Runner, RuntimeOperationPathStyles.Unix, RuntimeContainerIsolationKinds.Standard, RuntimeContainerEnvironmentKinds.CoreClr, RuntimeContainerExecutionUsers.NonRoot, RuntimeWinePrefixRule.None, null, ManagedPe, ["run", "jit-asm", "inspection", "execution-flow"], [RuntimeOperationImplementationIds.JitInspector, RuntimeOperationImplementationIds.CheckedJitBridge]) { SupportsInstrumentation = true },
        new("coreclr", RuntimeOperationImplementationIds.LegacyJitInspector, RuntimeOperationPathStyles.Unix, RuntimeContainerIsolationKinds.Standard, RuntimeContainerEnvironmentKinds.CoreClr, RuntimeContainerExecutionUsers.NonRoot, RuntimeWinePrefixRule.None, null, ManagedPe, ["run", "jit-asm"], [RuntimeOperationImplementationIds.CheckedJitBridge]),
        new("coreclr-const-generics", RuntimeOperationImplementationIds.Runner, RuntimeOperationPathStyles.Unix, RuntimeContainerIsolationKinds.Standard, RuntimeContainerEnvironmentKinds.CoreClr, RuntimeContainerExecutionUsers.NonRoot, RuntimeWinePrefixRule.None, null, ManagedPe, ["run", "jit-asm", "inspection", "execution-flow"], [RuntimeOperationImplementationIds.JitInspector]) { SupportsInstrumentation = true },
        new("coreclr-wine", RuntimeOperationImplementationIds.LegacyJitInspector, RuntimeOperationPathStyles.WineZ, RuntimeContainerIsolationKinds.Wine, RuntimeContainerEnvironmentKinds.Wine, RuntimeContainerExecutionUsers.NonRoot, RuntimeWinePrefixRule.Fixed, "/opt/wine-dotnet", ManagedPe, ["run", "jit-asm"], [RuntimeOperationImplementationIds.LegacyJitInspector]),
        new("netfx-clr-wine", RuntimeOperationImplementationIds.TargetRuntimeRunner, RuntimeOperationPathStyles.WineZ, RuntimeContainerIsolationKinds.Wine, RuntimeContainerEnvironmentKinds.Wine, RuntimeContainerExecutionUsers.Root, RuntimeWinePrefixRule.PerRelease, "/opt/wine-netfx/", FrameworkManagedPe, ["run", "jit-asm"], [RuntimeOperationImplementationIds.DesktopClrJitInspector]) { MixedArtifactFormat = FrameworkMixedPe, ExactFrameworkIdentity = true },
        new("netfx-clr-wine", RuntimeOperationImplementationIds.WineRunner, RuntimeOperationPathStyles.WineZ, RuntimeContainerIsolationKinds.Wine, RuntimeContainerEnvironmentKinds.Wine, RuntimeContainerExecutionUsers.Root, RuntimeWinePrefixRule.Dedicated, null, FrameworkManagedPe, ["run"], []) { Dedicated = true },
        new("mono", RuntimeOperationImplementationIds.TargetRuntimeRunner, RuntimeOperationPathStyles.Unix, RuntimeContainerIsolationKinds.Standard, RuntimeContainerEnvironmentKinds.Mono, RuntimeContainerExecutionUsers.NonRoot, RuntimeWinePrefixRule.None, null, FrameworkManagedPe, ["run", "jit-asm"], [RuntimeOperationImplementationIds.MonoJitInspector])
    ];

    public static RuntimeFamilyDescriptor? Find(string? family, string? runImplementationId) =>
        All.SingleOrDefault(descriptor => StringComparer.Ordinal.Equals(descriptor.Family, family) && StringComparer.Ordinal.Equals(descriptor.RunImplementationId, runImplementationId));

    /// <summary>Whether a Wine prefix belongs to a family's fixed or per-release prefixes, which a dedicated runtime may not share.</summary>
    public static bool IsSharedWinePrefix(string prefix) =>
        All.Any(descriptor => descriptor.PrefixRule switch
        {
            RuntimeWinePrefixRule.Fixed => StringComparer.Ordinal.Equals(prefix, descriptor.WinePrefix) || prefix.StartsWith(descriptor.WinePrefix + "/", StringComparison.Ordinal),
            RuntimeWinePrefixRule.PerRelease => prefix.StartsWith(descriptor.WinePrefix!, StringComparison.Ordinal) || StringComparer.Ordinal.Equals(prefix + "/", descriptor.WinePrefix),
            _ => false
        });
}
