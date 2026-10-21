using SharpLabNext.Contracts;

namespace SharpLabNext.Worker.PeachPie;

/// <summary>What the PeachPie compiler returns for one request.</summary>
public sealed record PeachPieCompilerResponse(int CompilerProcessId, bool CompilationSucceeded, bool EmitSucceeded, byte[] PeImage, IReadOnlyList<Diagnostic> Diagnostics);
